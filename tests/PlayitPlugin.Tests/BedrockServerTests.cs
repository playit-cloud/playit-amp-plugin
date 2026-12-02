using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PlayitPlugin.Core;
using Xunit;

namespace PlayitPlugin.Tests
{
    /// <summary>A Bedrock Dedicated Server instance with the ports AMP's template gives it.</summary>
    public sealed class BedrockServerTests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "playit-bedrock-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }

        [Fact]
        public async Task SettingUpMovesTheUdpPoolOntoTheGamePort()
        {
            /* a running server: the row asks for its UDP pool on the game port */
            var running = new FakeAmp(isRunning: true);
            using (var service = Service(running))
            {
                var row = BedrockRow(await service.GetStateAsync(fresh: false));
                Assert.Equal(("NotSetUp", "19133"), (row.BedrockState, row.PortRange));

                /* setting up moves the pool to 19133 alone, then starts BDS again, since AMP leaves it stopped */
                Assert.True((await service.SetUpBedrockAsync(row.Key)).Ok);
                Assert.Equal([("UDPTransportPort", 19133, 1)], running.PortChanges);
                Assert.Equal([FakeAmp.InstanceId], running.Starts);
                Assert.Equal("SetUp", BedrockRow(await service.GetStateAsync(fresh: false)).BedrockState);

                /* setting up again changes nothing */
                Assert.True((await service.SetUpBedrockAsync(row.Key)).Ok);
                Assert.Single(running.PortChanges);
            }

            /* a stopped server stays stopped */
            var stopped = new FakeAmp(isRunning: false);
            using (var service = Service(stopped))
            {
                Assert.True((await service.SetUpBedrockAsync(BedrockRow(await service.GetStateAsync(fresh: false)).Key)).Ok);
                Assert.Single(stopped.PortChanges);
                Assert.Empty(stopped.Starts);
            }
        }

        private static TunnelRowView BedrockRow(PluginStateView state)
        {
            return Assert.Single(state.Rows);
        }

        private PlayitService Service(FakeAmp amp)
        {
            var paths = new PluginPaths(Path.Combine(_directory, Guid.NewGuid().ToString("N")), Guid.NewGuid());
            return new PlayitService(paths, new PlayitEndpoints(new Uri("https://api.test"), new Uri("https://web.test")), new FakePlayit().Api_Http(), amp, amp, new SilentLog(), "test");
        }

        /// <summary>ADS for one Bedrock instance: its ports, port changes, and application starts.</summary>
        private sealed class FakeAmp(bool isRunning) : IGamePortSource, IInstanceRestarter
        {
            public static readonly Guid InstanceId = Guid.Parse("b3d1a0c4-6f1e-4b8e-9a52-1c2d3e4f5a6b");

            private readonly List<GamePort> _ports =
            [
                Port("ServerPortv4", "Server IPv4 Port", PortType.Both, 19133, 1),
                Port("ServerPortv6", "Server IPv6 Port", PortType.Udp, 19154, 1),
                Port("UDPTransportPort", "NetherNet UDP Transport Ports", PortType.Udp, 19134, 20),
            ];

            public List<(string Ref, int Port, int Count)> PortChanges { get; } = [];

            public List<Guid> Starts { get; } = [];

            public bool IsAvailable => true;

            public IReadOnlyList<GamePort> GetGamePorts() => _ports.ToList();

            public Task<string?> SetPortAsync(GamePort port, int number, int count)
            {
                PortChanges.Add((port.Ref, number, count));
                var index = _ports.FindIndex(p => p.Key == port.Key);
                _ports[index] = port with { Port = number, Count = count };
                return Task.FromResult<string?>(null);
            }

            public bool IsRunning(Guid instanceId) => isRunning;

            public Task<string?> RestartAsync(Guid instanceId) => Task.FromResult<string?>("not in tests");

            public Task<string?> StartAsync(Guid instanceId)
            {
                Starts.Add(instanceId);
                return Task.FromResult<string?>(null);
            }

            private static GamePort Port(string reference, string name, PortType protocol, int port, int count)
            {
                return new GamePort
                {
                    InstanceId = InstanceId,
                    InstanceName = "MinecraftBedrock01",
                    FriendlyName = "Bedrock",
                    Module = "GenericModule",
                    AppName = "Minecraft Bedrock",
                    Node = "GenericModule.App.Ports.$" + reference,
                    Name = name,
                    Protocol = protocol,
                    Port = port,
                    Count = count,
                    LocalIp = "127.0.0.1",
                };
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
