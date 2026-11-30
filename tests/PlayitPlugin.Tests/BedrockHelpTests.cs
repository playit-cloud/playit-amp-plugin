using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using PlayitPlugin.Core;
using Xunit;

namespace PlayitPlugin.Tests
{
    public sealed class BedrockHelpTests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "playit-help-" + Guid.NewGuid().ToString("N"));

        public BedrockHelpTests()
        {
            Directory.CreateDirectory(Path.Combine(_directory, "geyser"));
            File.WriteAllText(Path.Combine(_directory, "geyser", "config.yml"), "bedrock:\n  port: 19133\n  transport: nethernet\n");
        }

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }

        [Fact]
        public async Task ListsTheGeyserTheTabShows()
        {
            var geyserPort = new GamePort
            {
                InstanceId = Guid.NewGuid(),
                InstanceName = "Geyser01",
                FriendlyName = "Geyser",
                Module = "GenericModule",
                AppName = "Geyser",
                Node = "GenericModule.App.Ports.$ServerPort",
                Name = "Server Port",
                Protocol = PortType.Both,
                Port = 19156,
                Count = 1,
                LocalIp = "127.0.0.1",
                Geyser = GeyserConfig.FindIn(_directory, isGeyserTemplate: true),
            };
            using var service = new PlayitService(
                new PluginPaths(Path.Combine(_directory, "playit"), Guid.NewGuid()),
                new PlayitEndpoints(new Uri("https://api.test"), new Uri("https://web.test")),
                new FakePlayit().Api_Http(),
                new FixedPorts([geyserPort]),
                new FakeInstances(),
                new SilentLog(),
                "test");

            /* a Geyser that has run lists the settings to change */
            var geyser = Assert.Single((await service.GetBedrockHelpAsync()).Geysers);
            Assert.Equal("Geyser", geyser.ServerName);
            Assert.Contains(geyser.Settings, s => s.Setting == "bedrock.signaling.mode" && !s.IsCorrect);

            /* a new Geyser instance hasn't written config.yml yet, but is still Geyser */
            File.Delete(Path.Combine(_directory, "geyser", "config.yml"));
            var notStarted = Assert.Single((await service.GetBedrockHelpAsync()).Geysers);
            Assert.Equal(("Start Geyser once so Geyser creates its config.", false), (notStarted.Problem, notStarted.IsSetUp));
        }

        [Fact]
        public async Task BedrockRowReportsGeyserStatus()
        {
            const string token = "pnx1.6.c2VjcmV0";
            var bedrockServer = Port("MinecraftBedrock", "Minecraft Bedrock", "ServerPortv4", 19132, geyser: null);
            var geyserServer = Port("Geyser", "Geyser", "ServerPort", 19156, GeyserConfig.FindIn(_directory, isGeyserTemplate: true));
            var instances = new FakeInstances();

            /* no Geyser in the install */
            using (var service = ConnectedService([bedrockServer], NetherNetTunnelFor(geyserServer, token), instances))
            {
                Assert.Equal("Missing", BedrockRow(await service.GetStateAsync(fresh: true)).BedrockGeyser);
            }

            using (var service = ConnectedService([bedrockServer, geyserServer], NetherNetTunnelFor(geyserServer, token), instances))
            {
                /* Geyser with a tunnel, but its config points elsewhere */
                Assert.Equal("NotSetUp", BedrockRow(await service.GetStateAsync(fresh: true)).BedrockGeyser);

                /* Geyser's config points at its tunnel, but its server is stopped */
                geyserServer.Geyser!.SetUpFor(token);
                Assert.Equal("NotRunning", BedrockRow(await service.GetStateAsync(fresh: true)).BedrockGeyser);

                /* Geyser is set up and running */
                instances.Running.Add(geyserServer.InstanceId);
                Assert.Equal("SetUp", BedrockRow(await service.GetStateAsync(fresh: true)).BedrockGeyser);
            }
        }

        private static TunnelRowView BedrockRow(PluginStateView state)
        {
            return Assert.Single(state.Rows, r => r.Help == "Bedrock");
        }

        private static GamePort Port(string name, string app, string reference, int port, GeyserConfig? geyser)
        {
            return new GamePort
            {
                InstanceId = Guid.NewGuid(),
                InstanceName = name + "01",
                FriendlyName = name,
                Module = "GenericModule",
                AppName = app,
                Node = "GenericModule.App.Ports.$" + reference,
                Name = "Server Port",
                Protocol = PortType.Both,
                Port = port,
                Count = 1,
                LocalIp = "127.0.0.1",
                Geyser = geyser,
            };
        }

        /// <summary>A service connected to an agent whose only tunnel is a nethernet tunnel, with playitd left off.</summary>
        private PlayitService ConnectedService(IReadOnlyList<GamePort> ports, FakePlayit playit, FakeInstances instances)
        {
            var paths = new PluginPaths(Path.Combine(_directory, "playit-" + Guid.NewGuid().ToString("N")), Guid.NewGuid());
            Directory.CreateDirectory(paths.DataDirectory);
            new SecretFile(paths.SecretFile).Write("0f0e0d0c0b0a09080706050403020100ffeeddccbbaa99887766554433221100");
            File.WriteAllText(paths.AgentStoppedFile, "");
            var service = new PlayitService(paths, new PlayitEndpoints(new Uri("https://api.test"), new Uri("https://web.test")), playit.Api_Http(), new FixedPorts(ports), instances, new SilentLog(), "test");
            service.Start();
            return service;
        }

        /// <summary>The NetherNet tunnel the plugin created for <paramref name="geyser"/>.</summary>
        private static FakePlayit NetherNetTunnelFor(GamePort geyser, string token)
        {
            var config = $$"""{ "fields": [ { "name": "local_port", "value": "{{geyser.Port}}" }, { "name": "amp_id", "value": "{{geyser.Key}}" } ] }""";
            return new FakePlayit()
                .Respond("/v1/agents/rundata", FakePlayit.Success($$"""
                    { "agent_id": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
                      "tunnels": [ { "id": "66666666-6666-6666-6666-666666666666", "name": "Geyser", "display_address": "g.ply.gg:51234", "port_type": "udp", "port_count": 1, "tunnel_type": "nethernet", "agent_config": {{config}}, "disabled_reason": null } ],
                      "pending": [], "notices": [], "permissions": { "is_self_managed": true, "has_premium": false, "account_status": "verified" } }
                    """))
                .Respond("/v1/tunnels/list", FakePlayit.Success($$"""
                    { "tunnels": [ { "id": "66666666-6666-6666-6666-666666666666", "name": "Geyser", "tunnel_type": "nethernet", "port_type": "udp", "port_count": 1,
                      "user_enabled": true, "offline_reasons": null, "public_allocations": [], "nethernet_token": "{{token}}",
                      "origin": { "type": "agent", "details": { "config_data": {{config}} } } } ] }
                    """));
        }

        private sealed class FixedPorts(IReadOnlyList<GamePort> ports) : IGamePortSource
        {
            public bool IsAvailable => true;

            public IReadOnlyList<GamePort> GetGamePorts() => ports;
        }

        private sealed class FakeInstances : IInstanceRestarter
        {
            public HashSet<Guid> Running { get; } = [];

            public bool IsRunning(Guid instanceId) => Running.Contains(instanceId);

            public Task<string?> RestartAsync(Guid instanceId) => Task.FromResult<string?>("not in tests");
        }

        private sealed class SilentLog : IPluginLog
        {
            public void Info(string message) { }

            public void Warning(string message) { }

            public void Error(string message) { }
        }
    }
}
