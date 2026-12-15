using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PlayitPlugin.Core
{
    /// <summary>
    /// Reads api2 responses into the records below. A field api2 always sends throws when missing or null, so an
    /// API change fails the read instead of silently dropping tunnels, which would offer to create them again.
    /// Fields api2 doesn't know yet are ignored.
    /// </summary>
    internal static class PlayitJson
    {
        private static readonly JsonSerializerOptions Options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
        };

        public static string Write(object request)
        {
            return JsonSerializer.Serialize(request, request.GetType(), Options);
        }

        /// <summary>Throws JsonException, for callers that tell a malformed response apart themselves.</summary>
        public static T Deserialize<T>(string json)
        {
            return JsonSerializer.Deserialize<T>(json, Options) ?? throw new JsonException($"{typeof(T).Name} is null");
        }

        public static T Read<T>(JsonElement data)
        {
            try
            {
                return data.Deserialize<T>(Options) ?? throw new JsonException($"{typeof(T).Name} is null");
            }
            catch (JsonException error)
            {
                throw new PlayitApiException(PlayitApiErrorKind.UnexpectedResponse, error.Message, inner: error);
            }
        }
    }

    /* requests */

    internal sealed record NoParameters;

    /// <summary>api2's ReqAgentsLinkSubmitV1. Platform is one of api2's Platform names, such as linux.</summary>
    internal sealed record LinkSubmitRequest(string Code, AgentVariantDetails AgentDetails, string Platform);

    /// <summary>api2 registers the pending agent at this variant version, so it must be a published one.</summary>
    internal sealed record AgentVariantDetails(Guid VariantId, int VersionMajor, int VersionMinor, int VersionPatch);

    internal sealed record LinkStatusRequest(string AgentSecretKey);

    /// <summary>api2's ReqTunnelsCreateV1.</summary>
    internal sealed record CreateTunnelRequest(string Name, Tagged Protocol, TunnelOriginRequest Origin, Tagged Endpoint, bool Enabled);

    /// <summary>api2's enums tagged as {"type", "details"}, such as the tunnel protocol and endpoint.</summary>
    internal sealed record Tagged(string Type, object Details);

    internal sealed record RawPorts(PortType PortType, int PortCount, string SoftwareDescription);

    internal sealed record RegionEndpoint(string Region, int? Port);

    /// <summary>api2 tags the origin as {"type", "data"}. A null agent id means the agent making the request.</summary>
    internal sealed record TunnelOriginRequest(string Type, AgentOriginRequest Data);

    internal sealed record AgentOriginRequest(Guid? AgentId, AgentConfig Config);

    /// <summary>api2's ReqTunnelsConfigV1. The new config replaces every field of the old one.</summary>
    internal sealed record TunnelConfigRequest(Guid TunnelId, Guid? NewAgentId, AgentConfig NewConfig);

    /* /v1/agents/rundata: api2's AgentRunDataV1 */

    internal sealed record RunData(Guid AgentId, IReadOnlyList<RunTunnel> Tunnels, IReadOnlyList<PendingTunnel> Pending, IReadOnlyList<RunNotice> Notices, AgentPermissions Permissions);

    internal sealed record RunTunnel(Guid Id, string Name, string DisplayAddress, PortType PortType, int PortCount, string? TunnelType, AgentConfig AgentConfig, string? DisabledReason);

    internal sealed record PendingTunnel(Guid Id, string StatusMsg);

    internal sealed record RunNotice(string Priority, string Message, string? ResolveLink);

    internal sealed record AgentPermissions(bool IsSelfManaged, bool HasPremium, string AccountStatus);

    /* /v1/tunnels/list: api2's AccountTunnelsV1 */

    internal sealed record TunnelList(IReadOnlyList<ListedTunnel> Tunnels);

    /// <param name="NethernetToken">Absent from api2 builds that predate NetherNet tunnels.</param>
    internal sealed record ListedTunnel(
        Guid Id,
        string? Name,
        string? TunnelType,
        PortType PortType,
        int PortCount,
        bool UserEnabled,
        IReadOnlyList<string>? OfflineReasons,
        TunnelOrigin Origin,
        IReadOnlyList<PublicAllocation> PublicAllocations,
        string? NethernetToken = null);

    /// <summary>api2 tags allocations as {"type", "details"}. Only PortAllocation has a port.</summary>
    internal sealed record PublicAllocation(string Type, PublicAllocationDetails Details);

    internal sealed record PublicAllocationDetails(int? Port = null);

    /// <summary>api2 tags the origin as {"type", "details"}. Only the agent variant has config_data.</summary>
    internal sealed record TunnelOrigin(string Type, OriginDetails Details);

    internal sealed record OriginDetails(AgentConfig? ConfigData = null);

    internal sealed record AgentConfig(IReadOnlyList<AgentConfigField> Fields)
    {
        /// <summary>
        /// The value is the user's tunnel setting rather than API structure, so one that isn't a port reads as
        /// null instead of failing the whole read.
        /// </summary>
        [JsonIgnore]
        public int? LocalPort
        {
            get
            {
                foreach (var setting in Fields)
                {
                    if (setting.Name == "local_port" && int.TryParse(setting.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= GamePort.MaxPort)
                    {
                        return port;
                    }
                }

                return null;
            }
        }

        /// <summary>The <see cref="TunnelPlan.Key"/> of the AMP port the plugin created the tunnel for.</summary>
        [JsonIgnore]
        public string? AmpId => Fields.FirstOrDefault(setting => setting.Name == TunnelPlan.AmpIdField)?.Value;

        /// <summary>Whether the agent sends a PROXY protocol header, of any version.</summary>
        [JsonIgnore]
        public bool SendsProxyProtocol => Fields.Any(setting => setting.Name == ProxyProtocolField);

        /// <summary>This config, sending a PROXY protocol header or not. Its other fields stay.</summary>
        public AgentConfig WithProxyProtocol(bool send)
        {
            var others = Fields.Where(setting => setting.Name != ProxyProtocolField);
            return new AgentConfig(send ? [.. others, new AgentConfigField(ProxyProtocolField, MinecraftProxyProtocol.TunnelValue)] : [.. others]);
        }

        private const string ProxyProtocolField = "proxy_protocol";

        /// <summary>This config, forwarding to <paramref name="port"/>. Its other fields stay.</summary>
        public AgentConfig WithLocalPort(int port)
        {
            var value = port.ToString(CultureInfo.InvariantCulture);
            return new AgentConfig([.. Fields.Where(setting => setting.Name != "local_port"), new AgentConfigField("local_port", value)]);
        }
    }

    internal sealed record AgentConfigField(string Name, string Value);

    /* /v1/agents/link/submit, /v1/agents/link/status and /v1/tunnels/create */

    /// <summary>api2's AgentLinkSubmitted.</summary>
    public sealed record LinkedAgent(Guid AgentId, string AgentSecretKey, string ApprovalUrl);

    internal sealed record LinkStatusResponse(LinkStatus Status);

    internal sealed record CreatedTunnel(Guid Id);
}
