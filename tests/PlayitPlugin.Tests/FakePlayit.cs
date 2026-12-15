using System;
using System.Collections.Generic;
using System.Linq;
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

        /// <summary>api2's AgentLinkSubmitted, for /v1/agents/link/submit.</summary>
        public static string LinkSubmitted(Guid agentId, string secret) =>
            Success($$"""{ "agent_id": "{{agentId}}", "agent_secret_key": "{{secret}}", "approval_url": "https://web.test/account/agents/link/{{agentId}}" }""");

        /// <summary>api2's AgentLinkStatusResponse, for /v1/agents/link/status: pending, approved, rejected or expired.</summary>
        public static string LinkStatus(string status) => Success($$"""{ "status": "{{status}}" }""");

        /// <summary>api2's answer to a rate limited request, such as a 31st link submit from one address in 10 minutes.</summary>
        public static string RateLimited() => Error("validation", "too many attempts");

        private LinkedAgentTunnels? _linkedAgent;

        /// <summary>
        /// Answers /v1/tunnels/create, /v1/agents/rundata and /v1/tunnels/list as api2 does for an agent linked with a
        /// link code, from the tunnels created so far. <see cref="ApproveTunnel"/> and <see cref="AllocateTunnel"/>
        /// play the account owner's approval on playit.gg.
        /// </summary>
        public FakePlayit WithLinkedAgentTunnels()
        {
            _linkedAgent = new LinkedAgentTunnels();
            return this;
        }

        /// <summary>The owner approved the tunnel. playit is still allocating its address.</summary>
        public void ApproveTunnel(Guid id) => _linkedAgent!.Set(id, LinkedTunnelState.Allocating, null);

        public void AllocateTunnel(Guid id, string displayAddress, int port) => _linkedAgent!.Set(id, LinkedTunnelState.Allocated, (displayAddress, port));

        /// <summary>The account's tunnel cap. api2's is 100.</summary>
        public void SetAccountTunnelLimit(int limit) => _linkedAgent!.AccountTunnelLimit = limit;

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
                if (_linkedAgent?.Answer(path, body) is string answer)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
                }

                if (!_responses.TryGetValue(path, out var queue) || queue.Count == 0)
                {
                    throw new HttpRequestException($"no response queued for {path}");
                }

                (status, text) = queue.Count > 1 ? queue.Dequeue() : queue.Peek();
            }

            return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }

        private enum LinkedTunnelState
        {
            /* rundata pending with "waiting for user", tunnel list PublicAllocationMissing */
            WaitingForUser,

            /* rundata pending with "pending", tunnel list PublicAllocationPending */
            Allocating,

            Allocated,
        }

        /// <summary>
        /// api2's rules for a linked agent's tunnels, from v1_tunnels_create.rs and v1_agents_rundata.rs. A linked
        /// agent's tunnels don't count toward the limit of unassigned tunnels. Only minecraft-java, nethernet
        /// and raw-ports protocols are modelled.
        /// </summary>
        private sealed class LinkedAgentTunnels
        {
            private readonly List<LinkedTunnel> _tunnels = new();

            public int AccountTunnelLimit { get; set; } = 100;

            public void Set(Guid id, LinkedTunnelState state, (string DisplayAddress, int Port)? address)
            {
                lock (_tunnels)
                {
                    var tunnel = _tunnels.Find(t => t.Id == id)!;
                    tunnel.State = state;
                    tunnel.Address = address;
                }
            }

            /// <summary>Null for paths it doesn't answer.</summary>
            public string? Answer(string path, string body)
            {
                lock (_tunnels)
                {
                    return path switch
                    {
                        "/v1/tunnels/create" => Create(JsonNode.Parse(body)!),
                        "/v1/agents/rundata" => RunData(),
                        "/v1/tunnels/list" => TunnelList(),
                        _ => null,
                    };
                }
            }

            private string Create(JsonNode request)
            {
                if (request["endpoint"]!["type"]!.GetValue<string>() != "region")
                {
                    return Fail("EndpointNotAllowedForLinkedAgent");
                }

                if (AccountTunnelLimit <= _tunnels.Count)
                {
                    return Fail("AccountTunnelLimitReached");
                }

                var protocol = request["protocol"]!;
                var (tunnelType, portType, portCount) = protocol["type"]!.GetValue<string>() == "tunnel-type"
                    ? protocol["details"]!.GetValue<string>() switch
                    {
                        "minecraft-java" => ("minecraft-java", "tcp", 1),
                        "nethernet" => ("nethernet", "udp", 1),
                        var other => throw new NotSupportedException($"{other} is not modelled"),
                    }
                    : ((string?)null, protocol["details"]!["port_type"]!.GetValue<string>(), protocol["details"]!["port_count"]!.GetValue<int>());

                var tunnel = new LinkedTunnel(Guid.NewGuid(), request["name"]!.GetValue<string>(), tunnelType, portType, portCount, request["origin"]!["data"]!["config"]!.DeepClone());
                _tunnels.Add(tunnel);
                return Success($$"""{ "id": "{{tunnel.Id}}" }""");
            }

            private string RunData()
            {
                var tunnels = new JsonArray();
                var pending = new JsonArray();
                foreach (var t in _tunnels)
                {
                    if (t.State == LinkedTunnelState.Allocated)
                    {
                        tunnels.Add(new JsonObject
                        {
                            ["id"] = t.Id, ["internal_id"] = 1, ["name"] = t.Name, ["display_address"] = t.Address!.Value.DisplayAddress,
                            ["port_type"] = t.PortType, ["port_count"] = t.PortCount, ["tunnel_type"] = t.TunnelType, ["tunnel_type_display"] = t.TunnelType ?? "Custom",
                            ["agent_config"] = t.Config.DeepClone(), ["disabled_reason"] = null,
                        });
                    }
                    else
                    {
                        pending.Add(new JsonObject
                        {
                            ["id"] = t.Id, ["name"] = t.Name, ["tunnel_type"] = t.TunnelType, ["tunnel_type_display"] = t.TunnelType ?? "Custom",
                            ["port_type"] = t.PortType, ["port_count"] = t.PortCount,
                            ["status_msg"] = t.State == LinkedTunnelState.WaitingForUser ? "waiting for user" : "pending",
                        });
                    }
                }

                var data = new JsonObject
                {
                    ["agent_id"] = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", ["tunnels"] = tunnels, ["pending"] = pending, ["notices"] = new JsonArray(),
                    ["permissions"] = new JsonObject { ["is_self_managed"] = true, ["has_premium"] = false, ["account_status"] = "verified" },
                };
                return Success(data.ToJsonString());
            }

            private string TunnelList()
            {
                var tunnels = new JsonArray();
                foreach (var t in _tunnels)
                {
                    tunnels.Add(new JsonObject
                    {
                        ["id"] = t.Id, ["name"] = t.Name, ["tunnel_type"] = t.TunnelType, ["port_type"] = t.PortType, ["port_count"] = t.PortCount, ["user_enabled"] = true,
                        ["offline_reasons"] = t.State switch
                        {
                            LinkedTunnelState.WaitingForUser => new JsonArray("PublicAllocationMissing"),
                            LinkedTunnelState.Allocating => new JsonArray("PublicAllocationPending"),
                            _ => null,
                        },
                        ["public_allocations"] = t.State == LinkedTunnelState.Allocated
                            ? new JsonArray(new JsonObject { ["type"] = "PortAllocation", ["details"] = new JsonObject { ["port"] = t.Address!.Value.Port } })
                            : new JsonArray(),
                        ["nethernet_token"] = t.TunnelType == "nethernet" ? $"token-{t.Id:N}" : null,
                        ["origin"] = new JsonObject { ["type"] = "agent", ["details"] = new JsonObject { ["agent_id"] = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", ["config_data"] = t.Config.DeepClone() } },
                    });
                }

                return Success(new JsonObject { ["tunnels"] = tunnels }.ToJsonString());
            }

            private sealed record LinkedTunnel(Guid Id, string Name, string? TunnelType, string PortType, int PortCount, JsonNode Config)
            {
                public LinkedTunnelState State { get; set; } = LinkedTunnelState.WaitingForUser;

                public (string DisplayAddress, int Port)? Address { get; set; }
            }
        }
    }
}
