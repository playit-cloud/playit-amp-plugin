using System;
using System.IO;
using PlayitPlugin.Core;
using Xunit;

namespace PlayitPlugin.Tests
{
    public sealed class MinecraftProxyProtocolTests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "playit-proxy-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }

        [Fact]
        public void ReadsTheSettingOfEachServerSoftware()
        {
            /* vanilla has none of the configs */
            Assert.Null(ExpectedWith());

            /* Paper: proxies.proxy-protocol */
            Assert.Equal(true, ExpectedWith(("Minecraft/config/paper-global.yml", "proxies:\n  bungee-cord:\n    online-mode: true\n  proxy-protocol: true\n")));
            Assert.Equal(false, ExpectedWith(("Minecraft/config/paper-global.yml", "proxies:\n  proxy-protocol: false # off\n")));

            /* Velocity: the top-level haproxy-protocol, not a key of the same name in a section */
            Assert.Equal(true, ExpectedWith(("Minecraft/velocity.toml", "bind = \"0.0.0.0:25577\"\nhaproxy-protocol = true\n")));
            Assert.Null(ExpectedWith(("Minecraft/velocity.toml", "[advanced]\n  haproxy-protocol = true\n")));

            /* BungeeCord: any listener with proxy_protocol on */
            Assert.Equal(true, ExpectedWith(("Minecraft/config.yml", "listeners:\n- host: 0.0.0.0:25577\n  proxy_protocol: false\n- host: 0.0.0.0:25578\n  proxy_protocol: true\n")));
        }

        private bool? ExpectedWith(params (string Path, string Text)[] files)
        {
            var instance = Path.Combine(_directory, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(instance);
            foreach (var (relative, text) in files)
            {
                var path = Path.Combine(instance, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
            }

            return MinecraftProxyProtocol.ExpectedIn(instance);
        }
    }
}
