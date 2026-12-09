using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PlayitPlugin.Core
{
    /// <summary>
    /// Decides which tunnels each AMP instance needs. Games playit has a tunnel type for get the tunnels the game
    /// needs, found by the port names in AMP's template. Any other application gets a raw tunnel per port.
    /// </summary>
    public static partial class TunnelPlanner
    {
        public const string BedrockTunnelType = "nethernet-with-signaling";

        private const int MaxNameLength = 64;
        private const int MinPlayitTextLength = 3;

        /// <summary>
        /// Port refs come from CubeCoders' AMPTemplates repository and AMP's Minecraft and Rust modules. Apps are
        /// matched on their display name with everything but letters and digits removed. A trailing * matches
        /// variants such as "Palworld (Modded)".
        /// </summary>
        private static readonly GameProfile[] Profiles =
        [
            /* AMP's Minecraft module only runs Java servers */
            GameProfile.ForModule("Minecraft", new GameTunnel("minecraft-java", "Minecraft Java", PortType.Tcp, 1, "PortNumber")),
            GameProfile.ForModule("Rust", new GameTunnel("rust", "Rust", PortType.Udp, 1, "Port")),
            /* Bedrock Dedicated Server answers signaling on TCP and plays on UDP, both on the IPv4 port */
            GameProfile.ForApp(["minecraftbedrock"], new GameTunnel(BedrockTunnelType, "Minecraft Bedrock", PortType.Both, 1, "ServerPortv4") { UdpTransportRef = "UDPTransportPort" }),
            GameProfile.ForApp(["terraria", "tmodloader*"], new GameTunnel("terraria", "Terraria", PortType.Tcp, 1, "ApplicationPort1")),
            /* two-port types cover the query port AMP places right after the game port */
            GameProfile.ForApp(["valheim"], new GameTunnel("valheim", "Valheim", PortType.Udp, 2, "ApplicationPort1")),
            GameProfile.ForApp(["palworld*"], new GameTunnel("palworld", "Palworld", PortType.Udp, 1, "GamePort")),
            GameProfile.ForApp(["factorio"], new GameTunnel("factorio", "Factorio", PortType.Udp, 1, "ServerPort")),
            GameProfile.ForApp(["hytale"], new GameTunnel("hytale", "Hytale", PortType.Udp, 1, "ServerPort")),
            GameProfile.ForApp(["necesse"], new GameTunnel("necesse", "Necesse", PortType.Udp, 1, "GamePort")),
            GameProfile.ForApp(["garrysmod*"], new GameTunnel("garrys-mod", "Garry's Mod", PortType.Udp, 1, "ServerPort")),
            GameProfile.ForApp(["left4dead2"], new GameTunnel("left-4-dead-2", "Left 4 Dead 2", PortType.Udp, 1, "ServerPort")),
            GameProfile.ForApp(["killingfloor"], new GameTunnel("killing-floor", "Killing Floor", PortType.Udp, 2, "GamePort")),
            GameProfile.ForApp(["projectzomboid"], new GameTunnel("project-zomboid", "Project Zomboid", PortType.Udp, 2, "ApplicationPort1")),
            GameProfile.ForApp(["sevendaystodie"], new GameTunnel("7days", "7 Days to Die", PortType.Udp, 3, "ServerPort")),
            GameProfile.ForApp(["unturned"], new GameTunnel("unturned", "Unturned", PortType.Both, 2, "ApplicationPort1")),
            GameProfile.ForApp(["scpsecretlaboratory"], new GameTunnel("scp-secret-laboratory", "SCP: Secret Laboratory", PortType.Both, 1, "GamePort")),
            GameProfile.ForApp(["starbound", "openstarbound"], new GameTunnel("starbound", "Starbound", PortType.Tcp, 1, "gameServerPort", "ServerPort")),
            GameProfile.ForApp(["beammp"], new GameTunnel("beam-mp", "BeamMP", PortType.Both, 1, "MainGamePort")),
            GameProfile.ForApp(["veloren"], new GameTunnel("veloren", "Veloren", PortType.Tcp, 1, "ServerPort")),
            GameProfile.ForApp(["vintagestory*"], new GameTunnel("vintage-story", "Vintage Story", PortType.Both, 1, "ServerPort")),
        ];

        public static IReadOnlyList<TunnelPlan> Plan(IEnumerable<GamePort> ports)
        {
            var plans = new List<TunnelPlan>();
            foreach (var instance in ports.GroupBy(p => p.InstanceId))
            {
                var geysers = instance.Where(p => p.Geyser != null && p.Protocol.Overlaps(PortType.Udp)).ToList();
                plans.AddRange(geysers.Select(GeyserPlan));

                /* a port the user added in AMP for the Geyser plugin is the Geyser row already */
                var instancePorts = instance
                    .Where(p => p.Geyser == null && !geysers.Any(g => g.Port >= p.Port && g.Port <= p.LastPort && p.Protocol.Overlaps(PortType.Udp)))
                    .ToList();
                if (instancePorts.Count == 0)
                {
                    continue;
                }

                var profile = Profiles.FirstOrDefault(p => p.Matches(instancePorts[0]));
                var gamePlans = profile?.Plan(instancePorts);
                if (gamePlans == null)
                {
                    plans.AddRange(PlanEachPort(instancePorts.Where(p => !IsAdminPort(p)).ToList()));
                    continue;
                }

                plans.AddRange(gamePlans);

                /* ports the user added to the instance in AMP are kept, since AMP's template doesn't know them */
                plans.AddRange(PlanEachPort(instancePorts.Where(p => p.IsUserDefined && !IsAdminPort(p)).ToList(), alwaysNamePort: true));
            }

            return plans;
        }

        /// <summary>
        /// Bedrock players reach Geyser over NetherNet. playit's nethernet type forwards its UDP, and Geyser does
        /// the signaling through playit's NXS service instead of a local TCP port.
        /// </summary>
        private static TunnelPlan GeyserPlan(GamePort port)
        {
            return new TunnelPlan
            {
                Key = port.Key,
                InstanceId = port.InstanceId,
                ServerName = port.FriendlyName,
                AppName = port.AppName,
                Label = "Minecraft Bedrock (Geyser)",
                Name = TunnelName(port, port.Geyser!.IsStandalone ? null : "Bedrock"),
                TunnelType = "nethernet",
                PortType = PortType.Udp,
                PortCount = 1,
                SoftwareDescription = "Geyser",
                LocalIp = port.LocalIp,
                LocalPort = port.Port,
                Geyser = port.Geyser,
            };
        }

        private static IEnumerable<TunnelPlan> PlanEachPort(IReadOnlyList<GamePort> ports, bool alwaysNamePort = false)
        {
            foreach (var port in ports)
            {
                yield return new TunnelPlan
                {
                    Key = port.Key,
                    InstanceId = port.InstanceId,
                    ServerName = port.FriendlyName,
                    AppName = port.AppName,
                    Label = port.Name,
                    Name = TunnelName(port, alwaysNamePort || ports.Count > 1 ? port.Name : null),
                    TunnelType = null,
                    PortType = port.Protocol,
                    PortCount = port.Count,
                    SoftwareDescription = FirstUsable(port.AppName, port.Module) ?? "AMP game server",
                    LocalIp = port.LocalIp,
                    LocalPort = port.Port,
                };
            }
        }

        /// <summary>
        /// Remote administration ports give control of the server to whoever reaches them, so they are never
        /// offered for a public tunnel. Users who need one can create it on playit.gg.
        /// </summary>
        private static bool IsAdminPort(GamePort port)
        {
            return AdminWords().IsMatch(port.Name) || port.Ref.Contains("rcon", StringComparison.OrdinalIgnoreCase);
        }

        private static string TunnelName(GamePort port, string? suffix)
        {
            var server = FirstUsable(port.FriendlyName, port.InstanceName) ?? "AMP server";
            return AsciiText.Clean(suffix == null ? server : $"{server} {suffix}", MaxNameLength);
        }

        private static string? FirstUsable(params string?[] candidates)
        {
            foreach (var candidate in candidates)
            {
                var clean = AsciiText.Clean(candidate, MaxNameLength);
                if (clean.Length >= MinPlayitTextLength)
                {
                    return clean;
                }
            }

            return null;
        }

        [GeneratedRegex(@"\b(rcon|admin|telnet|s?ftp|debug(ger)?|api|management|console|web|dashboard)\b", RegexOptions.IgnoreCase)]
        private static partial Regex AdminWords();

        /// <summary>One playit tunnel a game needs. Refs lists the template port names it may be on.</summary>
        private sealed record GameTunnel(string TunnelType, string DisplayName, PortType PortType, int PortCount, params string[] Refs)
        {
            /// <summary>The template port name of Bedrock Dedicated Server's NetherNet UDP Transport Ports.</summary>
            public string? UdpTransportRef { get; init; }
        }

        private sealed class GameProfile
        {
            private readonly Func<GamePort, bool> _matches;
            private readonly GameTunnel[] _tunnels;

            private GameProfile(Func<GamePort, bool> matches, GameTunnel[] tunnels)
            {
                _matches = matches;
                _tunnels = tunnels;
            }

            public static GameProfile ForModule(string module, params GameTunnel[] tunnels)
            {
                return new GameProfile(p => string.Equals(p.Module, module, StringComparison.OrdinalIgnoreCase), tunnels);
            }

            public static GameProfile ForApp(string[] apps, params GameTunnel[] tunnels)
            {
                return new GameProfile(p => apps.Any(app => AppMatches(Normalize(p.AppName), app)), tunnels);
            }

            public bool Matches(GamePort port)
            {
                return _matches(port);
            }

            /// <summary>
            /// Null when a tunnel's port is missing or isn't laid out the way its playit type forwards, such as a
            /// Project Zomboid direct port moved away from the Steam port. The instance then gets raw tunnels.
            /// </summary>
            public IReadOnlyList<TunnelPlan>? Plan(IReadOnlyList<GamePort> ports)
            {
                var plans = new List<TunnelPlan>();
                foreach (var tunnel in _tunnels)
                {
                    var port = ports.FirstOrDefault(p => tunnel.Refs.Contains(p.Ref, StringComparer.OrdinalIgnoreCase));
                    if (port == null || !Fits(tunnel, port, ports))
                    {
                        return null;
                    }

                    plans.Add(new TunnelPlan
                    {
                        Key = port.Key,
                        InstanceId = port.InstanceId,
                        ServerName = port.FriendlyName,
                        AppName = port.AppName,
                        Label = tunnel.DisplayName,
                        UdpTransportPorts = tunnel.UdpTransportRef == null ? null : ports.FirstOrDefault(p => string.Equals(p.Ref, tunnel.UdpTransportRef, StringComparison.OrdinalIgnoreCase)),
                        Name = TunnelName(port, _tunnels.Length > 1 ? tunnel.DisplayName : null),
                        TunnelType = tunnel.TunnelType,
                        PortType = tunnel.PortType,
                        PortCount = tunnel.PortCount,
                        SoftwareDescription = tunnel.DisplayName,
                        LocalIp = port.LocalIp,
                        LocalPort = port.Port,
                        ProxyProtocol = port.ProxyProtocol,
                    });
                }

                return plans;
            }

            /// <summary>A multi-port type forwards consecutive ports, so AMP must have a port on each of them.</summary>
            private static bool Fits(GameTunnel tunnel, GamePort port, IReadOnlyList<GamePort> ports)
            {
                if (!port.Protocol.Overlaps(tunnel.PortType) || port.Count > tunnel.PortCount || !GamePort.IsValidRange(port.Port, tunnel.PortCount))
                {
                    return false;
                }

                for (var offset = 1; offset < tunnel.PortCount; offset++)
                {
                    var number = port.Port + offset;
                    if (!ports.Any(p => p.Port <= number && number <= p.LastPort))
                    {
                        return false;
                    }
                }

                return true;
            }

            private static bool AppMatches(string app, string pattern)
            {
                return pattern.EndsWith('*') ? app.StartsWith(pattern[..^1], StringComparison.Ordinal) : app == pattern;
            }

            private static string Normalize(string name)
            {
                var builder = new StringBuilder(name.Length);
                foreach (var c in name)
                {
                    if (char.IsAsciiLetterOrDigit(c))
                    {
                        builder.Append(char.ToLowerInvariant(c));
                    }
                }

                return builder.ToString();
            }
        }
    }
}
