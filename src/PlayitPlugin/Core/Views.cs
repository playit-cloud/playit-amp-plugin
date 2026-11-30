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

        public string? ClaimUrl { get; init; }

        public bool HasPremium { get; init; }

        public string? AccountStatus { get; init; }

        /// <summary>An <see cref="AgentProcessState"/> name.</summary>
        public required string AgentState { get; init; }

        /// <summary>True while the user has stopped the agent. The panel then offers to start it.</summary>
        public required bool AgentStoppedByUser { get; init; }

        /// <summary>True unless the user turned off moving tunnels to the ports AMP gives their games.</summary>
        public required bool RemapPorts { get; init; }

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
        /// <summary>Identifies the row in <c>CreateTunnel</c> calls.</summary>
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

        /// <summary>False for rows that offer help instead of a tunnel.</summary>
        public required bool CanCreate { get; init; }

        /// <summary>A <see cref="HelpTopic"/> name for rows that offer help, otherwise null.</summary>
        public string? Help { get; init; }

        /// <summary>
        /// For the Bedrock help row, a <see cref="BedrockGeyserStatus"/> name. Null on other rows, and while the
        /// tunnels needed to tell haven't loaded.
        /// </summary>
        public string? BedrockGeyser { get; init; }

        /// <summary>A <see cref="Core.GeyserState"/> name for Geyser rows with a tunnel, otherwise null.</summary>
        public string? GeyserState { get; init; }

        public Guid? TunnelId { get; init; }

        public string? TunnelName { get; init; }

        public string? Address { get; init; }

        public string? TunnelProblem { get; init; }

        /// <summary>The tunnel's page on playit.gg.</summary>
        public string? ConfigureUrl { get; init; }

        /// <summary>True when the tunnel forwards to another local port than the one AMP gives the game.</summary>
        public bool PortMismatch { get; init; }

        /// <summary>Set while the tunnel is moved to the game's port, and after that failed.</summary>
        public PortUpdateView? PortUpdate { get; init; }
    }

    public sealed record PortUpdateView(bool Failed, string Message);

    /// <summary>The Bedrock help: each Geyser in this AMP install and what setting it up for playit changes.</summary>
    public sealed class BedrockHelpView
    {
        public required IReadOnlyList<GeyserHelpView> Geysers { get; init; }
    }

    public sealed class GeyserHelpView
    {
        /// <summary>The Geyser row's key, for <c>ConfigureGeyser</c>.</summary>
        public required string Key { get; init; }

        public required string ServerName { get; init; }

        public required bool HasTunnel { get; init; }

        /// <summary>Each setting playit needs, and whether config.yml has it already.</summary>
        public required IReadOnlyList<GeyserSettingState> Settings { get; init; }

        public bool IsSetUp => Problem == null && Settings.All(s => s.IsCorrect);

        /// <summary>Set when config.yml couldn't be read.</summary>
        public string? Problem { get; init; }
    }

    /// <summary>Whether Bedrock players can reach this AMP install through playit, which takes a Geyser.</summary>
    public enum BedrockGeyserStatus
    {
        /// <summary>No Geyser instance or plugin in the install.</summary>
        Missing,

        /// <summary>Geyser exists, but none has a tunnel and a config pointing at it.</summary>
        NotSetUp,

        /// <summary>At least one Geyser has a tunnel and a config pointing at it, and one of those is running.</summary>
        SetUp,

        /// <summary>A Geyser is set up, but none that is set up is running.</summary>
        NotRunning,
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
