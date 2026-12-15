using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace PlayitPlugin.Core
{
    public sealed record AgentNotice(string Priority, string Message, string? ResolveLink);

    /// <summary>What playit reports about this plugin's agent and its tunnels.</summary>
    public sealed class AgentSnapshot
    {
        public required Guid AgentId { get; init; }

        /// <summary>Only self-managed agents may create tunnels with their own key.</summary>
        public required bool IsSelfManaged { get; init; }

        public required bool HasPremium { get; init; }

        /// <summary>guest, email-not-verified or verified.</summary>
        public required string AccountStatus { get; init; }

        public required IReadOnlyList<PlayitTunnel> Tunnels { get; init; }

        public required IReadOnlyList<AgentNotice> Notices { get; init; }

        /// <summary>
        /// Combines the two agent views of playit's API:
        /// <list type="bullet">
        /// <item>/v1/agents/rundata has addresses, pending status and permissions, but no local port for pending tunnels.</item>
        /// <item>/v1/tunnels/list has every tunnel's local port, including tunnels still waiting for an address.</item>
        /// </list>
        /// </summary>
        public static AgentSnapshot FromApi(JsonElement runDataJson, JsonElement tunnelListJson)
        {
            var runData = PlayitJson.Read<RunData>(runDataJson);
            var tunnelList = PlayitJson.Read<TunnelList>(tunnelListJson);
            var allocated = runData.Tunnels.ToDictionary(t => t.Id);
            var pending = runData.Pending.ToDictionary(t => t.Id, t => t.StatusMsg);

            var tunnels = tunnelList.Tunnels.Select(listed =>
            {
                var run = allocated.GetValueOrDefault(listed.Id);
                var config = listed.Origin.Details.ConfigData ?? new AgentConfig([]);
                var pendingStatus = pending.GetValueOrDefault(listed.Id);
                var problem = DescribeProblem(listed, run, pendingStatus);
                return new PlayitTunnel
                {
                    Id = listed.Id,
                    Name = listed.Name,
                    TunnelType = listed.TunnelType,
                    PortType = listed.PortType,
                    PortCount = listed.PortCount,
                    LocalPort = config.LocalPort,
                    AmpId = config.AmpId,
                    Config = config,
                    Address = run == null ? null : PublicAddress(listed.TunnelType, run.DisplayAddress, listed.PublicAllocations.FirstOrDefault(a => a.Type == "PortAllocation")?.Details.Port),
                    Problem = problem.Text,
                    PremiumFixesProblem = problem.PremiumFixes && !runData.Permissions.HasPremium,
                    WaitsForApproval = run == null && pendingStatus == WaitingForUserStatus,
                    NetherNetToken = listed.NethernetToken,
                };
            }).ToList();

            /* a tunnel created between the two requests shows up in rundata only */
            var listedIds = tunnelList.Tunnels.Select(t => t.Id).ToHashSet();
            tunnels.AddRange(runData.Tunnels.Where(run => !listedIds.Contains(run.Id)).Select(run => new PlayitTunnel
            {
                Id = run.Id,
                Name = run.Name,
                TunnelType = run.TunnelType,
                PortType = run.PortType,
                PortCount = run.PortCount,
                LocalPort = run.AgentConfig.LocalPort,
                AmpId = run.AgentConfig.AmpId,
                Config = run.AgentConfig,
                Address = PublicAddress(run.TunnelType, run.DisplayAddress, null),
                Problem = run.DisabledReason,
            }));

            return new AgentSnapshot
            {
                AgentId = runData.AgentId,
                IsSelfManaged = runData.Permissions.IsSelfManaged,
                HasPremium = runData.Permissions.HasPremium,
                AccountStatus = runData.Permissions.AccountStatus,
                Tunnels = tunnels,
                Notices = runData.Notices.Select(n => new AgentNotice(n.Priority, n.Message, n.ResolveLink)).ToList(),
            };
        }

        /// <summary>
        /// What players type to connect: playit's display address, with the public port unless it is the game's
        /// default port, which the game fills in. playit leaves the port out for Minecraft Java, so it comes from
        /// the tunnel's port allocation.
        /// </summary>
        internal static string PublicAddress(string? tunnelType, string displayAddress, int? allocationPort)
        {
            var (host, port) = SplitPort(displayAddress);

            /* Bedrock players join NetherNet tunnels on 19132, where playit's signaling answers. The tunnel's own port carries the game. */
            if (tunnelType is "nethernet" or TunnelPlanner.BedrockTunnelType)
            {
                return host;
            }

            port ??= allocationPort;
            var defaultPort = tunnelType switch
            {
                "minecraft-java" => 25565,
                "minecraft-bedrock" => 19132,
                _ => (int?)null,
            };
            return port == null || port == defaultPort ? host : $"{host}:{port}";
        }

        /// <summary>Splits "host:port", "1.2.3.4:port" and "[ipv6]:port". The port is null when there isn't one.</summary>
        private static (string Host, int? Port) SplitPort(string address)
        {
            var colon = address.LastIndexOf(':');
            var isBareIpv6 = !address.StartsWith('[') && address.IndexOf(':') != colon;
            if (colon < 0 || isBareIpv6 || (address.StartsWith('[') && address[colon - 1] != ']'))
            {
                return (address, null);
            }

            return int.TryParse(address.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
                ? (address[..colon], port)
                : (address, null);
        }

        /// <summary>
        /// rundata's pending status for a tunnel without a public address until the account owner approves it. The
        /// tunnel list reports such a tunnel as PublicAllocationMissing.
        /// </summary>
        private const string WaitingForUserStatus = "waiting for user";

        /// <summary>
        /// Waiting for playit to allocate an address is the normal state of a new tunnel, so it isn't reported as a
        /// problem. playit's rundata says "pending" for it, and the tunnel list says PublicAllocationPending.
        /// </summary>
        private static (string? Text, bool PremiumFixes) DescribeProblem(ListedTunnel listed, RunTunnel? run, string? pendingStatus)
        {
            if (!listed.UserEnabled)
            {
                return ("Disabled on playit.gg", false);
            }

            if (run?.DisabledReason is string disabled)
            {
                return (disabled, false);
            }

            if (pendingStatus == WaitingForUserStatus)
            {
                return (null, false);
            }

            if (!string.IsNullOrEmpty(pendingStatus) && pendingStatus != "pending")
            {
                /* the allocation job's failed_reason, passed through by rundata */
                return (pendingStatus, pendingStatus == "account over port limit");
            }

            var reason = listed.OfflineReasons?.FirstOrDefault(r => r != "PublicAllocationPending");
            return reason == null ? (null, false) : DescribeOfflineReason(reason);
        }

        private static (string Text, bool PremiumFixes) DescribeOfflineReason(string reason)
        {
            return reason switch
            {
                "OriginNotSet" => ("No agent assigned", false),
                "AgentDisabled" => ("Agent disabled on playit.gg", false),
                "AgentOverLimit" => ("Too many agents assigned to account", true),
                "RequiresTunnelDescription" => ("Needs a description on playit.gg", false),
                "TunnelDisabledByAdmin" => ("Disabled by playit.gg", false),
                "TunnelDisabledByUser" => ("Disabled on playit.gg", false),
                "PublicAllocationMissing" => ("No public address", false),
                "SubscriptionNotStarted" => ("Premium subscription not started", false),
                "SubscriptionEnded" => ("Premium subscription ended", true),
                "FirewallRequiresPremium" => ("Firewall requires Premium", true),
                "FirewallOverLimit" => ("Firewall over the free limit", true),
                _ => (SplitWords(reason), false),
            };
        }

        private static string SplitWords(string pascalCase)
        {
            var builder = new StringBuilder(pascalCase.Length + 8);
            foreach (var c in pascalCase)
            {
                if (char.IsUpper(c) && builder.Length > 0)
                {
                    builder.Append(' ');
                    builder.Append(char.ToLowerInvariant(c));
                }
                else
                {
                    builder.Append(c);
                }
            }

            return builder.ToString();
        }
    }
}
