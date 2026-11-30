using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using ModuleShared;
using PlayitPlugin.Core;

namespace PlayitPlugin
{
    /// <summary>
    /// Role permissions for the plugin, assigned under Role Management as Playit.Tunnel.View and
    /// Playit.Tunnel.Manage. The agent secret can create tunnels that expose this machine, so changing anything
    /// needs Manage. Manage also edits Geyser's config and restarts its server, whatever the role's permissions on
    /// that instance.
    /// </summary>
    public enum TunnelPermissions
    {
        [Description("See playit.gg status and tunnels")]
        View,

        [Description("Connect to playit.gg, create tunnels, and set up and restart Geyser")]
        Manage,
    }

    /// <summary>Each [JSONMethod] is callable from the panel as API.PlayitPlugin.&lt;Method&gt;Async.</summary>
    internal sealed class WebMethods : WebMethodsBase
    {
        private static readonly TimeSpan CreateTimeout = TimeSpan.FromSeconds(30);

        private readonly PluginMain _plugin;

        public WebMethods(PluginMain plugin)
        {
            _plugin = plugin;
        }

        [JSONMethod("The playit.gg connection, and each game port with its tunnel. Fresh reads playit again instead of the shared copy.", "PluginStateView")]
        [RequiresPermissions(TunnelPermissions.View)]
        public async Task<object> GetState(bool Fresh = false)
        {
            return await _plugin.Service.GetStateAsync(Fresh).ConfigureAwait(false);
        }

        [JSONMethod("Start connecting to playit.gg. GetState returns the link to approve.", "ActionView")]
        [RequiresPermissions(TunnelPermissions.Manage)]
        public object Connect()
        {
            return _plugin.Service.Connect();
        }

        [JSONMethod("Stop waiting for approval on playit.gg.", "ActionView")]
        [RequiresPermissions(TunnelPermissions.Manage)]
        public object CancelConnect()
        {
            return _plugin.Service.CancelConnect();
        }

        [JSONMethod("Stop the playit agent. Its tunnels stop until it starts again. It stays stopped across AMP restarts.", "ActionView")]
        [RequiresPermissions(TunnelPermissions.Manage)]
        public object StopAgent()
        {
            return _plugin.Service.StopAgent();
        }

        [JSONMethod("Start the playit agent after StopAgent.", "ActionView")]
        [RequiresPermissions(TunnelPermissions.Manage)]
        public object StartAgent()
        {
            return _plugin.Service.StartAgent();
        }

        [JSONMethod("Each Geyser in this AMP install, and the config.yml settings that pointing it at playit changes.", "BedrockHelpView")]
        [RequiresPermissions(TunnelPermissions.View)]
        public async Task<object> GetBedrockHelp()
        {
            return await _plugin.Service.GetBedrockHelpAsync().ConfigureAwait(false);
        }

        [JSONMethod("Point a Geyser at playit, adding its tunnel when it has none. Identified by the Key from GetState.", "ActionView")]
        [RequiresPermissions(TunnelPermissions.Manage)]
        public async Task<object> ConfigureGeyser(string RowKey)
        {
            using var timeout = new CancellationTokenSource(CreateTimeout);
            return await _plugin.Service.ConfigureGeyserAsync(RowKey ?? "", timeout.Token).ConfigureAwait(false);
        }

        [JSONMethod("Restart the server a Geyser row belongs to, so Geyser loads its new config. Identified by the Key from GetState.", "ActionView")]
        [RequiresPermissions(TunnelPermissions.Manage)]
        public async Task<object> RestartGeyser(string RowKey)
        {
            return await _plugin.Service.RestartGeyserAsync(RowKey ?? "").ConfigureAwait(false);
        }

        [JSONMethod("Turn moving tunnels to the ports AMP gives their games on or off.", "ActionView")]
        [RequiresPermissions(TunnelPermissions.Manage)]
        public object SetRemapPorts(bool Enabled)
        {
            return _plugin.Service.SetRemapPorts(Enabled);
        }

        [JSONMethod("Move a row's tunnel to the port AMP gives its game. Identified by the Key from GetState.", "ActionView")]
        [RequiresPermissions(TunnelPermissions.Manage)]
        public async Task<object> UpdateTunnelPort(string RowKey)
        {
            return await _plugin.Service.UpdateTunnelPortAsync(RowKey ?? "").ConfigureAwait(false);
        }

        [JSONMethod("Create a playit tunnel for a row, identified by the Key from GetState. Geyser rows also set up Geyser.", "ActionView")]
        [RequiresPermissions(TunnelPermissions.Manage)]
        public async Task<object> CreateTunnel(string RowKey)
        {
            using var timeout = new CancellationTokenSource(CreateTimeout);
            return await _plugin.Service.CreateTunnelAsync(RowKey ?? "", timeout.Token).ConfigureAwait(false);
        }
    }
}
