using System;
using System.IO;
using System.Linq;
using PlayitPlugin.Core;
using Xunit;

namespace PlayitPlugin.Tests
{
    public sealed class GeyserConfigTests : IDisposable
    {
        private const string Token = "pnx1.12345.c2VjcmV0LXRva2Vu";

        /* trimmed from Geyser 2.12.1's generated config.yml, set up for another signaling service */
        private const string Geyser212 = """
            bedrock:
              # The IP address that Geyser will bind on to listen for incoming Bedrock connections.
              address: 0.0.0.0

              # The port that Geyser will listen on for incoming Bedrock connections.
              port: 19133

              # The UDP port used for NetherNet connections. When set to 0, Geyser uses the "port" value set above.
              webrtc-port: 0

              # How Bedrock players can connect. Changes require a restart.
              transport: nethernet

              # Signaling is how Bedrock players find this server to set up a NetherNet WebRTC connection to it.
              signaling:
                # How Bedrock players find this server when using NetherNet.
                mode: builtin

                advertise-addresses: []

                # Finds this server's public address through STUN when "advertise-addresses" is empty.
                stun-discovery: true

                # Settings for built-in signaling. Only used in the "builtin" and "hybrid" modes.
                builtin:
                  https:
                    certificate: ''

                # Settings for the external signaling service.
                nxs:
                  # Access token for the signaling service, or file:/path/to/token to read it from a file.
                  token: 'someone-elses-token'

                  # Address of the external signaling service (NXS).
                  endpoint: https://signaling.example.com

            # Network settings for the Java server connection
            java:
              address: 127.0.0.1

            advanced:
              nxs:
                assisted-joins: false

            """;

        private readonly string _directory = Path.Combine(Path.GetTempPath(), "playit-geyser-" + Guid.NewGuid().ToString("N"));

        public GeyserConfigTests()
        {
            Directory.CreateDirectory(Path.Combine(_directory, "geyser"));
        }

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }

        [Fact]
        public void SetsOnlyTheKeysPlayitNeeds()
        {
            var geyser = Write(Geyser212);
            Assert.False(geyser.IsSetUpFor(Token));

            geyser.SetUpFor(Token);

            Assert.True(geyser.IsSetUpFor(Token));
            Assert.Equal(Geyser212
                .Replace("mode: builtin", "mode: nxs")
                .Replace("stun-discovery: true", "stun-discovery: false")
                .Replace("token: 'someone-elses-token'", $"token: '{Token}'")
                .Replace("endpoint: https://signaling.example.com", "endpoint: https://nethernet.playit.gg"),
                File.ReadAllText(geyser.Path));

            /* the original is kept once, and a second run changes nothing */
            Assert.Equal(Geyser212, File.ReadAllText(geyser.Path + ".before-playit"));
            var once = File.ReadAllText(geyser.Path);
            geyser.SetUpFor(Token);
            Assert.Equal(once, File.ReadAllText(geyser.Path));

            /* a standalone Geyser is also pointed at the Java instance picked for it. The missing port goes inside java. */
            geyser.SetUpFor(Token, new JavaTarget("127.0.0.1", 25570));
            Assert.Equal(once.Replace("java:\n  address: 127.0.0.1\n", "java:\n  address: 127.0.0.1\n  port: 25570\n"), File.ReadAllText(geyser.Path));
            Assert.Equal(new JavaTarget("127.0.0.1", 25570), geyser.Java());
        }

        [Fact]
        public void ListsEachSettingAndWhetherItIsCorrect()
        {
            var geyser = Write(Geyser212);

            /* before the tunnel exists, the token can't be correct. Geyser 2.12 has webrtc-port but no clone-remote-port. */
            Assert.Equal(
                [
                    new GeyserSettingState("bedrock.transport", "nethernet", "nethernet", true),
                    new GeyserSettingState("bedrock.signaling.mode", "builtin", "nxs", false),
                    new GeyserSettingState("bedrock.signaling.stun-discovery", "true", "false", false),
                    new GeyserSettingState("bedrock.signaling.nxs.token", "set", "playit token", false, CurrentIsDescription: true, RecommendedIsDescription: true),
                    new GeyserSettingState("bedrock.signaling.nxs.endpoint", "https://signaling.example.com", "https://nethernet.playit.gg", false),
                    new GeyserSettingState("bedrock.webrtc-port", "0", "0", true),
                ],
                geyser.Settings(null));

            /* with a Java instance picked, its address and port come first */
            Assert.Equal(
                [
                    new GeyserSettingState("java.address", "127.0.0.1", "127.0.0.1", true),
                    new GeyserSettingState("java.port", "not set", "25570", false, CurrentIsDescription: true),
                ],
                geyser.Settings(null, new JavaTarget("127.0.0.1", 25570)).Take(2));

            /* once set up, every setting is correct, and the token shows as the playit token */
            geyser.SetUpFor(Token);
            Assert.All(geyser.Settings(Token), s => Assert.True(s.IsCorrect, s.Setting));
            Assert.Contains(new GeyserSettingState("bedrock.signaling.nxs.token", "playit token", "playit token", true, CurrentIsDescription: true, RecommendedIsDescription: true), geyser.Settings(Token));
        }

        [Fact]
        public void AddsMissingSignalingInsideTheBedrockSection()
        {
            var geyser = Write("""
                bedrock:
                  port: 19132
                  signaling: {}

                # Network settings for the Java server connection
                java:
                  address: 127.0.0.1

                """);

            geyser.SetUpFor(Token);

            /* the java comment stays with java, and keys this Geyser lacks such as clone-remote-port aren't invented */
            Assert.Equal($"""
                bedrock:
                  port: 19132
                  signaling:
                    mode: nxs
                    stun-discovery: false
                    nxs:
                      token: '{Token}'
                      endpoint: https://nethernet.playit.gg
                  transport: nethernet

                # Network settings for the Java server connection
                java:
                  address: 127.0.0.1

                """, File.ReadAllText(geyser.Path));
        }

        [Fact]
        public void RefusesTokensThatCouldEscapeTheYamlValue()
        {
            var geyser = Write(Geyser212);

            Assert.Throws<ArgumentException>(() => geyser.SetUpFor("x'\n  mode: builtin"));
            Assert.Equal(Geyser212, File.ReadAllText(geyser.Path));
        }

        [Fact]
        public void ReadsThePortGeyserListensOn()
        {
            Assert.Equal(19133, Write(Geyser212).BedrockPort());
            Assert.Equal(GeyserConfig.DefaultPort, Write("bedrock:\n  address: 0.0.0.0\n").BedrockPort());
        }

        private GeyserConfig Write(string text)
        {
            File.WriteAllText(Path.Combine(_directory, "geyser", "config.yml"), text);
            File.Delete(Path.Combine(_directory, "geyser", "config.yml.before-playit"));
            return GeyserConfig.FindIn(_directory, isGeyserTemplate: false)!;
        }
    }
}
