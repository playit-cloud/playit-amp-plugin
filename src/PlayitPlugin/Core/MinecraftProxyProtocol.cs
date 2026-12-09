using System.IO;
using System.Text.RegularExpressions;

namespace PlayitPlugin.Core
{
    /// <summary>
    /// Whether a Minecraft Java server expects a PROXY protocol header, which carries each player's real address.
    /// A server that expects it refuses connections without it, and one that doesn't refuses connections with it,
    /// so the tunnel's proxy_protocol must match the server's config.
    /// </summary>
    public static partial class MinecraftProxyProtocol
    {
        /// <summary>The tunnel's proxy_protocol value. Paper, Velocity and BungeeCord all read version 2.</summary>
        public const string TunnelValue = "proxy-protocol-v2";

        private const long MaxFileBytes = 1024 * 1024;

        /// <summary>The configs of the server software that supports it, relative to the AMP instance's folder.</summary>
        private static readonly (string Path, Regex Setting)[] Configs =
        [
            ("Minecraft/config/paper-global.yml", PaperSetting()),
            ("Minecraft/velocity.toml", VelocitySetting()),
            ("Minecraft/config.yml", BungeeCordSetting()),
        ];

        /// <summary>Null when the instance has none of these configs, such as a vanilla server.</summary>
        public static bool? ExpectedIn(string instanceDirectory)
        {
            bool? expected = null;
            foreach (var (relative, setting) in Configs)
            {
                var path = Path.Combine(instanceDirectory, relative);
                var file = new FileInfo(path);
                if (!file.Exists || MaxFileBytes < file.Length)
                {
                    continue;
                }

                foreach (var line in File.ReadLines(path))
                {
                    var match = setting.Match(line);
                    if (!match.Success)
                    {
                        continue;
                    }

                    if (match.Groups[1].Value == "true")
                    {
                        return true;
                    }

                    expected = false;
                }
            }

            return expected;
        }

        /* proxies.proxy-protocol */
        [GeneratedRegex(@"^\s*proxy-protocol:\s*(true|false)\s*(#.*)?$")]
        private static partial Regex PaperSetting();

        /* haproxy-protocol, at the top level */
        [GeneratedRegex(@"^haproxy-protocol\s*=\s*(true|false)\s*(#.*)?$")]
        private static partial Regex VelocitySetting();

        /* listeners[].proxy_protocol */
        [GeneratedRegex(@"^\s*-?\s*proxy_protocol:\s*(true|false)\s*(#.*)?$")]
        private static partial Regex BungeeCordSetting();
    }
}
