using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using InstanceManagerPlugin;
using ModuleShared;
using PlayitPlugin.Core;

namespace PlayitPlugin.Amp
{
    /// <summary>
    /// Restarts an instance's application through that instance's own API, signed in with a one-time system token
    /// from ADS. The instance API is the only way to reach the application inside it.
    /// </summary>
    internal sealed class AmpInstanceRestarter : IInstanceRestarter
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

        /// <summary>How long a start waits for an instance that AMP just started to open its API.</summary>
        private const int LoginAttempts = 30;

        private static readonly TimeSpan LoginRetryDelay = TimeSpan.FromSeconds(2);

        private readonly IFeatureManager _features;
        private readonly ITokenRequester _tokens;

        public AmpInstanceRestarter(IFeatureManager features, ITokenRequester tokens)
        {
            _features = features;
            _tokens = tokens;
        }

        public bool IsRunning(Guid instanceId)
        {
            var (instances, instance) = Find(instanceId);
            return instance != null && IsRunning(instances!, instance);
        }

        /// <summary>
        /// AppState comes from the metrics each instance sends ADS every few seconds. It stays at its last value
        /// once the instance stops, so the instance must be running too. It is Undefined until the first metrics
        /// arrive after ADS starts, which counts as running so the panel doesn't briefly report a stopped app.
        /// </summary>
        private static bool IsRunning(LocalInstanceManager instances, AMPInstanceBase instance)
        {
            return instances.InstanceIsRunning(instance) && instance.AppState is ApplicationState.Ready or ApplicationState.Undefined;
        }

        public Task<string?> RestartAsync(Guid instanceId)
        {
            return CallApplicationAsync(instanceId, "Core/Restart", "playit: restart after a Geyser config change", needsApplication: true);
        }

        public async Task<string?> StartAsync(Guid instanceId)
        {
            var (instances, instance) = Find(instanceId);
            if (instances != null && instance != null && !instances.InstanceIsRunning(instance))
            {
                var started = await instances.StartInstance(instanceId).ConfigureAwait(false);
                if (!started.Status)
                {
                    return started.Reason ?? "AMP didn't start the instance.";
                }
            }

            return await CallApplicationAsync(instanceId, "Core/Start", "playit: start after a config change", needsApplication: false).ConfigureAwait(false);
        }

        private async Task<string?> CallApplicationAsync(Guid instanceId, string method, string reason, bool needsApplication)
        {
            var (instances, instance) = Find(instanceId);
            if (instance == null)
            {
                return "The instance no longer exists.";
            }

            if (needsApplication ? !IsRunning(instances!, instance) : !instances!.InstanceIsRunning(instance))
            {
                return $"{instance.FriendlyName} isn't running.";
            }

            var token = await _tokens.RequestTokenAsync(reason, AsSYSTEM: true, Source: "Playit", DeleteImmediately: true, InstanceId: instanceId).ConfigureAwait(false);
            if (string.IsNullOrEmpty(token))
            {
                return "AMP didn't issue a login token for the instance.";
            }

            var api = new Uri(new Uri(instance.URL), "API/");
            var login = await LoginAsync(api, token).ConfigureAwait(false);
            if (!login.Success || string.IsNullOrEmpty(login.SessionID))
            {
                return "The instance refused the login.";
            }

            try
            {
                var outcome = await CallAsync<ActionOutcome>(api, method, login.SessionID, new { }).ConfigureAwait(false);
                return outcome.Status ? null : outcome.Reason ?? $"The instance refused {method}.";
            }
            finally
            {
                await LogoutAsync(api, login.SessionID).ConfigureAwait(false);
            }
        }

        /// <summary>An instance that AMP just started takes a few seconds to open its API.</summary>
        private static async Task<LoginResult> LoginAsync(Uri api, string token)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await CallAsync<LoginResult>(api, "Core/Login", null, new { username = "AMP_SYSTEM", password = "", token, rememberMe = false }).ConfigureAwait(false);
                }
                catch (HttpRequestException) when (attempt < LoginAttempts)
                {
                    await Task.Delay(LoginRetryDelay).ConfigureAwait(false);
                }
            }
        }

        /// <summary>AMP's Core/Login result.</summary>
        private sealed record LoginResult(bool Success, string? SessionID);

        /// <summary>AMP's ActionResult.</summary>
        private sealed record ActionOutcome(bool Status, string? Reason);

        private (LocalInstanceManager? Instances, AMPInstanceBase? Instance) Find(Guid instanceId)
        {
            var instances = _features.RequestFeature<LocalInstanceManager>();
            return (instances, instances?.Instances.FirstOrDefault(i => i.InstanceID == instanceId));
        }

        private static async Task<T> CallAsync<T>(Uri api, string method, string? session, object body)
        {
            using var response = await SendAsync(api, method, session, body).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<T>(AmpJson).ConfigureAwait(false)
                ?? throw new JsonException($"{method} returned null");
        }

        /// <summary>The session expires on its own, so a failed logout doesn't change the restart's outcome.</summary>
        private static async Task LogoutAsync(Uri api, string session)
        {
            try
            {
                using var _ = await SendAsync(api, "Core/Logout", session, new { }).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException)
            {
            }
        }

        private static async Task<HttpResponseMessage> SendAsync(Uri api, string method, string? session, object body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(api, method)) { Content = JsonContent.Create(body) };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (session != null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session);
            }

            return await Http.SendAsync(request).ConfigureAwait(false);
        }

        /// <summary>AMP's API mixes camelCase (sessionID) and PascalCase (Status) names.</summary>
        private static readonly JsonSerializerOptions AmpJson = new() { PropertyNameCaseInsensitive = true };
    }
}
