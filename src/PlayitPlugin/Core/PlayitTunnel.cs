using System;

namespace PlayitPlugin.Core
{
    /// <summary>A tunnel on this plugin's playit agent.</summary>
    public sealed record PlayitTunnel
    {
        public required Guid Id { get; init; }

        public string? Name { get; init; }

        /// <summary>playit tunnel type such as minecraft-java. Null for raw port tunnels.</summary>
        public string? TunnelType { get; init; }

        public required PortType PortType { get; init; }

        public required int PortCount { get; init; }

        /// <summary>
        /// First local port the agent forwards to. Null when the tunnel has no local_port, in which case the
        /// agent uses the public port and the tunnel can't be matched to an AMP port before it is allocated.
        /// </summary>
        public int? LocalPort { get; init; }

        /// <summary>The address players connect to. Null until playit allocates one.</summary>
        public string? Address { get; init; }

        /// <summary>Why the tunnel isn't routing traffic, as reported by playit. Null when nothing is reported.</summary>
        public string? Problem { get; init; }

        /// <summary>
        /// For nethernet tunnels, the token Geyser signs in to playit's signaling server with. It identifies the
        /// tunnel, so it is written to Geyser's config and never sent to the panel.
        /// </summary>
        public string? NetherNetToken { get; init; }

        /// <summary>
        /// True when the tunnel forwards to the local port with an overlapping protocol. Multi-port tunnels also
        /// cover the ports after LocalPort, so a Valheim tunnel on 2456 covers the query port on 2457.
        /// </summary>
        public bool Covers(int port, PortType protocol)
        {
            if (LocalPort is not int localPort || !PortType.Overlaps(protocol))
            {
                return false;
            }

            var count = Math.Max(1, PortCount);
            return port >= localPort && port - localPort < count;
        }
    }
}
