using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace PlayitPlugin.Core
{
    /// <summary>api2's AgentLinkStatus. Expired means the user did not approve within 24 hours of the submit.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<LinkStatus>))]
    public enum LinkStatus
    {
        [JsonStringEnumMemberName("pending")]
        Pending,

        [JsonStringEnumMemberName("approved")]
        Approved,

        [JsonStringEnumMemberName("rejected")]
        Rejected,

        [JsonStringEnumMemberName("expired")]
        Expired,
    }

    public enum PlayitApiErrorKind
    {
        /// <summary>The request reached playit and was refused with an endpoint-specific code, such as CodeExpired.</summary>
        Fail,

        /// <summary>playit returned a general error, such as an auth or validation error.</summary>
        Error,

        /// <summary>No usable response: network failure, timeout, or a body that isn't playit's JSON.</summary>
        Transport,

        /// <summary>playit answered, but not in the shape this plugin reads. An API change, not a passing outage.</summary>
        UnexpectedResponse,
    }

    public sealed class PlayitApiException : Exception
    {
        public PlayitApiException(PlayitApiErrorKind kind, string code, string? errorType = null, Exception? inner = null)
            : base($"{kind} {errorType} {code}".Replace("  ", " ", StringComparison.Ordinal), inner)
        {
            Kind = kind;
            Code = code;
            ErrorType = errorType;
        }

        public PlayitApiErrorKind Kind { get; }

        /// <summary>The fail code, error message, or transport problem.</summary>
        public string Code { get; }

        /// <summary>For <see cref="PlayitApiErrorKind.Error"/>, the error type such as auth or validation.</summary>
        public string? ErrorType { get; }

        /// <summary>The agent's key no longer works, which happens when the agent is deleted on playit.gg.</summary>
        public bool IsAgentKeyRejected => Kind == PlayitApiErrorKind.Error && ErrorType == "auth" && Code is "InvalidAgentKey" or "NoLongerValid";

        /// <summary>The panel's text for the error. Callers word fail codes themselves, since their meaning depends on the endpoint.</summary>
        public string Describe()
        {
            return Kind switch
            {
                PlayitApiErrorKind.Transport => $"Could not reach playit.gg: {Code}",
                PlayitApiErrorKind.UnexpectedResponse => $"playit.gg sent a response this plugin doesn't understand: {Code}",
                PlayitApiErrorKind.Error => $"playit.gg returned an error ({ErrorType}): {Code}",
                _ => $"playit.gg refused the request: {Code}",
            };
        }
    }

    /// <summary>
    /// The playit API calls the plugin makes. Every call is a JSON POST answered with
    /// <c>{"status": "success" | "fail" | "error", "data": ...}</c>.
    /// </summary>
    public sealed class PlayitApi
    {
        /// <summary>Upper bound on a response body. An agent's tunnel list is a few hundred KiB at most.</summary>
        public const int MaxResponseBytes = 4 * 1024 * 1024;

        private readonly HttpClient _http;
        private readonly Uri _apiBase;

        public PlayitApi(HttpClient http, Uri apiBase)
        {
            _http = http;
            _apiBase = apiBase;
        }

        public static HttpClient CreateHttpClient(string userAgent)
        {
            var http = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(20),
                MaxResponseContentBufferSize = MaxResponseBytes,
            };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
            return http;
        }

        /// <summary>Creates a pending agent on the account that made <paramref name="code"/>. Its key works once the user approves it.</summary>
        public async Task<LinkedAgent> SubmitLinkCodeAsync(string code, string pluginVersion, CancellationToken cancel)
        {
            var version = Version.Parse(pluginVersion);
            var details = new AgentVariantDetails(AmpAgentVariant.Released.AgentVariantId, version.Major, version.Minor, version.Build);
            var platform = OperatingSystem.IsWindows() ? "windows" : "linux";
            var data = await CallAsync("/v1/agents/link/submit", new LinkSubmitRequest(code, details, platform), null, cancel).ConfigureAwait(false);
            var linked = PlayitJson.Read<LinkedAgent>(data);

            /* the panel opens approval_url, so only a web link is accepted */
            if (!SecretFile.IsValidSecret(linked.AgentSecretKey) || !Uri.TryCreate(linked.ApprovalUrl, UriKind.Absolute, out var approval) || approval.Scheme is not ("https" or "http"))
            {
                throw new PlayitApiException(PlayitApiErrorKind.UnexpectedResponse, "agent_secret_key or approval_url is not in the expected format");
            }

            return linked;
        }

        public async Task<LinkStatus> GetLinkStatusAsync(string secret, CancellationToken cancel)
        {
            var data = await CallAsync("/v1/agents/link/status", new LinkStatusRequest(secret), null, cancel).ConfigureAwait(false);
            return PlayitJson.Read<LinkStatusResponse>(data).Status;
        }

        public async Task<AgentSnapshot> GetAgentSnapshotAsync(string secret, CancellationToken cancel)
        {
            var runData = CallAsync("/v1/agents/rundata", new NoParameters(), secret, cancel);
            var tunnels = CallAsync("/v1/tunnels/list", new NoParameters(), secret, cancel);
            await Task.WhenAll(runData, tunnels).ConfigureAwait(false);
            return AgentSnapshot.FromApi(runData.Result, tunnels.Result);
        }

        public async Task<Guid> CreateTunnelAsync(string secret, TunnelPlan plan, CancellationToken cancel)
        {
            var data = await CallAsync("/v1/tunnels/create", plan.ToRequest(), secret, cancel).ConfigureAwait(false);
            return PlayitJson.Read<CreatedTunnel>(data).Id;
        }

        internal async Task SetTunnelConfigAsync(string secret, Guid tunnelId, AgentConfig config, CancellationToken cancel)
        {
            await CallAsync("/v1/tunnels/config", new TunnelConfigRequest(tunnelId, null, config), secret, cancel).ConfigureAwait(false);
        }

        private async Task<JsonElement> CallAsync(string path, object body, string? secret, CancellationToken cancel)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_apiBase, path))
            {
                Content = new StringContent(PlayitJson.Write(body), Encoding.UTF8, "application/json"),
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (secret != null)
            {
                request.Headers.TryAddWithoutValidation("Authorization", $"Agent-Key {secret}");
            }

            string text;
            int status;
            try
            {
                using var response = await _http.SendAsync(request, cancel).ConfigureAwait(false);
                status = (int)response.StatusCode;
                text = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
            {
                throw new PlayitApiException(PlayitApiErrorKind.Transport, error.Message, inner: error);
            }

            return ParseEnvelope(text, status);
        }

        /// <summary>Returns the success data or throws. playit sends errors with non-2xx statuses, so the body decides.</summary>
        public static JsonElement ParseEnvelope(string text, int httpStatus)
        {
            ApiResponse response;
            try
            {
                response = PlayitJson.Deserialize<ApiResponse>(text);
            }
            catch (JsonException)
            {
                /* proxies in front of playit answer outages with their own pages */
                throw new PlayitApiException(PlayitApiErrorKind.Transport, $"HTTP {httpStatus} with a response that isn't playit's");
            }

            switch (response.Status)
            {
                case ApiStatus.Success:
                    return response.Data;
                case ApiStatus.Fail:
                    throw new PlayitApiException(PlayitApiErrorKind.Fail, CodeOf(response.Data));
                default:
                    var error = PlayitJson.Read<ApiError>(response.Data);
                    throw new PlayitApiException(PlayitApiErrorKind.Error, CodeOf(error.Message), error.Type);
            }
        }

        [JsonConverter(typeof(JsonStringEnumConverter<ApiStatus>))]
        private enum ApiStatus
        {
            [JsonStringEnumMemberName("success")]
            Success,

            [JsonStringEnumMemberName("fail")]
            Fail,

            [JsonStringEnumMemberName("error")]
            Error,
        }

        /// <summary>api2's ApiResponse. Data is the endpoint's result, fail code, or error.</summary>
        private sealed record ApiResponse(ApiStatus Status, JsonElement Data = default);

        /// <summary>api2's ApiResponseError. The message is a string or an object depending on the type.</summary>
        private sealed record ApiError(string Type, JsonElement Message = default);

        /// <summary>Fail codes and error messages are strings, except for variants that carry data.</summary>
        private static string CodeOf(JsonElement value)
        {
            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? "",
                JsonValueKind.Undefined or JsonValueKind.Null => "",
                _ => Truncate(value.GetRawText()),
            };
        }

        private static string Truncate(string text)
        {
            const int max = 200;
            return text.Length <= max ? text : string.Concat(text.AsSpan(0, max), "...");
        }
    }
}
