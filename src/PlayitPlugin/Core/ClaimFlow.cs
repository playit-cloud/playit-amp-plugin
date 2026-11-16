using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace PlayitPlugin.Core
{
    public enum ClaimStage
    {
        WaitingForUser,
        Approved,
        Complete,
        Rejected,
        Expired,
        Failed,
    }

    /// <summary>How often the claim polls playit, and for how long.</summary>
    public sealed record ClaimTiming(TimeSpan SetupInterval, TimeSpan ExchangeInterval, TimeSpan RetryDelay, TimeSpan WaitForUser, TimeSpan WaitForExchange)
    {
        /// <summary>playit expires claim codes after 8 hours. The plugin stops waiting sooner so an abandoned claim stops polling.</summary>
        public static ClaimTiming Default { get; } = new(
            SetupInterval: TimeSpan.FromSeconds(1),
            ExchangeInterval: TimeSpan.FromSeconds(2),
            RetryDelay: TimeSpan.FromSeconds(5),
            WaitForUser: TimeSpan.FromHours(1),
            WaitForExchange: TimeSpan.FromMinutes(2));
    }

    /// <summary>
    /// playit's agent claim. The user approves the code at the claim URL, then the code is exchanged for the
    /// agent's secret. The claim asks for a self-managed agent, which may create its own tunnels.
    /// </summary>
    public sealed class ClaimFlow
    {
        private readonly PlayitApi _api;
        private readonly string _version;
        private readonly ClaimTiming _timing;
        private int _stage = (int)ClaimStage.WaitingForUser;
        private string? _problem;

        public ClaimFlow(PlayitApi api, string code, string version, ClaimTiming timing)
        {
            _api = api;
            Code = code;
            _version = version;
            _timing = timing;
        }

        public string Code { get; }

        public ClaimStage Stage => (ClaimStage)Volatile.Read(ref _stage);

        /// <summary>The last error talking to playit. Set while still retrying, and when the claim fails.</summary>
        public string? Problem => Volatile.Read(ref _problem);

        /// <summary>80 random bits as 20 hex characters, the longest code playit accepts.</summary>
        public static string NewCode()
        {
            return Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(10));
        }

        /// <summary>Returns the agent secret, or null when the claim ends without one. See <see cref="Stage"/> for why.</summary>
        public async Task<string?> RunAsync(CancellationToken cancel)
        {
            if (!await WaitForApprovalAsync(cancel).ConfigureAwait(false))
            {
                return null;
            }

            SetStage(ClaimStage.Approved);
            var secret = await ExchangeAsync(cancel).ConfigureAwait(false);
            if (secret != null)
            {
                SetStage(ClaimStage.Complete);
            }

            return secret;
        }

        private async Task<bool> WaitForApprovalAsync(CancellationToken cancel)
        {
            var deadline = DateTime.UtcNow + _timing.WaitForUser;
            while (DateTime.UtcNow < deadline)
            {
                ClaimSetupState state;
                try
                {
                    state = await _api.ClaimSetupAsync(Code, _version, cancel).ConfigureAwait(false);
                    SetProblem(null);
                }
                catch (PlayitApiException error) when (error is { Kind: PlayitApiErrorKind.Fail, Code: "CodeExpired" })
                {
                    return Finish(ClaimStage.Expired, null);
                }
                catch (PlayitApiException error) when (error.Kind == PlayitApiErrorKind.Transport)
                {
                    SetProblem($"Could not reach playit.gg: {error.Code}");
                    await Task.Delay(_timing.RetryDelay, cancel).ConfigureAwait(false);
                    continue;
                }
                catch (PlayitApiException error)
                {
                    return Finish(ClaimStage.Failed, $"Connecting failed: {error.Code}");
                }

                switch (state)
                {
                    case ClaimSetupState.UserAccepted:
                        return true;
                    case ClaimSetupState.UserRejected:
                        return Finish(ClaimStage.Rejected, null);
                }

                await Task.Delay(_timing.SetupInterval, cancel).ConfigureAwait(false);
            }

            return Finish(ClaimStage.Expired, null);
        }

        private async Task<string?> ExchangeAsync(CancellationToken cancel)
        {
            var deadline = DateTime.UtcNow + _timing.WaitForExchange;
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    var secret = await _api.ClaimExchangeAsync(Code, cancel).ConfigureAwait(false);
                    if (SecretFile.IsValidSecret(secret))
                    {
                        return secret;
                    }

                    Finish(ClaimStage.Failed, "playit.gg returned a secret in an unknown format");
                    return null;
                }
                catch (PlayitApiException error) when (error is { Kind: PlayitApiErrorKind.Fail, Code: "NotAccepted" } || error.Kind == PlayitApiErrorKind.Transport)
                {
                    SetProblem(error.Kind == PlayitApiErrorKind.Transport ? $"Could not reach playit.gg: {error.Code}" : null);
                }
                catch (PlayitApiException error) when (error is { Kind: PlayitApiErrorKind.Fail, Code: "UserRejected" })
                {
                    Finish(ClaimStage.Rejected, null);
                    return null;
                }
                catch (PlayitApiException error) when (error is { Kind: PlayitApiErrorKind.Fail, Code: "CodeExpired" })
                {
                    Finish(ClaimStage.Expired, null);
                    return null;
                }
                catch (PlayitApiException error)
                {
                    Finish(ClaimStage.Failed, $"Connecting failed: {error.Code}");
                    return null;
                }

                await Task.Delay(_timing.ExchangeInterval, cancel).ConfigureAwait(false);
            }

            Finish(ClaimStage.Failed, "playit.gg approved the agent but did not hand over its secret in time");
            return null;
        }

        private bool Finish(ClaimStage stage, string? problem)
        {
            SetProblem(problem);
            SetStage(stage);
            return false;
        }

        private void SetStage(ClaimStage stage)
        {
            Volatile.Write(ref _stage, (int)stage);
        }

        private void SetProblem(string? problem)
        {
            Volatile.Write(ref _problem, problem);
        }
    }
}
