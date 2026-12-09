using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using PlayitPlugin.Core;
using Xunit;

namespace PlayitPlugin.Tests
{
    /// <summary>The plugin created a tunnel for a Minecraft server on 25565, then AMP moved the server to 25570.</summary>
    public sealed class TunnelPortTests : IDisposable
    {
        private const string TunnelId = "11111111-1111-1111-1111-111111111111";

        private readonly string _directory = Path.Combine(Path.GetTempPath(), "playit-port-" + Guid.NewGuid().ToString("N"));
        private readonly GamePort _game = new()
        {
            InstanceId = Guid.Parse("5a3733d8-cfdf-47b7-81a4-03bc6df7cd47"),
            InstanceName = "Minecraft01",
            FriendlyName = "Survival",
            Module = "Minecraft",
            AppName = "Minecraft",
            Node = "MinecraftModule.Minecraft.PortNumber",
            Name = "Game Port",
            Protocol = PortType.Both,
            Port = 25570,
            Count = 1,
            LocalIp = "127.0.0.1",
        };

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }

        [Fact]
        public async Task TheTunnelFollowsItsGameToThePortAmpMovedItTo()
        {
            var playit = TunnelOnOldPort();
            using var service = ConnectedService(playit);

            /* the row keeps its tunnel and says it is moving it */
            var row = Assert.Single((await service.GetStateAsync(fresh: true)).Rows);
            Assert.Equal((Guid.Parse(TunnelId), true), (row.TunnelId, row.PortMismatch));
            Assert.Equal(new PortUpdateView(Failed: false, "Updating the tunnel's port to 25570."), row.PortUpdate);

            /* playit gets the tunnel's config back with only local_port changed */
            await Eventually(() => ConfigRequests(playit).Count > 0);
            var expected = JsonNode.Parse($$"""
                {
                  "tunnel_id": "{{TunnelId}}",
                  "new_agent_id": null,
                  "new_config": { "fields": [
                    { "name": "local_ip", "value": "127.0.0.1" },
                    { "name": "amp_id", "value": "{{_game.Key}}" },
                    { "name": "local_port", "value": "25570" }
                  ] }
                }
                """);
            Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(ConfigRequests(playit)[0])), ConfigRequests(playit)[0]);

            /* playit still shows the old port, and the refresh doesn't send the move again */
            await service.GetStateAsync(fresh: true);
            Assert.Single(ConfigRequests(playit));
        }

        [Fact]
        public async Task WithAutomaticMovesOffTheRowOffersTheMove()
        {
            var playit = TunnelOnOldPort();
            using var service = ConnectedService(playit);
            service.SetRemapPorts(false);

            var state = await service.GetStateAsync(fresh: true);
            var row = Assert.Single(state.Rows);
            Assert.Equal((false, true, (PortUpdateView?)null), (state.RemapPorts, row.PortMismatch, row.PortUpdate));
            Assert.Empty(ConfigRequests(playit));

            /* the user's click moves it */
            Assert.True((await service.UpdateTunnelPortAsync(_game.Key)).Ok);
            Assert.Single(ConfigRequests(playit));
        }

        [Fact]
        public async Task TheRowOffersToMatchTheServersProxyProtocol()
        {
            var playit = TunnelOnOldPort();
            using var service = ConnectedService(playit, _game with { ProxyProtocol = true });
            service.SetRemapPorts(false);

            /* the server expects a PROXY protocol header and the tunnel sends none */
            Assert.Equal("ServerExpectsHeader", Assert.Single((await service.GetStateAsync(fresh: true)).Rows).ProxyProtocolMismatch);

            /* the user's click turns it on and keeps the other fields, the old port included */
            Assert.True((await service.MatchProxyProtocolAsync(_game.Key)).Ok);
            var expected = JsonNode.Parse($$"""
                {
                  "tunnel_id": "{{TunnelId}}",
                  "new_agent_id": null,
                  "new_config": { "fields": [
                    { "name": "local_ip", "value": "127.0.0.1" },
                    { "name": "local_port", "value": "25565" },
                    { "name": "amp_id", "value": "{{_game.Key}}" },
                    { "name": "proxy_protocol", "value": "proxy-protocol-v2" }
                  ] }
                }
                """);
            var request = Assert.Single(ConfigRequests(playit));
            Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(request)), request);

            /* a server with it off and a tunnel without it agree */
            using var plain = ConnectedService(TunnelOnOldPort(), _game with { ProxyProtocol = false });
            plain.SetRemapPorts(false);
            Assert.Null(Assert.Single((await plain.GetStateAsync(fresh: true)).Rows).ProxyProtocolMismatch);
        }

        private FakePlayit TunnelOnOldPort()
        {
            var config = $$"""{ "fields": [ { "name": "local_ip", "value": "127.0.0.1" }, { "name": "local_port", "value": "25565" }, { "name": "amp_id", "value": "{{_game.Key}}" } ] }""";
            return new FakePlayit()
                .Respond("/v1/agents/rundata", FakePlayit.Success($$"""
                    { "agent_id": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
                      "tunnels": [ { "id": "{{TunnelId}}", "name": "Survival", "display_address": "survival.gl.joinmc.link", "port_type": "tcp", "port_count": 1, "tunnel_type": "minecraft-java", "agent_config": {{config}}, "disabled_reason": null } ],
                      "pending": [], "notices": [], "permissions": { "is_self_managed": true, "has_premium": false, "account_status": "verified" } }
                    """))
                .Respond("/v1/tunnels/list", FakePlayit.Success($$"""
                    { "tunnels": [ { "id": "{{TunnelId}}", "name": "Survival", "tunnel_type": "minecraft-java", "port_type": "tcp", "port_count": 1,
                      "user_enabled": true, "offline_reasons": null, "public_allocations": [],
                      "origin": { "type": "agent", "details": { "config_data": {{config}} } } } ] }
                    """))
                .Respond("/v1/tunnels/config", FakePlayit.Success("null"));
        }

        /// <summary>Connected to playit, with playitd left off.</summary>
        private PlayitService ConnectedService(FakePlayit playit, GamePort? game = null)
        {
            var paths = new PluginPaths(Path.Combine(_directory, Guid.NewGuid().ToString("N")), Guid.NewGuid());
            Directory.CreateDirectory(paths.DataDirectory);
            new SecretFile(paths.SecretFile).Write("0f0e0d0c0b0a09080706050403020100ffeeddccbbaa99887766554433221100");
            File.WriteAllText(paths.AgentStoppedFile, "");
            var service = new PlayitService(paths, new PlayitEndpoints(new Uri("https://api.test"), new Uri("https://web.test")), playit.Api_Http(), new FixedPorts([game ?? _game]), new NoRestarts(), new SilentLog(), "test");
            service.Start();
            return service;
        }

        private static List<string> ConfigRequests(FakePlayit playit)
        {
            lock (playit.Requests)
            {
                return playit.Requests.Where(r => r.Path == "/v1/tunnels/config").Select(r => r.Body).ToList();
            }
        }

        /// <summary>Automatic moves run in the background, so the request arrives after GetState returns.</summary>
        private static async Task Eventually(Func<bool> condition)
        {
            var waited = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "timed out");
                await Task.Delay(10);
            }
        }

        private sealed class FixedPorts(IReadOnlyList<GamePort> ports) : IGamePortSource
        {
            public bool IsAvailable => true;

            public IReadOnlyList<GamePort> GetGamePorts() => ports;

            public Task<string?> SetPortAsync(GamePort port, int number, int count) => Task.FromResult<string?>("not in tests");
        }

        private sealed class NoRestarts : IInstanceRestarter
        {
            public bool IsRunning(Guid instanceId) => false;

            public Task<string?> RestartAsync(Guid instanceId) => Task.FromResult<string?>("not in tests");

            public Task<string?> StartAsync(Guid instanceId) => Task.FromResult<string?>("not in tests");
        }

        private sealed class SilentLog : IPluginLog
        {
            public void Info(string message) { }

            public void Warning(string message) { }

            public void Error(string message) { }
        }
    }
}
