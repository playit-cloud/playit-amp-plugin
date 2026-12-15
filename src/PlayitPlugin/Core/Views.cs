using System;
using System.Collections.Generic;
using System.Linq;

namespace PlayitPlugin.Core
{
    /// <summary>
    /// What the plugin's tab shows. AMP serializes these with their C# property names, and Plugin.js reads them
    /// by those names.
    /// </summary>
    public sealed class PluginStateView
    {
        /// <summary>A <see cref="ConnectionPhase"/> name.</summary>
        public required string Phase { get; init; }

        /// <summary>Why the plugin is in its phase, or what went wrong. Null when there is nothing to explain.</summary>
        public string? Message { get; init; }

        /// <summary>The playit.gg page that gives the user a link code.</summary>
        public required string LinkCodeUrl { get; init; }

        /// <summary>Where the user approves the agent, while <see cref="Phase"/> is WaitingForApproval.</summary>
        public string? ApprovalUrl { get; init; }

        public bool HasPremium { get; init; }

        public string? AccountStatus { get; init; }

        /// <summary>An <see cref="AgentProcessState"/> name.</summary>
        public required string AgentState { get; init; }

        /// <summary>True while the agent is starting and playitd is being downloaded first.</summary>
        public required bool AgentDownloading { get; init; }

        /// <summary>True while the user has stopped the agent. The panel then offers to start it.</summary>
        public required bool AgentStoppedByUser { get; init; }

        public string? AgentLastExit { get; init; }

        public required string PluginVersion { get; init; }

        public required string AgentVersion { get; init; }

        public required IReadOnlyList<AgentNotice> Notices { get; init; }

        /// <summary>False when the agent's tunnels couldn't be read, so a row without a tunnel may have one.</summary>
        public required bool TunnelsLoaded { get; init; }

        /// <summary>One row per tunnel an instance needs, from <see cref="TunnelPlanner"/>.</summary>
        public required IReadOnlyList<TunnelRowView> Rows { get; init; }
    }

    public sealed class TunnelRowView
    {
        /// <summary>Identifies the row in the panel's calls, such as <c>SetUpBedrock</c>.</summary>
        public required string Key { get; init; }

        public required string ServerName { get; init; }

        public required string AppName { get; init; }

        /// <summary>The game for game tunnels, the AMP port name for raw port tunnels.</summary>
        public required string Label { get; init; }

        /// <summary>
        /// True when Label and the local port tell rows apart: the server has several rows, or this one is a raw
        /// port tunnel. Otherwise they repeat the server column.
        /// </summary>
        public required bool ShowsDetail { get; init; }

        /// <summary>True when the row uses a playit tunnel type for the game.</summary>
        public required bool IsGameTunnel { get; init; }

        /// <summary>TCP, UDP or TCP+UDP.</summary>
        public required string Protocol { get; init; }

        /// <summary>The local port, or a range such as 2456-2457.</summary>
        public required string PortRange { get; init; }

        /// <summary>A <see cref="Core.BedrockState"/> name for Bedrock Dedicated Server rows, otherwise null.</summary>
        public string? BedrockState { get; init; }

        public required bool IsGeyser { get; init; }

        /// <summary>A <see cref="Core.GeyserState"/> name for Geyser rows with a tunnel, otherwise null.</summary>
        public string? GeyserState { get; init; }

        public Guid? TunnelId { get; init; }

        public string? TunnelName { get; init; }

        public string? Address { get; init; }

        /// <summary>playit's problem with the tunnel, or why creating it failed.</summary>
        public string? TunnelProblem { get; init; }

        /// <summary>playit.gg's upgrade page, set when Premium fixes <see cref="TunnelProblem"/>.</summary>
        public string? UpgradeUrl { get; init; }

        /// <summary>The tunnel's page on playit.gg.</summary>
        public string? ConfigureUrl { get; init; }

        /// <summary>Where the account owner gives the tunnel its public address. Set while the tunnel waits for that.</summary>
        public string? ApproveUrl { get; init; }

        /// <summary>True when the tunnel forwards to another local port than the one AMP gives the game.</summary>
        public bool PortMismatch { get; init; }

        /// <summary>Set while the tunnel is moved to the game's port, and after that failed.</summary>
        public PortUpdateView? PortUpdate { get; init; }

        /// <summary>A <see cref="Core.ProxyProtocolMismatch"/> name when the tunnel and the server disagree, otherwise null.</summary>
        public string? ProxyProtocolMismatch { get; init; }
    }

    public sealed record PortUpdateView(bool Failed, string Message);

    /// <summary>The Set up Geyser dialog: what pointing a Geyser at playit changes in its config.yml.</summary>
    public sealed class GeyserSetupView
    {
        /// <summary>The Geyser row's key.</summary>
        public required string Key { get; init; }

        public required string InstanceName { get; init; }

        /// <summary>
        /// The Minecraft Java instances a standalone Geyser can forward to. Null for a Geyser plugin, which
        /// forwards to the instance it runs in.
        /// </summary>
        public IReadOnlyList<JavaInstanceView>? JavaInstances { get; init; }

        /// <summary>The Java instance <see cref="Settings"/> are for. Null until one is picked.</summary>
        public string? JavaKey { get; init; }

        public required IReadOnlyList<GeyserSettingState> Settings { get; init; }

        /// <summary>Set when config.yml couldn't be read.</summary>
        public string? Problem { get; init; }
    }

    /// <param name="Key">The Java row's key.</param>
    public sealed record JavaInstanceView(string Key, string Name);

    /// <summary>Either way, the server refuses the tunnel's connections, so players can't join.</summary>
    public enum ProxyProtocolMismatch
    {
        /// <summary>The server expects a PROXY protocol header, and the tunnel doesn't send one.</summary>
        ServerExpectsHeader,

        /// <summary>The tunnel sends a PROXY protocol header, and the server doesn't expect one.</summary>
        TunnelSendsHeader,
    }

    public enum BedrockState
    {
        /// <summary>NetherNet UDP Transport Ports is the game port alone.</summary>
        SetUp,

        /// <summary>NetherNet UDP Transport Ports is another port or range. The panel offers to set it up.</summary>
        NotSetUp,

        /// <summary>The instance's AMP template has no NetherNet UDP Transport Ports.</summary>
        NoUdpTransportPorts,
    }

    public enum GeyserState
    {
        /// <summary>Geyser's config.yml points at the row's tunnel.</summary>
        SetUp,

        /// <summary>Geyser's config.yml points elsewhere. The panel offers to set it up.</summary>
        NotSetUp,

        /// <summary>Geyser hasn't started yet, so it hasn't written config.yml.</summary>
        NotStarted,

        /// <summary>config.yml couldn't be read, or playit didn't return the tunnel's NetherNet token.</summary>
        Unknown,
    }

    /// <summary>A server whose Geyser config just changed. Geyser reads the config only when it starts.</summary>
    public sealed record RestartView(string Key, string ServerName, bool IsRunning);

    public sealed class ActionView
    {
        public required bool Ok { get; init; }

        public string? Message { get; init; }

        /// <summary>Set when the action changed Geyser's config, so the panel can offer a restart.</summary>
        public RestartView? Restart { get; init; }

        public static ActionView Success(string? message = null)
        {
            return new ActionView { Ok = true, Message = message };
        }

        public static ActionView Failure(string message)
        {
            return new ActionView { Ok = false, Message = message };
        }
    }
}
