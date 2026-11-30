using System;
using System.IO;

namespace PlayitPlugin.Core
{
    /// <summary>
    /// The agent variant playitd registers as, at the plugin's version. playit then knows AMP manages the agent's
    /// tunnels, and accepts their amp_id config field. playit only recognises a version published from the
    /// dist/agent-schema-release.json that scripts/build.sh writes.
    /// </summary>
    internal sealed record AmpAgentVariant(Guid AgentVariantId)
    {
        public const string ReleaseFile = "agent-schema-release.json";

        public static AmpAgentVariant Released { get; } = Load();

        /// <summary>The JSON file playitd's --version-overrides reads.</summary>
        public string ToVersionOverrides(string pluginVersion)
        {
            var version = Version.Parse(pluginVersion);
            return PlayitJson.Write(new VersionOverrides(AgentVariantId, version.Major, version.Minor, version.Build));
        }

        private static AmpAgentVariant Load()
        {
            using var stream = typeof(AmpAgentVariant).Assembly.GetManifestResourceStream(ReleaseFile)
                ?? throw new InvalidOperationException($"{ReleaseFile} is not embedded in the plugin.");
            using var reader = new StreamReader(stream);
            return PlayitJson.Deserialize<AmpAgentVariant>(reader.ReadToEnd());
        }

        private sealed record VersionOverrides(Guid VariantId, int Major, int Minor, int Patch);
    }
}
