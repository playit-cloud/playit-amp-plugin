using System;
using System.Net;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PlayitPlugin.Core;
using Xunit;

namespace PlayitPlugin.Tests
{
    public class PlayitApiTests
    {
        [Fact]
        public void EnvelopeErrorsKeepPlayitsCodes()
        {
            /* endpoint fail code */
            var fail = Assert.Throws<PlayitApiException>(() => PlayitApi.ParseEnvelope(FakePlayit.Fail("RequiresPlayitPremium"), 400));
            Assert.Equal((PlayitApiErrorKind.Fail, "RequiresPlayitPremium"), (fail.Kind, fail.Code));

            /* a deleted agent's key: the plugin stops the agent on this one */
            var removed = Assert.Throws<PlayitApiException>(() => PlayitApi.ParseEnvelope(FakePlayit.Error("auth", "InvalidAgentKey"), 401));
            Assert.True(removed.IsAgentKeyRejected);

            /* other auth errors don't mean the agent is gone */
            var readOnly = Assert.Throws<PlayitApiException>(() => PlayitApi.ParseEnvelope(FakePlayit.Error("auth", "NotAllowedWithReadOnly"), 401));
            Assert.False(readOnly.IsAgentKeyRejected);

            /* a proxy error page is a transport problem, not a playit answer */
            var proxy = Assert.Throws<PlayitApiException>(() => PlayitApi.ParseEnvelope("<html>502 Bad Gateway</html>", 502));
            Assert.Equal(PlayitApiErrorKind.Transport, proxy.Kind);
        }

        [Fact]
        public async Task CreateTunnelSendsAgentKeyAndReturnsId()
        {
            var playit = new FakePlayit().Respond("/v1/tunnels/create", FakePlayit.Success("""{"id":"5e1d7d3c-7cb5-4f0e-9d7f-6b8a1c2d3e4f"}"""));
            var plan = new TunnelPlan
            {
                Key = "k",
                InstanceId = Guid.Empty,
                ServerName = "Survival",
                AppName = "Minecraft",
                Label = "Minecraft Java",
                Name = "Survival",
                TunnelType = "minecraft-java",
                PortType = PortType.Tcp,
                PortCount = 1,
                SoftwareDescription = "Minecraft Java",
                LocalIp = "127.0.0.1",
                LocalPort = 25565,
            };

            var id = await playit.Api.CreateTunnelAsync("abc123", plan, CancellationToken.None);

            Assert.Equal(Guid.Parse("5e1d7d3c-7cb5-4f0e-9d7f-6b8a1c2d3e4f"), id);
            var request = Assert.Single(playit.Requests);
            Assert.Equal("Agent-Key abc123", request.Authorization);
            Assert.Equal("minecraft-java", JsonNode.Parse(request.Body)!["protocol"]!["details"]!.GetValue<string>());
        }

        [Fact]
        public async Task ClaimRequestsNeverCarryAKey()
        {
            var playit = new FakePlayit()
                .Respond("/claim/setup", FakePlayit.Success("\"WaitingForUserVisit\""))
                .RespondWithStatus("/claim/exchange", HttpStatusCode.BadRequest, FakePlayit.Fail("NotAccepted"));

            await playit.Api.ClaimSetupAsync("0123456789abcdef0123", "playit-amp 0.1.0", CancellationToken.None);
            await Assert.ThrowsAsync<PlayitApiException>(() => playit.Api.ClaimExchangeAsync("0123456789abcdef0123", CancellationToken.None));

            Assert.All(playit.Requests, r => Assert.Null(r.Authorization));
            var setup = JsonNode.Parse(playit.Requests[0].Body)!;
            Assert.Equal("self-managed", setup["agent_type"]!.GetValue<string>());
            Assert.Equal("d8f40b17-effd-4b24-9074-138666a8cc3d", setup["variant_id"]!.GetValue<string>());
        }
    }
}
