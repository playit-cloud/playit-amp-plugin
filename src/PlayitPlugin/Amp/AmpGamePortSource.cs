using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using InstanceManagerPlugin;
using ModuleShared;
using PlayitPlugin.Core;

namespace PlayitPlugin.Amp
{
    /// <summary>Reads game ports from ADS's instance manager, which only exists on the ADS instance.</summary>
    internal sealed class AmpGamePortSource : IGamePortSource
    {
        private readonly IFeatureManager _features;
        private readonly IPluginLog _log;
        private LocalInstanceManager? _instances;

        public AmpGamePortSource(IFeatureManager features, IPluginLog log)
        {
            _features = features;
            _log = log;
        }

        public bool IsAvailable => Instances != null;

        private LocalInstanceManager? Instances => _instances ??= _features.RequestFeature<LocalInstanceManager>();

        public IReadOnlyList<GamePort> GetGamePorts()
        {
            var instances = Instances;
            if (instances == null)
            {
                return [];
            }

            var ports = new List<GamePort>();
            foreach (var instance in instances.Instances.ToList())
            {
                if (string.Equals(instance.Module, "ADS", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    var instancePorts = instance.GetPortUsage().Select(u => ToGamePort(instance, u)).OfType<GamePort>().ToList();
                    ports.AddRange(WithGeyser(instance, WithProxyProtocol(instance, instancePorts)));
                }
                catch (Exception error)
                {
                    _log.Warning($"Skipping {instance.InstanceName}: AMP could not list its ports ({error.Message}).");
                }
            }

            return ports;
        }

        /// <summary>
        /// Edits the port list ADS keeps for the instance, then has ADS push it to the instance. AMP's own port
        /// editor can't do this. It changes port numbers only, and refuses ports that overlap within an instance.
        /// </summary>
        public async Task<string?> SetPortAsync(GamePort port, int number, int count)
        {
            var instances = Instances;
            var instance = instances?.Instances.FirstOrDefault(i => i.InstanceID == port.InstanceId);
            var separator = port.Node.LastIndexOf(".$", StringComparison.Ordinal);
            if (instances == null || instance == null || separator < 0)
            {
                return "AMP no longer lists the port.";
            }

            var listNode = port.Node[..separator];
            if (!instance.DeploymentArgs.TryGetValue(listNode, out var json))
            {
                return $"AMP has no {listNode} for the instance.";
            }

            var list = JsonNode.Parse(json)?.AsArray() ?? throw new JsonException($"{listNode} is null");
            var entry = list.FirstOrDefault(p => string.Equals((string?)p?["Ref"], port.Ref, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                return $"{listNode} has no {port.Ref}.";
            }

            entry["Port"] = number;
            entry["Range"] = count;
            instance.DeploymentArgs[listNode] = list.ToJsonString();
            var result = await instances.ReconfigureInstance(instance).ConfigureAwait(false);
            return result.Status ? null : result.Reason ?? "AMP refused the change.";
        }

        /// <summary>AMP's Minecraft module runs Java servers, whose config says whether they expect PROXY protocol.</summary>
        private List<GamePort> WithProxyProtocol(AMPInstanceBase instance, List<GamePort> ports)
        {
            if (!string.Equals(instance.Module, "Minecraft", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(instance.Path))
            {
                return ports;
            }

            try
            {
                var expected = MinecraftProxyProtocol.ExpectedIn(instance.Path);
                return ports.Select(p => p with { ProxyProtocol = expected }).ToList();
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
            {
                _log.Warning($"Could not read the Minecraft config in {instance.InstanceName}: {error.Message}");
                return ports;
            }
        }

        /// <summary>
        /// Marks the port Geyser listens on. AMP's Geyser template passes AMP's port to Geyser. A Geyser plugin
        /// on a Java server listens on a port AMP doesn't know, read from Geyser's config.yml.
        /// </summary>
        private IEnumerable<GamePort> WithGeyser(AMPInstanceBase instance, List<GamePort> ports)
        {
            GeyserConfig? geyser = null;
            int pluginPort = 0;
            try
            {
                var isGeyserTemplate = string.Equals(instance.ModuleDisplayName, "Geyser", StringComparison.OrdinalIgnoreCase);
                geyser = string.IsNullOrEmpty(instance.Path) ? null : GeyserConfig.FindIn(instance.Path, isGeyserTemplate);
                pluginPort = geyser is { IsStandalone: false } ? geyser.BedrockPort() : 0;
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException)
            {
                _log.Warning($"Could not read Geyser's config in {instance.InstanceName}: {error.Message}");
            }

            if (geyser == null)
            {
                return ports;
            }

            if (geyser.IsStandalone)
            {
                var server = ports.FirstOrDefault(p => p.Ref == "ServerPort") ?? (ports.Count == 1 ? ports[0] : null);
                return ports.Select(p => ReferenceEquals(p, server) ? p with { Geyser = geyser } : p);
            }

            var first = ports.FirstOrDefault();
            return ports.Append(new GamePort
            {
                InstanceId = instance.InstanceID,
                InstanceName = first?.InstanceName ?? instance.InstanceName ?? "",
                FriendlyName = first?.FriendlyName ?? instance.InstanceName ?? "",
                Module = instance.Module ?? "",
                AppName = first?.AppName ?? instance.Module ?? "",
                Node = "Geyser.bedrock.port",
                Name = "Geyser",
                Protocol = PortType.Udp,
                Port = pluginPort,
                Count = 1,
                LocalIp = "127.0.0.1",
                Geyser = geyser,
            });
        }

        private static GamePort? ToGamePort(AMPInstanceBase instance, PortUsage usage)
        {
            var name = usage.Description ?? "";
            var node = usage.ProvisionNodeName ?? "";
            var count = Math.Max(1, usage.Range);
            if (!GamePort.IsValidRange(usage.PortNumber, count))
            {
                return null;
            }

            return new GamePort
            {
                InstanceId = instance.InstanceID,
                InstanceName = instance.InstanceName ?? "",
                FriendlyName = string.IsNullOrWhiteSpace(instance.FriendlyName) ? instance.InstanceName ?? "" : instance.FriendlyName,
                Module = instance.Module ?? "",
                AppName = string.IsNullOrWhiteSpace(instance.ModuleDisplayName) ? instance.Module ?? "" : instance.ModuleDisplayName,
                Node = node.Length > 0 ? node : $"port-{usage.PortNumber}",
                Name = name.Length > 0 ? name : "Port",
                Protocol = usage.Protocol switch
                {
                    PortProtocol.TCP => PortType.Tcp,
                    PortProtocol.UDP => PortType.Udp,
                    _ => PortType.Both,
                },
                Port = usage.PortNumber,
                Count = count,
                LocalIp = LocalIpFor(usage.AssociatedAddress),
                IsUserDefined = usage.IsUserDefined,
            };
        }

        /// <summary>An instance bound to every address is reached on loopback. One bound to a single address is reached there.</summary>
        private static string LocalIpFor(IPAddress? address)
        {
            if (address == null || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            {
                return "127.0.0.1";
            }

            return address.ToString();
        }
    }
}
