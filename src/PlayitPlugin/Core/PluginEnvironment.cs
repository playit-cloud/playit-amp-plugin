using System;
using System.IO;

namespace PlayitPlugin.Core
{
    public interface IPluginLog
    {
        void Info(string message);

        void Warning(string message);

        void Error(string message);
    }

    /// <summary>Restarts the application in an AMP instance, the same as AMP's Restart button.</summary>
    public interface IInstanceRestarter
    {
        /// <summary>True while the instance's application is up, not just the instance.</summary>
        bool IsRunning(Guid instanceId);

        /// <summary>Null on success, otherwise why the restart failed.</summary>
        System.Threading.Tasks.Task<string?> RestartAsync(Guid instanceId);

        /// <summary>
        /// Starts the instance's application, starting the instance first when it is stopped too. Null on success,
        /// otherwise why it didn't start.
        /// </summary>
        System.Threading.Tasks.Task<string?> StartAsync(Guid instanceId);
    }

    /// <summary>The game ports of every instance this AMP install manages.</summary>
    public interface IGamePortSource
    {
        /// <summary>False when the plugin isn't loaded on the ADS instance, which is the only one that sees other instances.</summary>
        bool IsAvailable { get; }

        System.Collections.Generic.IReadOnlyList<GamePort> GetGamePorts();

        /// <summary>
        /// Moves an AMP port to <paramref name="number"/>, spanning <paramref name="count"/> ports. AMP restarts the
        /// instance to apply it. Null on success, otherwise why AMP refused.
        /// </summary>
        System.Threading.Tasks.Task<string?> SetPortAsync(GamePort port, int number, int count);
    }

    /// <summary>
    /// playit's API and website. A development install points the plugin and its playitd at other servers with
    /// endpoints.json in the plugin's folder:
    /// <code>{ "api_base": "http://127.0.0.1:8080", "web_base": "http://localhost:3000" }</code>
    /// </summary>
    public sealed record PlayitEndpoints(Uri ApiBase, Uri WebBase)
    {
        public const string OverrideFile = "endpoints.json";

        public static readonly PlayitEndpoints Production = new(new Uri("https://api.playit.gg"), new Uri("https://playit.gg"));

        public bool IsProduction => this == Production;

        /// <summary>The value playitd reads from API_BASE, which it joins to paths without a separator.</summary>
        public string ApiBaseForAgent => ApiBase.ToString().TrimEnd('/');

        /// <summary>
        /// Production, unless <see cref="OverrideFile"/> in <paramref name="dataDirectory"/> names other servers.
        /// A broken file throws, so a development install never falls back to production unnoticed.
        /// </summary>
        public static PlayitEndpoints Load(string dataDirectory)
        {
            var file = Path.Combine(dataDirectory, OverrideFile);
            if (!File.Exists(file))
            {
                return Production;
            }

            var overrides = PlayitJson.Deserialize<EndpointsFile>(File.ReadAllText(file));
            return new PlayitEndpoints(HttpUri(overrides.ApiBase, file), HttpUri(overrides.WebBase, file));
        }

        public string ClaimUrl(string code)
        {
            return new Uri(WebBase, $"/claim/{Uri.EscapeDataString(code)}").ToString();
        }

        public string UpgradeUrl => new Uri(WebBase, "/account/upgrade?src=playit-amp-plugin").ToString();

        public string TunnelUrl(Guid tunnelId)
        {
            return new Uri(WebBase, $"/account/tunnels/{tunnelId}").ToString();
        }

        private static Uri HttpUri(Uri uri, string file)
        {
            return uri.IsAbsoluteUri && uri.Scheme is "https" or "http"
                ? uri
                : throw new InvalidDataException($"{file}: {uri} is not an http or https URL.");
        }

        private sealed record EndpointsFile(Uri ApiBase, Uri WebBase);
    }

    /// <summary>Files the plugin keeps in its folder inside the ADS instance.</summary>
    public sealed class PluginPaths
    {
        private readonly PlayitEndpoints _endpoints;

        public PluginPaths(string dataDirectory, Guid instanceId, PlayitEndpoints? endpoints = null)
        {
            DataDirectory = dataDirectory;
            InstanceId = instanceId;
            _endpoints = endpoints ?? PlayitEndpoints.Production;
        }

        public string DataDirectory { get; }

        public Guid InstanceId { get; }

        /// <summary>
        /// playitd's own TOML format. playitd also keeps HTTPS certificates in certs/ beside it. Another API has its
        /// own agent, so its secret gets its own file and connecting to it never replaces the production secret.
        /// </summary>
        public string SecretFile => Path.Combine(
            DataDirectory,
            _endpoints.IsProduction ? "playit.toml" : $"playit.{_endpoints.ApiBase.Host}-{_endpoints.ApiBase.Port}.toml");

        public string LogFile => Path.Combine(DataDirectory, "logs", "playitd.log");

        /// <summary>What the plugin did, for the tab's View log. See <see cref="FileLog"/>.</summary>
        public string PluginLogFile => Path.Combine(DataDirectory, "logs", "plugin.log");

        public string PidFile => Path.Combine(DataDirectory, "playitd.pid");

        /// <summary>Present while the user has stopped the agent, so AMP restarts leave it stopped.</summary>
        public string AgentStoppedFile => Path.Combine(DataDirectory, "agent-stopped");

        public string AgentDirectory => Path.Combine(DataDirectory, "agent");

        /// <summary>The agent variant playitd registers as. JSON, because playitd picks the format by extension.</summary>
        public string VersionOverridesFile => Path.Combine(DataDirectory, "playitd-version.json");

        /// <summary>
        /// playitd's control socket. It must not collide with an installed playit service. On Linux it is relative
        /// to <see cref="DataDirectory"/>, which playitd runs in, because socket paths are limited to 108 bytes.
        /// </summary>
        public string SocketPath => OperatingSystem.IsWindows() ? $@"\\.\pipe\playitd-amp-{InstanceId:N}" : "playitd.sock";
    }
}
