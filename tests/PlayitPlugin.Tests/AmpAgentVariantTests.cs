using System.Text.Json.Nodes;
using PlayitPlugin.Core;
using Xunit;

namespace PlayitPlugin.Tests
{
    public sealed class AmpAgentVariantTests
    {
        [Fact]
        public void PlayitdRegistersAsTheAmpVariantAtThePluginVersion()
        {
            /* api2's AMP_PLUGIN_VARIANT_ID, at the plugin's version */
            var expected = JsonNode.Parse("""{ "variant_id": "d8f40b17-effd-4b24-9074-138666a8cc3d", "major": 0, "minor": 2, "patch": 3 }""");
            var overrides = AmpAgentVariant.Released.ToVersionOverrides("0.2.3");

            Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(overrides)), overrides);
        }
    }
}
