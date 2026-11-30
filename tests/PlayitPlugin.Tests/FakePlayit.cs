using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PlayitPlugin.Core;

namespace PlayitPlugin.Tests
{
    /// <summary>
    /// Stands in for api.playit.gg. Each path answers with its queued bodies in order and repeats the last one.
    /// </summary>
    internal sealed class FakePlayit : HttpMessageHandler
    {
        private readonly Dictionary<string, Queue<(HttpStatusCode Status, string Body)>> _responses = new();

        public List<(string Path, string? Authorization, string Body)> Requests { get; } = new();

        public PlayitApi Api => new(Api_Http(), new Uri("https://api.test"));

        public HttpClient Api_Http() => new(this);

        public FakePlayit Respond(string path, params string[] bodies)
        {
            foreach (var body in bodies)
            {
                RespondWithStatus(path, HttpStatusCode.OK, body);
            }

            return this;
        }

        public FakePlayit RespondWithStatus(string path, HttpStatusCode status, string body)
        {
            if (!_responses.TryGetValue(path, out var queue))
            {
                _responses[path] = queue = new Queue<(HttpStatusCode, string)>();
            }

            queue.Enqueue((status, body));
            return this;
        }

        /// <param name="data">The endpoint's result as JSON, such as a fixture shaped like api2's response.</param>
        public static string Success(string data) => new JsonObject { ["status"] = "success", ["data"] = JsonNode.Parse(data) }.ToJsonString();

        public static string Fail(string code) => JsonSerializer.Serialize(new { status = "fail", data = code });

        public static string Error(string type, string message) => JsonSerializer.Serialize(new { status = "error", data = new { type, message } });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);

            /* the plugin also calls playit from background tasks */
            HttpStatusCode status;
            string text;
            lock (Requests)
            {
                Requests.Add((path, request.Headers.Authorization?.ToString(), body));
                if (!_responses.TryGetValue(path, out var queue) || queue.Count == 0)
                {
                    throw new HttpRequestException($"no response queued for {path}");
                }

                (status, text) = queue.Count > 1 ? queue.Dequeue() : queue.Peek();
            }

            return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }
}
