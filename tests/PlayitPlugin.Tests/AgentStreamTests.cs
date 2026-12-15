using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Threading.Channels;
using System.Threading.Tasks;
using PlayitPlugin.Core;
using Xunit;

namespace PlayitPlugin.Tests
{
    /// <summary>playitd runs with --ipc stdio and pushes its state. The plugin reads tunnels from playit's API when that state changes.</summary>
    public sealed class AgentStreamTests : IDisposable
    {
        private const string Secret = "0f0e0d0c0b0a09080706050403020100ffeeddccbbaa99887766554433221100";
        private const string TunnelId = "7c1e2a40-0f6b-4d2e-9a61-3b5f8e2d1c01";

        /// <summary>playit-ipc's RequestEnvelope for ServiceRequest::Subscribe.</summary>
        private const string Subscribe = """{"ipc_version":3,"request_id":1,"request":{"type":"subscribe"}}""";

        private const string Hello = """{"message_kind":"hello","data":{"protocol":{"ipc_version":3,"capabilities":["structured_responses","stream_events","lifecycle_state","rich_status","secret_provisioning"]}}}""";

        private readonly string _directory = Directory.CreateTempSubdirectory("playit-stream-").FullName;

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }

        [Fact]
        public async Task OnlyAChangeToTunnelsPendingTunnelsOrStateIsReported()
        {
            var output = new Lines(
                /* 1 */ Hello,
                /* 2: the subscribe answer is the first state */ Subscribed(Running(pending: Pending("waiting for user"))),
                /* 3-5: the same state again, connection stats and a log line */ Event("lifecycle", Running(pending: Pending("waiting for user"), startTime: 2)),
                /* 4 */ Event("stats", """{"bytes_in":10,"bytes_out":20,"active_tcp":1,"active_udp":0}"""),
                /* 5 */ Event("log", """{"level":"info","target":"playitd","message":"tunnel ready","timestamp":1}"""),
                /* 6: the pending tunnel's status_msg changes */ Event("lifecycle", Running(pending: Pending("pending"))),
                /* 7: the tunnel gets its address */ Event("lifecycle", Running(tunnels: Tunnel("survival.gl.joinmc.link:41234"))),
                /* 8: the tunnel's address changes */ Event("lifecycle", Running(tunnels: Tunnel("survival.gl.joinmc.link:41235"))),
                /* 9: playitd is stopping */ Event("lifecycle", """{"state":"stopping"}"""));
            var input = new StringWriter();
            var reportedAt = new List<int>();
            var channel = new AgentChannel(output, input, new RecordingLog(), () => reportedAt.Add(output.LastRead));

            await channel.RunAsync();

            Assert.Equal(Subscribe + "\n", input.ToString());
            Assert.True(channel.IsSubscribed);
            Assert.Equal([2, 6, 7, 8, 9], reportedAt);
        }

        [Fact]
        public async Task ALineThatIsNotTheProtocolIsLoggedOnceAndReadingGoesOn()
        {
            var output = new Lines(
                /* 1 */ Hello,
                /* 2: not JSON */ "playitd 2.2.0 starting",
                /* 3-4: a message kind and an event type from a newer playitd */ """{"message_kind":"future_kind","data":{}}""",
                /* 4 */ Event("future_event", """{"flag":true}"""),
                /* 5 */ Subscribed(Running(pending: Pending("waiting for user"))),
                /* 6: not JSON again */ "{",
                /* 7: a field from a newer playitd */ Event("lifecycle", Running(pending: Pending("pending")).Replace("\"start_time\"", "\"future_field\":1,\"start_time\"")));
            var input = new StringWriter();
            var log = new RecordingLog();
            var reportedAt = new List<int>();
            var channel = new AgentChannel(output, input, log, () => reportedAt.Add(output.LastRead));

            await channel.RunAsync();

            Assert.Equal(Subscribe + "\n", input.ToString());
            Assert.Equal([5, 7], reportedAt);
            Assert.Contains("playitd 2.2.0 starting", Assert.Single(log.Warnings));
        }

        [Fact]
        public async Task TunnelsAreReadFromPlayitAgainOnlyAfterPlayitdPushesAChange()
        {
            var playit = new FakePlayit().WithLinkedAgentTunnels();
            var playitd = new FakePlayitd();
            var time = new ManualTime();
            using var service = StartedService(playit, playitd, time);

            /* the plugin subscribes after playitd's hello */
            await playitd.WriteAsync(Hello);
            Assert.Equal(Subscribe, await playitd.ReceiveAsync());
            await Eventually(() => Task.FromResult(RunData(playit) == 1));

            /* the subscribe answer is a change */
            var before = RunData(playit);
            await playitd.WriteAsync(Subscribed(Running(pending: Pending("waiting for user"))));
            await Eventually(async () => (await service.GetStateAsync()).TunnelsLoaded && before < RunData(playit));

            /* without a change, reads use the copy, even a minute later */
            before = RunData(playit);
            time.Now += TimeSpan.FromMinutes(1);
            await service.GetStateAsync();
            await service.GetStateAsync();
            Assert.Equal(before, RunData(playit));

            /* a pending tunnel's status_msg changes */
            await playitd.WriteAsync(Event("lifecycle", Running(pending: Pending("pending"))));
            await Eventually(async () => (await service.GetStateAsync()).TunnelsLoaded && before < RunData(playit));

            /* a missed push is caught 10 minutes after the last read */
            before = RunData(playit);
            time.Now += TimeSpan.FromMinutes(10);
            await service.GetStateAsync();
            Assert.Equal(before + 1, RunData(playit));
        }

        [Fact]
        public async Task StoppingTheAgentClosesPlayitdStdinAndPlayitdExitsUnkilled()
        {
            var playitd = new FakePlayitd();
            using var service = StartedService(new FakePlayit().WithLinkedAgentTunnels(), playitd, new ManualTime());
            await playitd.WriteAsync(Hello);
            await playitd.ReceiveAsync();
            await Eventually(async () => (await service.GetStateAsync()).Phase == "Connected");

            Assert.True(service.StopAgent().Ok);

            Assert.Equal((true, false), (playitd.Exited.IsCompleted, playitd.Killed));
        }

        private static string Subscribed(string lifecycle) =>
            """{"message_kind":"response","data":{"ipc_version":3,"request_id":1,"response":{"type":"subscribe","data":{"protocol":{"ipc_version":3,"capabilities":["stream_events"]},"snapshot":{"status":{"phase":"running","pid":4242,"uptime_secs":3,"version":"2.2.0","socket_path":"","secret_path":null,"has_secret":true,"protocol":{"ipc_version":3,"capabilities":[]},"last_error":null},"lifecycle":"""
            + lifecycle
            + ""","stats":{"bytes_in":0,"bytes_out":0,"active_tcp":0,"active_udp":0}}}}}}""";

        private static string Event(string type, string data) =>
            $$"""{"message_kind":"event","data":{"ipc_version":3,"event":{"type":"{{type}}","data":""" + data + "}}}";

        /// <summary>playit-ipc's AgentLifecycle::Running.</summary>
        private static string Running(string tunnels = "", string pending = "", long startTime = 1) =>
            $$$"""{"state":"running","data":{"version":"2.2.0","tunnels":[{{{tunnels}}}],"pending_tunnels":[{{{pending}}}],"notices":[],"account_status":"verified","agent_id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","login_link":null,"start_time":{{{startTime}}}}}""";

        private static string Tunnel(string address) =>
            $$"""{"id":"{{TunnelId}}","display_address":"{{address}}","destination":"127.0.0.1:25565","is_disabled":false,"disabled_reason":null}""";

        private static string Pending(string status) => $$"""{"id":"{{TunnelId}}","status_msg":"{{status}}"}""";

        /// <summary>A connected service whose agent runs <paramref name="playitd"/>, through playitd_path so nothing downloads.</summary>
        private PlayitService StartedService(FakePlayit playit, FakePlayitd playitd, TimeProvider time)
        {
            var endpoints = new PlayitEndpoints(new Uri("https://api.test"), new Uri("https://web.test"), "/dev/playitd");
            var paths = new PluginPaths(_directory, endpoints);
            new SecretFile(paths.SecretFile).Write(Secret);
            var service = new PlayitService(paths, endpoints, playit.Api_Http(), new NoInstances(), new NoInstances(), new RecordingLog(), "test", launchAgent: playitd.Launch, time: time);
            service.Start();
            return service;
        }

        private static int RunData(FakePlayit playit)
        {
            lock (playit.Requests)
            {
                return playit.Requests.Count(r => r.Path == "/v1/agents/rundata");
            }
        }

        /// <summary>playitd's pipes are read on other threads, so their effects arrive after the write that caused them.</summary>
        private static async Task Eventually(Func<Task<bool>> condition)
        {
            var waited = Stopwatch.StartNew();
            while (!await condition())
            {
                Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "timed out");
                await Task.Delay(10);
            }
        }

        /// <summary>playitd's stdout, one line per read.</summary>
        private sealed class Lines(params string[] lines) : TextReader
        {
            /// <summary>Counts from 1, so it matches the numbered comments.</summary>
            public int LastRead { get; private set; }

            public override Task<string?> ReadLineAsync() => Task.FromResult(LastRead < lines.Length ? lines[LastRead++] : null);
        }

        /// <summary>playitd's ends of its stdin and stdout. It exits when its stdin closes, as playitd does.</summary>
        private sealed class FakePlayitd
        {
            private readonly AnonymousPipeServerStream _stdout = new(PipeDirection.Out);
            private readonly AnonymousPipeServerStream _stdin = new(PipeDirection.In);
            private readonly Channel<string> _received = Channel.CreateUnbounded<string>();
            private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task<int> Exited => _exited.Task;

            public bool Killed { get; private set; }

            public AgentChild Launch(string executable)
            {
                _ = Task.Run(async () =>
                {
                    using var stdin = new StreamReader(_stdin);
                    while (await stdin.ReadLineAsync() is string line)
                    {
                        _received.Writer.TryWrite(line);
                    }

                    _exited.TrySetResult(0);
                });

                return new AgentChild(
                    new StreamReader(new AnonymousPipeClientStream(PipeDirection.In, _stdout.ClientSafePipeHandle)),
                    new StreamWriter(new AnonymousPipeClientStream(PipeDirection.Out, _stdin.ClientSafePipeHandle)),
                    _exited.Task,
                    () => Killed |= _exited.TrySetResult(-1));
            }

            public async Task WriteAsync(string line)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(line + "\n");
                await _stdout.WriteAsync(bytes);
                await _stdout.FlushAsync();
            }

            /// <summary>The next line the plugin wrote to stdin.</summary>
            public async Task<string> ReceiveAsync()
            {
                return await _received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }

        private sealed class ManualTime : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

            public override DateTimeOffset GetUtcNow() => Now;
        }

        private sealed class NoInstances : IGamePortSource, IInstanceRestarter
        {
            public bool IsAvailable => true;

            public IReadOnlyList<GamePort> GetGamePorts() => [];

            public Task<string?> SetPortAsync(GamePort port, int number, int count) => Task.FromResult<string?>("not in tests");

            public bool IsRunning(Guid instanceId) => false;

            public Task<string?> RestartAsync(Guid instanceId) => Task.FromResult<string?>("not in tests");

            public Task<string?> StartAsync(Guid instanceId) => Task.FromResult<string?>("not in tests");
        }

        private sealed class RecordingLog : IPluginLog
        {
            public List<string> Warnings { get; } = [];

            public void Info(string message) { }

            public void Warning(string message) => Warnings.Add(message);

            public void Error(string message) { }
        }
    }
}
