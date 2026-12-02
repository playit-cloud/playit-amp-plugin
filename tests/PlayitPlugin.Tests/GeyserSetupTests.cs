using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PlayitPlugin.Core;
using Xunit;

namespace PlayitPlugin.Tests
{
    /// <summary>The Set up Geyser dialog for AMP's Geyser instance, which forwards players to a Java instance.</summary>
    public sealed class GeyserSetupTests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "playit-geyser-setup-" + Guid.NewGuid().ToString("N"));

        public GeyserSetupTests()
        {
            Directory.CreateDirectory(Path.Combine(_directory, "geyser"));
            File.WriteAllText(Path.Combine(_directory, "geyser", "config.yml"), """
                bedrock:
                  port: 19156
                java:
                  address: 127.0.0.1
                  port: 25570

                """);
        }

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }

        [Fact]
        public async Task TheDialogAsksWhichJavaInstanceGeyserForwardsTo()
        {
            var geyser = Port("Geyser", "Geyser", "GenericModule.App.Ports.$ServerPort", 19156) with { Geyser = GeyserConfig.FindIn(_directory, isGeyserTemplate: true) };
            var survival = Port("Survival", "Minecraft", "MinecraftModule.Minecraft.PortNumber", 25565);
            var creative = Port("Creative", "Minecraft", "MinecraftModule.Minecraft.PortNumber", 25570);

            /* every Java instance is offered, and the one config.yml forwards to is picked */
            using (var service = Service([geyser, survival, creative]))
            {
                var dialog = await service.GetGeyserSetupAsync(geyser.Key, javaKey: null);
                Assert.Equal(["Creative (127.0.0.1:25570)", "Survival (127.0.0.1:25565)"], dialog.JavaInstances!.Select(j => j.Name).Order());
                Assert.Equal(creative.Key, dialog.JavaKey);
                Assert.Equal(("java.port", "25570", true), JavaPort(dialog));

                /* picking another instance shows the port change */
                dialog = await service.GetGeyserSetupAsync(geyser.Key, survival.Key);
                Assert.Equal((survival.Key, ("java.port", "25570", false)), (dialog.JavaKey, JavaPort(dialog)));
            }

            /* a single Java instance is picked even when config.yml names another */
            using (var service = Service([geyser, survival]))
            {
                Assert.Equal(survival.Key, (await service.GetGeyserSetupAsync(geyser.Key, javaKey: null)).JavaKey);
            }

            /* with no Java instance there is nothing to pick */
            using (var service = Service([geyser]))
            {
                var dialog = await service.GetGeyserSetupAsync(geyser.Key, javaKey: null);
                Assert.Equal((0, (string?)null), (dialog.JavaInstances!.Count, dialog.JavaKey));
                Assert.DoesNotContain(dialog.Settings, s => s.Setting.StartsWith("java.", StringComparison.Ordinal));
            }

            /* a Geyser plugin forwards to the instance it runs in, so it isn't asked */
            var plugin = Port("Survival", "Minecraft", "Geyser.bedrock.port", 19132) with { Geyser = GeyserConfig.At(Path.Combine(_directory, "geyser", "config.yml"), isStandalone: false) };
            using (var service = Service([survival, plugin]))
            {
                Assert.Null((await service.GetGeyserSetupAsync(plugin.Key, javaKey: null)).JavaInstances);
            }
        }

        private static (string Setting, string Current, bool IsCorrect) JavaPort(GeyserSetupView dialog)
        {
            var port = Assert.Single(dialog.Settings, s => s.Setting == "java.port");
            return (port.Setting, port.Current, port.IsCorrect);
        }

        private PlayitService Service(IReadOnlyList<GamePort> ports)
        {
            var paths = new PluginPaths(Path.Combine(_directory, Guid.NewGuid().ToString("N")), Guid.NewGuid());
            return new PlayitService(paths, new PlayitEndpoints(new Uri("https://api.test"), new Uri("https://web.test")), new FakePlayit().Api_Http(), new FixedPorts(ports), new NoRestarts(), new SilentLog(), "test");
        }

        private static GamePort Port(string name, string module, string node, int port)
        {
            return new GamePort
            {
                InstanceId = Guid.NewGuid(),
                InstanceName = name + "01",
                FriendlyName = name,
                Module = module,
                AppName = module,
                Node = node,
                Name = "Server Port",
                Protocol = PortType.Both,
                Port = port,
                Count = 1,
                LocalIp = "127.0.0.1",
            };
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
