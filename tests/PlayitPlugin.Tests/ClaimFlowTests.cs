using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using PlayitPlugin.Core;
using Xunit;

namespace PlayitPlugin.Tests
{
    public class ClaimFlowTests
    {
        private const string Secret = "0f0e0d0c0b0a09080706050403020100ffeeddccbbaa99887766554433221100";

        [Fact]
        public async Task WaitsForApprovalThenExchangesTheCode()
        {
            var playit = new FakePlayit()
                .Respond("/claim/setup", Setup("WaitingForUserVisit"), Setup("WaitingForUser"), Setup("UserAccepted"))
                .RespondWithStatus("/claim/exchange", HttpStatusCode.BadRequest, FakePlayit.Fail("NotAccepted"))
                .Respond("/claim/exchange", FakePlayit.Success($$"""{"secret_key":"{{Secret}}"}"""));
            var claim = Claim(playit);

            var secret = await claim.RunAsync(CancellationToken.None);

            Assert.Equal(Secret, secret);
            Assert.Equal(ClaimStage.Complete, claim.Stage);
            Assert.Equal(5, playit.Requests.Count);
        }

        [Fact]
        public async Task EndsWithoutSecretWhenNotApproved()
        {
            /* rejected in the browser */
            var rejected = Claim(new FakePlayit().Respond("/claim/setup", Setup("WaitingForUser"), Setup("UserRejected")));
            Assert.Null(await rejected.RunAsync(CancellationToken.None));
            Assert.Equal(ClaimStage.Rejected, rejected.Stage);

            /* playit expired the code */
            var expired = Claim(new FakePlayit().RespondWithStatus("/claim/setup", HttpStatusCode.BadRequest, FakePlayit.Fail("CodeExpired")));
            Assert.Null(await expired.RunAsync(CancellationToken.None));
            Assert.Equal(ClaimStage.Expired, expired.Stage);

            /* playit hands over something that isn't a secret */
            var garbage = Claim(new FakePlayit()
                .Respond("/claim/setup", Setup("UserAccepted"))
                .Respond("/claim/exchange", FakePlayit.Success("""{"secret_key":"not hex"}""")));
            Assert.Null(await garbage.RunAsync(CancellationToken.None));
            Assert.Equal(ClaimStage.Failed, garbage.Stage);
        }

        [Fact]
        public async Task KeepsPollingThroughOutages()
        {
            var playit = new FakePlayit()
                .RespondWithStatus("/claim/setup", HttpStatusCode.BadGateway, "<html>502</html>")
                .Respond("/claim/setup", Setup("UserAccepted"))
                .Respond("/claim/exchange", FakePlayit.Success($$"""{"secret_key":"{{Secret}}"}"""));
            var claim = Claim(playit);

            Assert.Equal(Secret, await claim.RunAsync(CancellationToken.None));
            Assert.Null(claim.Problem);
        }

        private static ClaimFlow Claim(FakePlayit playit)
        {
            var immediate = new ClaimTiming(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
            return new ClaimFlow(playit.Api, ClaimFlow.NewCode(), "playit-amp test", immediate);
        }

        private static string Setup(string state)
        {
            return FakePlayit.Success($"\"{state}\"");
        }
    }
}
