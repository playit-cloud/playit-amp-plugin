using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using PlayitPlugin.Core;
using Xunit;

namespace PlayitPlugin.Tests
{
    /// <summary>The user gets a link code on playit.gg, enters it in the plugin, and approves the new agent on playit.gg.</summary>
    public sealed class AgentLinkTests : IDisposable
    {
        private const string Secret = "0f0e0d0c0b0a09080706050403020100ffeeddccbbaa99887766554433221100";
        private const string ApprovalUrl = "https://web.test/account/agents/link/cccccccc-cccc-cccc-cccc-cccccccccccc";
        private static readonly Guid AgentId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

        private readonly string _directory = Path.Combine(Path.GetTempPath(), "playit-link-" + Guid.NewGuid().ToString("N"));
        private readonly PluginPaths _paths;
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
            Port = 25565,
            Count = 1,
            LocalIp = "127.0.0.1",
        };

        public AgentLinkTests()
        {
            _paths = new PluginPaths(_directory);
            Directory.CreateDirectory(_directory);
        }

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }

        [Fact]
        public async Task ASubmittedCodeWaitsForApprovalThenStartsTheAgent()
        {
            var playit = new FakePlayit()
                .Respond("/v1/agents/link/submit", FakePlayit.LinkSubmitted(AgentId, Secret))
                .Respond("/v1/agents/link/status", FakePlayit.LinkStatus("pending"));
            using var service = NewService(playit);
            service.Start();

            /* the key is saved, and the panel shows where to approve it */
            Assert.True((await service.ConnectAsync(" ABCD-EFGH ", CancellationToken.None)).Ok);
            Assert.Equal(Secret, new SecretFile(_paths.SecretFile).Read());
            var state = await service.GetStateAsync();
            Assert.Equal(("WaitingForApproval", ApprovalUrl, "https://web.test/account/agents/link"), (state.Phase, state.ApprovalUrl, state.LinkCodeUrl));
            Assert.Equal("ABCD-EFGH", JsonBody(playit, "/v1/agents/link/submit")["code"]!.GetValue<string>());

            /* playitd doesn't start before approval, since playit refuses a pending key */
            await Eventually(() => Paths(playit).Count(p => p == "/v1/agents/link/status") >= 2);
            Assert.DoesNotContain(Paths(playit), p => p.Contains("/releases/download/"));

            /* approved: the key stays and playitd starts with it, downloaded first */
            playit.Respond("/v1/agents/link/status", FakePlayit.LinkStatus("approved"));
            await Eventually(() => Paths(playit).Any(p => p.Contains($"/releases/download/v{AgentRelease.Version}/")));
            Assert.Equal(Secret, new SecretFile(_paths.SecretFile).Read());
            Assert.False(File.Exists(_paths.PendingLinkFile));
        }

        [Fact]
        public async Task ARejectedOrExpiredLinkDiscardsTheKeyAndAsksForANewCode()
        {
            /* rejected on playit.gg */
            await AssertLinkEnds("rejected", "The connection was rejected on playit.gg.");

            /* not approved within 24 hours */
            await AssertLinkEnds("expired", "The connection was not approved within 24 hours. Get a new link code to connect again.");
        }

        [Fact]
        public async Task EachRefusedCodeShowsWhyAndSavesNothing()
        {
            var refusals = new (HttpStatusCode Status, string Body, string Message)[]
            {
                (HttpStatusCode.BadRequest, FakePlayit.Fail("CodeNotFound"), "That code was not found. Check the code and try again."),
                (HttpStatusCode.BadRequest, FakePlayit.Fail("CodeExpired"), "That code has expired. Get a new code on playit.gg."),
                (HttpStatusCode.BadRequest, FakePlayit.Fail("CodeAlreadyUsed"), "That code was already used. Get a new code on playit.gg."),
                (HttpStatusCode.BadRequest, FakePlayit.Fail("AgentVersionNotFound"), "This plugin version is not registered with playit.gg. Update the plugin, then try again."),
                (HttpStatusCode.BadRequest, FakePlayit.RateLimited(), "playit.gg returned an error (validation): too many attempts"),
                (HttpStatusCode.BadGateway, "<html>502</html>", "Could not reach playit.gg: HTTP 502 with a response that isn't playit's"),
            };

            foreach (var (status, body, message) in refusals)
            {
                var playit = new FakePlayit().RespondWithStatus("/v1/agents/link/submit", status, body);
                using var service = NewService(playit);
                service.Start();

                var result = await service.ConnectAsync("ABCD-EFGH", CancellationToken.None);

                Assert.Equal((false, message), (result.Ok, result.Message));
                Assert.Equal("NotConnected", (await service.GetStateAsync()).Phase);
                Assert.False(File.Exists(_paths.SecretFile));
                Assert.False(File.Exists(_paths.PendingLinkFile));
                Assert.Equal("/v1/agents/link/submit", Assert.Single(Paths(playit)));
            }
        }

        [Fact]
        public async Task AnAmpRestartWhileWaitingKeepsWaitingWithTheSameKey()
        {
            var before = new FakePlayit()
                .Respond("/v1/agents/link/submit", FakePlayit.LinkSubmitted(AgentId, Secret))
                .Respond("/v1/agents/link/status", FakePlayit.LinkStatus("pending"));
            using (var service = NewService(before))
            {
                service.Start();
                Assert.True((await service.ConnectAsync("ABCD-EFGH", CancellationToken.None)).Ok);
            }

            /* AMP restarted */
            var after = new FakePlayit().Respond("/v1/agents/link/status", FakePlayit.LinkStatus("pending"));
            using var restarted = NewService(after);
            restarted.Start();

            var state = await restarted.GetStateAsync();
            Assert.Equal(("WaitingForApproval", ApprovalUrl), (state.Phase, state.ApprovalUrl));
            await Eventually(() => Paths(after).Contains("/v1/agents/link/status"));
            Assert.Equal(Secret, JsonBody(after, "/v1/agents/link/status")["agent_secret_key"]!.GetValue<string>());
            Assert.DoesNotContain("/v1/agents/link/submit", Paths(after));
        }

        [Fact]
        public async Task AKeySavedBeforeLinkCodesIsUsedAsIs()
        {
            /* playit.toml from a claim, the plugin's earlier way to connect. The agent is stopped, so nothing downloads. */
            File.WriteAllText(_paths.SecretFile, $"secret_key = \"{Secret}\"\n");
            File.WriteAllText(_paths.AgentStoppedFile, "");
            var playit = new FakePlayit()
                .Respond("/v1/agents/rundata", FakePlayit.Success("""
                    { "agent_id": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "tunnels": [], "pending": [], "notices": [],
                      "permissions": { "is_self_managed": true, "has_premium": false, "account_status": "verified" } }
                    """))
                .Respond("/v1/tunnels/list", FakePlayit.Success("""{ "tunnels": [] }"""));
            using var service = NewService(playit);
            service.Start();

            Assert.Equal("Connected", (await service.GetStateAsync(fresh: true)).Phase);
            Assert.Equal($"Agent-Key {Secret}", playit.Requests.First(r => r.Path == "/v1/agents/rundata").Authorization);
            Assert.DoesNotContain(Paths(playit), p => p.StartsWith("/v1/agents/link/", StringComparison.Ordinal));
            Assert.Equal($"secret_key = \"{Secret}\"\n", File.ReadAllText(_paths.SecretFile));
        }

        [Fact]
        public async Task ATunnelIsCreatedOnceWithoutAClickAndWaitsForTheOwner()
        {
            var playit = new FakePlayit().WithLinkedAgentTunnels();
            using var service = ConnectedService(playit, new FakeAmp(_game));

            /* created once connected, with no call from the panel. Without an address, the row links to its approval on playit.gg */
            await Eventually(() => Creates(playit) == 1);
            var row = Assert.Single((await service.GetStateAsync(fresh: true)).Rows);
            Assert.NotNull(row.TunnelId);
            Assert.Equal($"https://web.test/account/tunnels/{row.TunnelId}/overview?modal=approve-tunnel", row.ApproveUrl);
            Assert.Null(row.Address);
            Assert.Null(row.TunnelProblem);

            /* later checks find the waiting tunnel instead of creating another */
            await service.CheckTunnelsAsync(DateTime.UtcNow);
            await service.GetStateAsync(fresh: true);
            await service.CheckTunnelsAsync(DateTime.UtcNow.AddMinutes(10));
            Assert.Equal(1, Creates(playit));
            Assert.DoesNotContain("/v1/tunnels/alloc-restore", Paths(playit));

            /* the owner approved, and playit is allocating the address */
            playit.ApproveTunnel(row.TunnelId!.Value);
            row = Assert.Single((await service.GetStateAsync(fresh: true)).Rows);
            Assert.Null(row.ApproveUrl);
            Assert.Null(row.Address);
            Assert.Null(row.TunnelProblem);

            /* allocated */
            playit.AllocateTunnel(row.TunnelId!.Value, "survival.gl.joinmc.link", 41234);
            row = Assert.Single((await service.GetStateAsync(fresh: true)).Rows);
            Assert.Equal("survival.gl.joinmc.link:41234", row.Address);
            Assert.Null(row.ApproveUrl);
        }

        [Fact]
        public async Task AnInstanceAddedLaterGetsItsTunnel()
        {
            var playit = new FakePlayit().WithLinkedAgentTunnels();
            var amp = new FakeAmp(_game);
            using var service = ConnectedService(playit, amp);
            await Eventually(() => Creates(playit) == 1);

            amp.Ports.Add(_game with { InstanceId = Guid.NewGuid(), InstanceName = "Minecraft02", FriendlyName = "Creative", Port = 25566 });
            await service.CheckTunnelsAsync(DateTime.UtcNow);

            var rows = (await service.GetStateAsync(fresh: true)).Rows;
            Assert.Equal(2, Creates(playit));
            Assert.Equal(2, rows.Select(r => r.TunnelId).OfType<Guid>().Distinct().Count());
        }

        [Fact]
        public async Task AFailedCreateShowsOnItsRowAndWaitsFiveMinutesBeforeTheNextTry()
        {
            var playit = new FakePlayit().WithLinkedAgentTunnels();
            playit.SetAccountTunnelLimit(0);
            using var service = ConnectedService(playit, new FakeAmp(_game));

            var row = Assert.Single((await Eventually(service, s => s.Rows.Single().TunnelProblem != null)).Rows);
            Assert.Equal(("Your playit.gg account has reached its tunnel limit.", (Guid?)null), (row.TunnelProblem, row.TunnelId));
            var failedBy = DateTime.UtcNow;

            /* checks and refreshes within five minutes don't try again, even though playit would now accept it */
            playit.SetAccountTunnelLimit(100);
            await service.CheckTunnelsAsync(failedBy);
            await service.GetStateAsync(fresh: true);
            await service.CheckTunnelsAsync(failedBy.AddMinutes(4));
            row = Assert.Single((await service.GetStateAsync(fresh: true)).Rows);
            Assert.Equal((1, "Your playit.gg account has reached its tunnel limit."), (Creates(playit), row.TunnelProblem));

            /* five minutes later it is tried again */
            await service.CheckTunnelsAsync(failedBy.AddMinutes(5));
            row = Assert.Single((await service.GetStateAsync(fresh: true)).Rows);
            Assert.Equal(2, Creates(playit));
            Assert.NotNull(row.TunnelId);
            Assert.Null(row.TunnelProblem);
        }

        [Fact]
        public async Task CreatingAGeyserTunnelChangesNoConfigAndRestartsNothing()
        {
            var config = Path.Combine(_directory, "geyser", "config.yml");
            Directory.CreateDirectory(Path.GetDirectoryName(config)!);
            const string Yaml = "bedrock:\n  port: 19156\njava:\n  address: 127.0.0.1\n  port: 25565\n";
            File.WriteAllText(config, Yaml);
            var geyser = _game with
            {
                InstanceId = Guid.NewGuid(), InstanceName = "Geyser01", FriendlyName = "Geyser", Module = "Geyser", AppName = "Geyser",
                Node = "GenericModule.App.Ports.$ServerPort", Name = "Server Port", Port = 19156, Geyser = GeyserConfig.FindIn(_directory, isGeyserTemplate: true),
            };
            var playit = new FakePlayit().WithLinkedAgentTunnels();
            var amp = new FakeAmp(geyser);
            using var service = ConnectedService(playit, amp);

            await Eventually(() => Creates(playit) == 1);
            await service.CheckTunnelsAsync(DateTime.UtcNow);

            var row = Assert.Single((await service.GetStateAsync(fresh: true)).Rows);
            Assert.Equal((true, "NotSetUp"), (row.IsGeyser, row.GeyserState));
            Assert.Equal(Yaml, File.ReadAllText(config));
            Assert.Empty(amp.Changes);
        }

        private async Task AssertLinkEnds(string status, string message)
        {
            var playit = new FakePlayit()
                .Respond("/v1/agents/link/submit", FakePlayit.LinkSubmitted(AgentId, Secret))
                .Respond("/v1/agents/link/status", FakePlayit.LinkStatus("pending"), FakePlayit.LinkStatus(status));
            using var service = NewService(playit);
            service.Start();
            Assert.True((await service.ConnectAsync("ABCD-EFGH", CancellationToken.None)).Ok);

            var state = await Eventually(service, s => s.Phase == "NotConnected");
            Assert.Equal((message, null), (state.Message, state.ApprovalUrl));
            Assert.False(File.Exists(_paths.SecretFile));
            Assert.False(File.Exists(_paths.PendingLinkFile));
        }

        private PlayitService NewService(FakePlayit playit, FakeAmp? amp = null)
        {
            var endpoints = new PlayitEndpoints(new Uri("https://api.test"), new Uri("https://web.test"));
            amp ??= new FakeAmp();
            return new PlayitService(_paths, endpoints, playit.Api_Http(), amp, amp, new SilentLog(), "0.2.3", TimeSpan.FromMilliseconds(10));
        }

        /// <summary>A started service with a saved agent. The agent is stopped, so playitd isn't downloaded.</summary>
        private PlayitService ConnectedService(FakePlayit playit, FakeAmp amp)
        {
            new SecretFile(_paths.SecretFile).Write(Secret);
            File.WriteAllText(_paths.AgentStoppedFile, "");
            var service = NewService(playit, amp);
            service.Start();
            return service;
        }

        private static int Creates(FakePlayit playit)
        {
            return Paths(playit).Count(p => p == "/v1/tunnels/create");
        }

        private static List<string> Paths(FakePlayit playit)
        {
            lock (playit.Requests)
            {
                return playit.Requests.Select(r => r.Path).ToList();
            }
        }

        private static System.Text.Json.Nodes.JsonNode JsonBody(FakePlayit playit, string path)
        {
            lock (playit.Requests)
            {
                return System.Text.Json.Nodes.JsonNode.Parse(playit.Requests.Last(r => r.Path == path).Body)!;
            }
        }

        /// <summary>Waiting for approval runs in the background, so its requests arrive after the call that started it returns.</summary>
        private static async Task Eventually(Func<bool> condition)
        {
            var waited = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "timed out");
                await Task.Delay(10);
            }
        }

        private static async Task<PluginStateView> Eventually(PlayitService service, Func<PluginStateView, bool> condition)
        {
            var waited = Stopwatch.StartNew();
            var state = await service.GetStateAsync();
            while (!condition(state))
            {
                Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "timed out");
                await Task.Delay(10);
                state = await service.GetStateAsync();
            }

            return state;
        }

        /// <summary>AMP's instances, all running. Records each change the plugin asks AMP for.</summary>
        private sealed class FakeAmp(params GamePort[] ports) : IGamePortSource, IInstanceRestarter
        {
            public List<GamePort> Ports { get; } = [.. ports];

            public List<string> Changes { get; } = [];

            public bool IsAvailable => true;

            public IReadOnlyList<GamePort> GetGamePorts() => Ports.ToList();

            public Task<string?> SetPortAsync(GamePort port, int number, int count) => Record($"set port {port.Key}");

            public bool IsRunning(Guid instanceId) => true;

            public Task<string?> RestartAsync(Guid instanceId) => Record($"restart {instanceId}");

            public Task<string?> StartAsync(Guid instanceId) => Record($"start {instanceId}");

            private Task<string?> Record(string change)
            {
                lock (Changes)
                {
                    Changes.Add(change);
                }

                return Task.FromResult<string?>(null);
            }
        }

        private sealed class SilentLog : IPluginLog
        {
            public void Info(string message) { }

            public void Warning(string message) { }

            public void Error(string message) { }
        }
    }
}
