using System;
using PlayitPlugin.Core;
using Xunit;

namespace PlayitPlugin.Tests
{
    public sealed class PortRemapperTests
    {
        private static readonly Guid Tunnel = Guid.Parse("11111111-1111-1111-1111-111111111111");
        private static readonly DateTime Start = new(2026, 11, 17, 20, 0, 0, DateTimeKind.Utc);
        private static readonly PortUpdateView Updating = new(Failed: false, "Updating the tunnel's port to 25570.");

        [Fact]
        public void ATunnelHasOneRequestOutAtATime()
        {
            var remapper = new PortRemapper();
            Assert.True(remapper.TryBegin(Tunnel, 25570, Start, byUser: false));

            /* refreshes while it is out, including a user's click and a newer port */
            Assert.False(remapper.TryBegin(Tunnel, 25570, Start.AddSeconds(5), byUser: false));
            Assert.False(remapper.TryBegin(Tunnel, 25571, Start.AddSeconds(5), byUser: true));
            Assert.Equal(Updating, remapper.StatusOf(Tunnel, 25570, Start.AddSeconds(5), retries: true));

            /* AMP moved the game again after playit accepted the first move */
            remapper.Finish(Tunnel, null, Start.AddSeconds(10));
            Assert.True(remapper.TryBegin(Tunnel, 25571, Start.AddSeconds(15), byUser: false));
        }

        [Fact]
        public void AFailedRequestWaitsFiveMinutesBeforeTheNextAutomaticTry()
        {
            var remapper = Failed();

            /* the panel says what failed, and when the next try is */
            Assert.Equal(
                new PortUpdateView(Failed: true, "Could not update the tunnel's port to 25570: playit.gg refused the change: TunnelNotFound. Trying again in 4 minutes."),
                remapper.StatusOf(Tunnel, 25570, Start.AddMinutes(1), retries: true));

            /* with automatic moves off there is no next try */
            Assert.Equal(
                new PortUpdateView(Failed: true, "Could not update the tunnel's port to 25570: playit.gg refused the change: TunnelNotFound."),
                remapper.StatusOf(Tunnel, 25570, Start.AddMinutes(1), retries: false));

            /* the wait holds for any port */
            Assert.False(remapper.TryBegin(Tunnel, 25570, Start.AddMinutes(4).AddSeconds(59), byUser: false));
            Assert.False(remapper.TryBegin(Tunnel, 25571, Start.AddMinutes(1), byUser: false));
            Assert.True(remapper.TryBegin(Tunnel, 25570, Start.AddMinutes(5), byUser: false));
        }

        [Fact]
        public void AUserRetriesAFailedRequestWithoutWaiting()
        {
            Assert.True(Failed().TryBegin(Tunnel, 25570, Start.AddSeconds(30), byUser: true));
        }

        [Fact]
        public void AnAcceptedMoveIsNotSentAgainWhilePlayitStillShowsTheOldPort()
        {
            var remapper = new PortRemapper();
            remapper.TryBegin(Tunnel, 25570, Start, byUser: false);
            remapper.Finish(Tunnel, null, Start);

            Assert.False(remapper.TryBegin(Tunnel, 25570, Start.AddMinutes(1), byUser: false));
            Assert.Equal(Updating, remapper.StatusOf(Tunnel, 25570, Start.AddMinutes(1), retries: true));
            Assert.True(remapper.TryBegin(Tunnel, 25570, Start.AddMinutes(5), byUser: false));
        }

        private static PortRemapper Failed()
        {
            var remapper = new PortRemapper();
            remapper.TryBegin(Tunnel, 25570, Start, byUser: false);
            remapper.Finish(Tunnel, "playit.gg refused the change: TunnelNotFound", Start);
            return remapper;
        }
    }
}
