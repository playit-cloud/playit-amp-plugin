using System;
using System.Globalization;

namespace PlayitPlugin.Core
{
    /// <summary>A tunnel an AMP instance needs, and the /v1/tunnels/create request for it.</summary>
    public sealed class TunnelPlan
    {
        /// <summary>
        /// The tunnel config field holding <see cref="Key"/>. It ties a tunnel to its AMP port after AMP moves the
        /// port. The AMP agent variant's schema in agent-schema-release.json defines it.
        /// </summary>
        public const string AmpIdField = "amp_id";

        /// <summary>
        /// Identifies the plan in CreateTunnel calls, and its tunnel through <see cref="AmpIdField"/>. It is the key
        /// of the AMP port the tunnel forwards to.
        /// </summary>
        public required string Key { get; init; }

        public required Guid InstanceId { get; init; }

        public required string ServerName { get; init; }

        public required string AppName { get; init; }

        /// <summary>What the tunnel is for: the game for typed tunnels, the AMP port name otherwise.</summary>
        public required string Label { get; init; }

        /// <summary>The tunnel's name on playit. Printable ASCII, 3 to 64 characters.</summary>
        public required string Name { get; init; }

        /// <summary>playit tunnel type, or null for a raw port tunnel.</summary>
        public string? TunnelType { get; init; }

        public required PortType PortType { get; init; }

        public required int PortCount { get; init; }

        /// <summary>Raw port tunnels need a description of the software behind them.</summary>
        public required string SoftwareDescription { get; init; }

        public required string LocalIp { get; init; }

        public required int LocalPort { get; init; }

        public int LastLocalPort => LocalPort + PortCount - 1;

        /// <summary>Whether the server expects a PROXY protocol header. Null when unknown, and for other games.</summary>
        public bool? ProxyProtocol { get; init; }

        /// <summary>The Geyser this tunnel serves. Creating the tunnel points it at playit.</summary>
        public GeyserConfig? Geyser { get; init; }

        /// <summary>
        /// Bedrock Dedicated Server's "NetherNet UDP Transport Ports" in AMP. Null for other games, and for AMP
        /// templates without the setting.
        /// </summary>
        public GamePort? UdpTransportPorts { get; init; }

        /// <summary>
        /// Null for other games. The tunnel carries signaling and gameplay on one port, so BDS must take its UDP on
        /// the game port alone.
        /// </summary>
        public BedrockState? BedrockState => TunnelType != TunnelPlanner.BedrockTunnelType
            ? null
            : UdpTransportPorts == null
                ? Core.BedrockState.NoUdpTransportPorts
                : UdpTransportPorts.Port == LocalPort && UdpTransportPorts.Count == 1 ? Core.BedrockState.SetUp : Core.BedrockState.NotSetUp;

        internal CreateTunnelRequest ToRequest()
        {
            var protocol = TunnelType != null
                ? new Tagged("tunnel-type", TunnelType)
                : new Tagged("raw-ports", new RawPorts(PortType, PortCount, SoftwareDescription));

            var config = new AgentConfig(
            [
                new AgentConfigField("local_ip", LocalIp),
                new AgentConfigField("local_port", LocalPort.ToString(CultureInfo.InvariantCulture)),
                new AgentConfigField(AmpIdField, Key),
            ]).WithProxyProtocol(ProxyProtocol == true);

            /* global is the only region every account may use. Users can move the tunnel on playit.gg. */
            var endpoint = new Tagged("region", new RegionEndpoint("global", null));

            return new CreateTunnelRequest(Name, protocol, new TunnelOriginRequest("agent", new AgentOriginRequest(null, config)), endpoint, Enabled: true);
        }
    }
}
