using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace PlayitPlugin.Core
{
    /// <summary>
    /// playitd's IPC protocol on its stdout and stdin, one JSON message per line. The plugin subscribes and is told
    /// when the agent state it shows changes, so it knows when to read tunnels from playit's API again.
    /// </summary>
    public sealed class AgentChannel
    {
        /// <summary>playitd refuses a request of another IPC version.</summary>
        private const string SubscribeRequest = """{"ipc_version":3,"request_id":1,"request":{"type":"subscribe"}}""";

        private const int LoggedLineLength = 300;

        private readonly TextReader _output;
        private readonly TextWriter _input;
        private readonly IPluginLog _log;
        private readonly Action _stateChanged;
        private string? _state;
        private bool _loggedBadLine;
        private volatile bool _subscribed;

        /// <param name="output">playitd's stdout.</param>
        /// <param name="input">playitd's stdin.</param>
        public AgentChannel(TextReader output, TextWriter input, IPluginLog log, Action stateChanged)
        {
            _output = output;
            _input = input;
            _log = log;
            _stateChanged = stateChanged;
        }

        /// <summary>True once playitd answered the subscribe. It pushes each change from then on.</summary>
        public bool IsSubscribed => _subscribed;

        /// <summary>Reads until playitd closes its stdout. A pipe nobody reads would block playitd once full.</summary>
        public async Task RunAsync()
        {
            try
            {
                while (await _output.ReadLineAsync().ConfigureAwait(false) is string line)
                {
                    await HandleAsync(line).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException)
            {
                /* playitd exited */
            }
        }

        /// <summary>Closes playitd's stdin, which makes it exit.</summary>
        public void Close()
        {
            try
            {
                _input.Dispose();
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException)
            {
                /* playitd already exited */
            }
        }

        private async Task HandleAsync(string line)
        {
            try
            {
                var message = JsonNode.Parse(line);
                var response = message?["data"]?["response"];
                var update = message?["data"]?["event"];
                switch ((string?)message?["message_kind"])
                {
                    case "hello":
                        await SubscribeAsync().ConfigureAwait(false);
                        break;
                    case "response" when TypeOf(response) == "subscribe":
                        _subscribed = true;
                        Report(response!["data"]?["snapshot"]?["lifecycle"]);
                        break;
                    case "response" when TypeOf(response) == "error":
                        _log.Warning($"playitd refused to report its state: {(string?)response!["data"]?["message"]}");
                        break;
                    case "event" when TypeOf(update) == "lifecycle":
                        Report(update!["data"]);
                        break;
                }
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
            {
                if (!_loggedBadLine)
                {
                    _loggedBadLine = true;
                    _log.Warning($"Skipped a line from playitd that isn't its IPC protocol ({error.Message}): {(line.Length <= LoggedLineLength ? line : line[..LoggedLineLength])}");
                }
            }
        }

        private static string? TypeOf(JsonNode? tagged)
        {
            return (string?)tagged?["type"];
        }

        private async Task SubscribeAsync()
        {
            try
            {
                await _input.WriteAsync(SubscribeRequest + "\n").ConfigureAwait(false);
                await _input.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException)
            {
                /* stdin is closed, so playitd is exiting */
            }
        }

        private void Report(JsonNode? lifecycle)
        {
            var state = StateOf(lifecycle);
            if (state == _state)
            {
                return;
            }

            _state = state;
            _stateChanged();
        }

        /// <summary>
        /// The parts of playitd's AgentLifecycle that tell the plugin its tunnels changed. Other fields, such as
        /// start_time, change without anything to show.
        /// </summary>
        private static string StateOf(JsonNode? lifecycle)
        {
            var state = (string?)lifecycle?["state"];
            var agent = state == "running" ? lifecycle!["data"] : null;
            return JsonSerializer.Serialize(new
            {
                state,
                tunnels = Pairs(agent?["tunnels"], "display_address"),
                pending = Pairs(agent?["pending_tunnels"], "status_msg"),
            });
        }

        private static string?[][] Pairs(JsonNode? list, string field)
        {
            return list?.AsArray()
                .Select(item => new[] { (string?)item?["id"], (string?)item?[field] })
                .OrderBy(pair => pair[0], StringComparer.Ordinal)
                .ToArray() ?? [];
        }
    }
}
