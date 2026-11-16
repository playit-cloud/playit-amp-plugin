using System.Text.Json.Serialization;

namespace PlayitPlugin.Core
{
    [JsonConverter(typeof(JsonStringEnumConverter<PortType>))]
    public enum PortType
    {
        [JsonStringEnumMemberName("tcp")]
        Tcp,

        [JsonStringEnumMemberName("udp")]
        Udp,

        [JsonStringEnumMemberName("both")]
        Both,
    }

    public static class PortTypeExtensions
    {
        public static string Label(this PortType type)
        {
            return type switch
            {
                PortType.Tcp => "TCP",
                PortType.Udp => "UDP",
                _ => "TCP+UDP",
            };
        }

        public static bool Overlaps(this PortType type, PortType other)
        {
            return type == PortType.Both || other == PortType.Both || type == other;
        }
    }
}
