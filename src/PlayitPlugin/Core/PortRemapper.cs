using System;
using System.Collections.Generic;
using System.Globalization;

namespace PlayitPlugin.Core
{
    /// <summary>
    /// Tracks the requests that move tunnels to the port AMP gives their game, so a fault can't turn into a stream
    /// of requests. A tunnel has at most one request out. After one fails, or succeeds while playit still shows the
    /// old port, the automatic retry waits <see cref="RetryDelay"/>. Only this run of AMP needs it, so nothing is
    /// saved.
    /// </summary>
    public sealed class PortRemapper
    {
        public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);

        private readonly object _sync = new();
        private readonly Dictionary<Guid, Attempt> _attempts = new();

        /// <summary>
        /// Records a request to move <paramref name="tunnelId"/> to <paramref name="port"/>, unless one is out or
        /// the last one is too recent. A user's request skips the wait, but not one that is out.
        /// </summary>
        public bool TryBegin(Guid tunnelId, int port, DateTime now, bool byUser)
        {
            lock (_sync)
            {
                if (_attempts.TryGetValue(tunnelId, out var last))
                {
                    if (last.FinishedAt is not DateTime finishedAt)
                    {
                        return false;
                    }

                    var waits = last.Error != null || last.Port == port;
                    if (waits && !byUser && now - finishedAt < RetryDelay)
                    {
                        return false;
                    }
                }

                _attempts[tunnelId] = new Attempt(port, FinishedAt: null, Error: null);
                return true;
            }
        }

        /// <param name="error">Why the request failed, or null when playit accepted it.</param>
        public void Finish(Guid tunnelId, string? error, DateTime now)
        {
            lock (_sync)
            {
                if (_attempts.TryGetValue(tunnelId, out var attempt))
                {
                    _attempts[tunnelId] = attempt with { FinishedAt = now, Error = error };
                }
            }
        }

        /// <summary>What the panel says about moving the tunnel to <paramref name="port"/>, or null when nothing was tried.</summary>
        /// <param name="retries">True when a failed request is tried again automatically.</param>
        public PortUpdateView? StatusOf(Guid tunnelId, int port, DateTime now, bool retries)
        {
            lock (_sync)
            {
                if (!_attempts.TryGetValue(tunnelId, out var attempt) || attempt.Port != port)
                {
                    return null;
                }

                var target = port.ToString(CultureInfo.InvariantCulture);
                if (attempt.FinishedAt is not DateTime finishedAt || attempt.Error == null)
                {
                    return new PortUpdateView(Failed: false, $"Updating the tunnel's port to {target}.");
                }

                var failed = $"Could not update the tunnel's port to {target}: {attempt.Error.TrimEnd('.')}.";
                if (!retries)
                {
                    return new PortUpdateView(Failed: true, failed);
                }

                var minutes = Math.Max(1, (int)Math.Ceiling((finishedAt + RetryDelay - now).TotalMinutes));
                var next = minutes == 1 ? "1 minute" : $"{minutes.ToString(CultureInfo.InvariantCulture)} minutes";
                return new PortUpdateView(Failed: true, $"{failed} Trying again in {next}.");
            }
        }

        private sealed record Attempt(int Port, DateTime? FinishedAt, string? Error);
    }
}
