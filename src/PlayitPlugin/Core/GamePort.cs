using System;

namespace PlayitPlugin.Core
{
    /// <summary>
    /// A port an AMP instance listens on. Count is the number of consecutive ports starting at Port.
    /// </summary>
    public sealed record GamePort
    {
        public const int MaxPort = 65535;

        public required Guid InstanceId { get; init; }

        /// <summary>AMP's unique instance name, such as Minecraft01.</summary>
        public required string InstanceName { get; init; }

        public required string FriendlyName { get; init; }

        /// <summary>AMP module, such as Minecraft or GenericModule.</summary>
        public required string Module { get; init; }

        /// <summary>The application, such as Palworld. For Generic module instances this is the template's name.</summary>
        public required string AppName { get; init; }

        /// <summary>AMP setting node for the port. Unique within an instance.</summary>
        public required string Node { get; init; }

        public required string Name { get; init; }

        public required PortType Protocol { get; init; }

        public required int Port { get; init; }

        public required int Count { get; init; }

        /// <summary>Address the agent connects to on this machine.</summary>
        public required string LocalIp { get; init; }

        /// <summary>Added to the instance by its user in AMP rather than defined by the application.</summary>
        public bool IsUserDefined { get; init; }

        /// <summary>The Geyser that listens on this port. Its Bedrock players need a nethernet tunnel.</summary>
        public GeyserConfig? Geyser { get; init; }

        /// <summary>For a Minecraft Java server, whether it expects a PROXY protocol header. Null when unknown.</summary>
        public bool? ProxyProtocol { get; init; }

        public string Key => $"{InstanceId:N}/{Node}";

        /// <summary>
        /// The port's name within its template, such as ServerPortv4 from GenericModule.App.Ports.$ServerPortv4, or
        /// PortNumber from MinecraftModule.Minecraft.PortNumber.
        /// </summary>
        public string Ref => Node[(Node.LastIndexOfAny(['$', '.']) + 1)..];

        public int LastPort => Port + Count - 1;

        public static bool IsValidRange(int port, int count)
        {
            return port is >= 1 and <= MaxPort && count >= 1 && count <= MaxPort - port + 1;
        }
    }
}
