using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using PlayitPlugin.Core;
using Xunit;

namespace PlayitPlugin.Tests
{
    public sealed class AgentStopTests : IDisposable
    {
        private const string Secret = "0f0e0d0c0b0a09080706050403020100ffeeddccbbaa99887766554433221100";

        private readonly string _directory = Path.Combine(Path.GetTempPath(), "playit-stop-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }

        [Fact]
        public async Task StoppedAgentStaysStoppedAcrossAmpRestarts()
        {
            /* the user stopped the agent, then AMP restarted */
            var paths = new PluginPaths(_directory, Guid.NewGuid());
            Directory.CreateDirectory(_directory);
            new SecretFile(paths.SecretFile).Write(Secret);
            File.WriteAllText(paths.AgentStoppedFile, "");

            using var service = NewService(paths);
            service.Start();
            var state = await service.GetStateAsync();

            /* still connected to the same agent, with playitd left off */
            Assert.Equal(("Connected", "Stopped", true), (state.Phase, state.AgentState, state.AgentStoppedByUser));
            Assert.Equal(Secret, new SecretFile(paths.SecretFile).Read());
        }

        private static PlayitService NewService(PluginPaths paths)
        {
            return new PlayitService(
                paths,
                new PlayitEndpoints(new Uri("https://api.test"), new Uri("https://web.test")),
                new FakePlayit().Api_Http(),
                new NoPorts(),
                new NoRestarts(),
                new SilentLog(),
                "test");
        }

        private sealed class NoPorts : IGamePortSource
        {
            public bool IsAvailable => true;

            public IReadOnlyList<GamePort> GetGamePorts() => [];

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
