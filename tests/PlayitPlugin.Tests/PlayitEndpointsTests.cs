using System;
using System.IO;
using PlayitPlugin.Core;
using Xunit;

namespace PlayitPlugin.Tests
{
    public sealed class PlayitEndpointsTests : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("playit-endpoints-").FullName;

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }

        [Fact]
        public void ALocalApiKeepsItsAgentApartFromTheProductionOne()
        {
            /* no endpoints.json: production, with the production agent's secret */
            Assert.Equal(PlayitEndpoints.Production, PlayitEndpoints.Load(_directory));
            Assert.Equal(Path.Combine(_directory, "playit.toml"), new PluginPaths(_directory).SecretFile);

            /* endpoints.json names a local API, and its agent's secret goes in another file */
            File.WriteAllText(Path.Combine(_directory, "endpoints.json"), """{ "api_base": "http://127.0.0.1:8080", "web_base": "http://localhost:5173" }""");
            var local = PlayitEndpoints.Load(_directory);
            Assert.Equal(("http://127.0.0.1:8080", "http://localhost:5173/"), (local.ApiBaseForAgent, local.WebBase.ToString()));
            Assert.Equal(Path.Combine(_directory, "playit.127.0.0.1-8080.toml"), new PluginPaths(_directory, local).SecretFile);

            /* a URL that isn't http or https stops the load instead of falling back to production */
            File.WriteAllText(Path.Combine(_directory, "endpoints.json"), """{ "api_base": "ftp://127.0.0.1", "web_base": "http://localhost:5173" }""");
            Assert.Throws<InvalidDataException>(() => PlayitEndpoints.Load(_directory));

            /* playitd_path runs another playitd against production, with the production agent's secret */
            File.WriteAllText(Path.Combine(_directory, "endpoints.json"), """{ "api_base": "https://api.playit.gg", "web_base": "https://playit.gg", "playitd_path": "dev/playitd" }""");
            var dev = PlayitEndpoints.Load(_directory);
            Assert.Equal(Path.Combine(_directory, "dev", "playitd"), dev.PlayitdPath);
            Assert.Equal(Path.Combine(_directory, "playit.toml"), new PluginPaths(_directory, dev).SecretFile);
        }
    }
}
