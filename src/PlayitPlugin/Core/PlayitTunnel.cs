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
        /// True when playit gives the tunnel a public address only after the account owner approves it on
        /// playit.gg. playit does this for tunnels of an agent linked with a code.
        /// </summary>
        public bool WaitsForApproval { get; init; }

        /// <summary>True when the account is free and Premium fixes <see cref="Problem"/>.</summary>
        public bool PremiumFixesProblem { get; init; }

        /// <summary>
        /// For nethernet tunnels, the token Geyser signs in to playit's signaling server with. It identifies the
        /// tunnel, so it is written to Geyser's config and never sent to the panel.
        /// </summary>
        public string? NetherNetToken { get; init; }

        /// <summary>
        /// The <see cref="TunnelPlan.Key"/> of the AMP port the plugin created the tunnel for, from its amp_id
        /// config field. Rows find their tunnel by it, so a tunnel stays with its row when AMP moves the port.
        /// </summary>
        public string? AmpId { get; init; }

        /// <summary>The tunnel's agent config. Moving the tunnel to another port sends it back with only local_port changed.</summary>
        internal AgentConfig Config { get; init; } = new([]);
    }
}
