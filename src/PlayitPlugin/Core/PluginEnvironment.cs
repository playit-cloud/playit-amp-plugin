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
    }

    /// <summary>The game ports of every instance this AMP install manages.</summary>
    public interface IGamePortSource
    {
        /// <summary>False when the plugin isn't loaded on the ADS instance, which is the only one that sees other instances.</summary>
        bool IsAvailable { get; }

        System.Collections.Generic.IReadOnlyList<GamePort> GetGamePorts();
    }

    /// <summary>
    /// playit's API and website. API_BASE is the variable playitd reads, so one setting points both the plugin and
    /// its agent at a development API.
    /// </summary>
    public sealed record PlayitEndpoints(Uri ApiBase, Uri WebBase)
    {
        public static PlayitEndpoints FromEnvironment()
        {
            return new PlayitEndpoints(
                UriFromEnvironment("API_BASE", "https://api.playit.gg"),
                UriFromEnvironment("PLAYIT_WEB_BASE", "https://playit.gg"));
        }

        public string ClaimUrl(string code)
        {
            return new Uri(WebBase, $"/claim/{Uri.EscapeDataString(code)}").ToString();
        }

        public string TunnelUrl(Guid tunnelId)
        {
            return new Uri(WebBase, $"/account/tunnels/{tunnelId}").ToString();
        }

        private static Uri UriFromEnvironment(string name, string fallback)
        {
            var value = Environment.GetEnvironmentVariable(name);
            return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
                ? uri
                : new Uri(fallback);
        }
    }

    /// <summary>Files the plugin keeps in its folder inside the ADS instance.</summary>
    public sealed class PluginPaths
    {
        public PluginPaths(string dataDirectory, Guid instanceId)
        {
            DataDirectory = dataDirectory;
            InstanceId = instanceId;
        }

        public string DataDirectory { get; }

        public Guid InstanceId { get; }

        /// <summary>playitd's own TOML format. playitd also keeps HTTPS certificates in certs/ beside it.</summary>
        public string SecretFile => Path.Combine(DataDirectory, "playit.toml");

        public string LogFile => Path.Combine(DataDirectory, "logs", "playitd.log");

        public string PidFile => Path.Combine(DataDirectory, "playitd.pid");

        /// <summary>Present while the user has stopped the agent, so AMP restarts leave it stopped.</summary>
        public string AgentStoppedFile => Path.Combine(DataDirectory, "agent-stopped");

        public string AgentDirectory => Path.Combine(DataDirectory, "agent");

        /// <summary>
        /// playitd's control socket. It must not collide with an installed playit service. On Linux it is relative
        /// to <see cref="DataDirectory"/>, which playitd runs in, because socket paths are limited to 108 bytes.
        /// </summary>
        public string SocketPath => OperatingSystem.IsWindows() ? $@"\\.\pipe\playitd-amp-{InstanceId:N}" : "playitd.sock";
    }
}
