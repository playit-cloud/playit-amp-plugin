/* global API, UI, ko, userHasPermission */
/* AMP runs this file with `new Function`, so `this` is the plugin object AMP reads plugin, tabs and stylesheet from. */

const TabId = "tab_PlayitPlugin_Playit";
const RefreshMilliseconds = 5000;
const CallTimeoutMilliseconds = 30000;
const viewModel = new PlayitViewModel();
let refreshTimer = null;

this.plugin = {
    PostInit: function () {
        const tab = document.getElementById(TabId);
        if (tab == null) { return; }
        viewModel.CanManage(userHasPermission("Playit.Tunnel.Manage"));
        ko.applyBindings(viewModel, tab);
        refreshTimer = setInterval(function () {
            if (document.getElementById(TabId)?.offsetParent != null) { viewModel.refresh(); }
        }, RefreshMilliseconds);
    },

    Reset: function () {
        clearInterval(refreshTimer);
        refreshTimer = null;
    },
};

this.tabs = [
    {
        File: "Playit.html",
        ExternalTab: false,
        ShortName: "Playit",
        Name: "playit.gg",
        Icon: "public",
        RequiredPermission: "Playit.Tunnel.View",
        Click: function () { viewModel.refresh(); },
        Order: 20,
    },
];

this.stylesheet = "Playit.css";

function PlayitViewModel() {
    const self = this;

    self.Loaded = ko.observable(false);
    self.Phase = ko.observable("NotConnected");
    self.Message = ko.observable(null);
    self.ClaimUrl = ko.observable(null);
    self.HasPremium = ko.observable(false);
    self.AccountStatus = ko.observable(null);
    self.AgentState = ko.observable("Stopped");
    self.AgentLastExit = ko.observable(null);
    self.PluginVersion = ko.observable("");
    self.AgentVersion = ko.observable("");
    self.Notices = ko.observableArray([]);
    self.TunnelsLoaded = ko.observable(false);
    self.Rows = ko.observableArray([]);
    self.Busy = ko.observable(false);
    self.CanManage = ko.observable(false);

    self.IsConnected = ko.pureComputed(() => self.Phase() === "Connected");
    self.IsWaiting = ko.pureComputed(() => self.Phase() === "WaitingForApproval");
    self.IsStarting = ko.pureComputed(() => self.Phase() === "StartingAgent");
    self.CanConnect = ko.pureComputed(() => self.CanManage() && ["NotConnected", "Failed", "AgentRemoved"].includes(self.Phase()));
    self.ConnectLabel = ko.pureComputed(() => self.Phase() === "Failed" ? "Try again" : "Connect to playit.gg");
    self.ShowTunnelColumn = ko.pureComputed(() => self.Rows().some(r => r.ShowsDetail));
    self.CanAddTunnels = ko.pureComputed(() => self.CanManage() && self.IsConnected() && self.TunnelsLoaded());
    self.AgentLabel = ko.pureComputed(function () {
        switch (self.AgentState()) {
            case "Running": return `playitd ${self.AgentVersion()} running`;
            case "Restarting": return `playitd ${self.AgentVersion()} restarting`;
            default: return `playitd ${self.AgentVersion()} stopped`;
        }
    });
    self.AccountLabel = ko.pureComputed(function () {
        if (!self.IsConnected() || self.AccountStatus() == null) { return ""; }
        const plan = self.HasPremium() ? "Premium" : "Free";
        return self.AccountStatus() === "verified" ? plan : `${plan}, email not verified`;
    });

    self.refresh = async function (fresh) {
        const state = await playit("GetState", fresh === true);
        if (state.Failed) {
            if (!state.SessionEnded) { self.Message(state.Message); }
            return;
        }
        apply(state);
        if (self.Help() != null) { await refreshHelp(); }
    };

    self.Refreshing = ko.observable(false);
    self.refreshNow = async function () {
        self.Refreshing(true);
        try {
            await self.refresh(true);
        }
        finally {
            self.Refreshing(false);
        }
    };

    /* an open dialog follows the table, but re-renders only when its content changed */
    async function refreshHelp() {
        const help = await playit("GetBedrockHelp");
        if (!help.Failed && self.Help() != null && JSON.stringify(help) !== JSON.stringify(self.Help())) {
            self.Help(help);
        }
    }

    self.connect = () => run("Connect");
    self.cancelConnect = () => run("CancelConnect");
    self.createTunnel = (row) => run("CreateTunnel", row.Key);
    self.setUpGeyser = (row) => run("ConfigureGeyser", row.Key);
    self.updateTunnelPort = (row) => run("UpdateTunnelPort", row.Key);

    /* navigator.clipboard exists only on HTTPS and localhost, and AMP is often opened over plain HTTP */
    self.Copied = ko.observable(null);
    self.copyAddress = async function (row) {
        try {
            await navigator.clipboard.writeText(row.Address);
        } catch {
            const area = document.createElement("textarea");
            area.value = row.Address;
            document.body.appendChild(area);
            area.select();
            document.execCommand("copy");
            area.remove();
        }
        self.Copied(row.Address);
        setTimeout(() => self.Copied() === row.Address && self.Copied(null), 1500);
    };

    self.RemapPorts = ko.observable(true);
    /* the box has its new state when the click arrives. Returning true keeps it, and the next refresh shows what the plugin saved. */
    self.toggleRemapPorts = function (_, event) {
        run("SetRemapPorts", event.target.checked);
        return true;
    };

    self.Help = ko.observable(null);
    self.HelpMessage = ko.observable(null);

    self.openHelp = async function () {
        self.HelpMessage(null);
        const help = await playit("GetBedrockHelp");
        if (!help.Failed) {
            self.Help(help);
        }
        else if (!help.SessionEnded) {
            await UI.ShowModalAsync("playit.gg", help.Message, UI.Icons.Exclamation, UI.OKActionOnly);
        }
    };

    self.closeHelp = () => self.Help(null);

    /* results show in this tab's own dialogs, since AMP's dialogs open behind them */
    self.configureGeyser = async function (geyser) {
        self.Busy(true);
        try {
            const result = await playit("ConfigureGeyser", geyser.Key);
            if (result.Restart) {
                self.Help(null);
                openRestart(result.Restart);
                return;
            }
            self.HelpMessage(result.Message || (result.Ok ? null : "The action failed."));
            const help = await playit("GetBedrockHelp");
            if (!help.Failed) { self.Help(help); }
        }
        finally {
            self.Busy(false);
            await self.refresh();
        }
    };

    self.RestartPrompt = ko.observable(null);
    self.RestartMessage = ko.observable(null);
    self.Restarted = ko.observable(false);

    self.restartGeyser = async function (prompt) {
        self.Busy(true);
        try {
            const result = await playit("RestartGeyser", prompt.Key);
            self.Restarted(result.Ok === true);
            self.RestartMessage(result.Ok ? `${prompt.ServerName} is restarting.` : (result.Message || "The restart failed."));
        }
        finally {
            self.Busy(false);
        }
    };

    self.closeRestart = () => self.RestartPrompt(null);

    function openRestart(prompt) {
        self.RestartMessage(null);
        self.Restarted(false);
        self.RestartPrompt(prompt);
    }
    self.openClaim = () => openExternal(self.ClaimUrl());
    self.configure = (row) => openExternal(row.ConfigureUrl);

    self.AgentStoppedByUser = ko.observable(false);
    self.AgentToggleLabel = ko.pureComputed(() => self.AgentStoppedByUser() ? "Start agent" : "Stop agent");
    self.AgentToggleTitle = ko.pureComputed(() => self.AgentStoppedByUser() ? "Start playit agent" : "Stop playit agent");

    self.toggleAgent = async function () {
        if (self.AgentStoppedByUser()) {
            await run("StartAgent");
            return;
        }
        const confirmed = await UI.ShowModalAsync("Stop playit agent", "Your tunnels stop working until you start the agent again.",
            UI.Icons.Question, [new UI.ModalAction("Stop agent", true, "bgRed"), new UI.ModalAction("Cancel", false)]);
        if (!confirmed) { return; }
        await run("StopAgent");
    };

    function apply(state) {
        self.Phase(state.Phase);
        self.Message(state.Message);
        self.ClaimUrl(state.ClaimUrl);
        self.HasPremium(state.HasPremium);
        self.AccountStatus(state.AccountStatus);
        self.AgentState(state.AgentState);
        self.AgentStoppedByUser(state.AgentStoppedByUser);
        self.RemapPorts(state.RemapPorts);
        self.AgentLastExit(state.AgentLastExit);
        self.PluginVersion(state.PluginVersion);
        self.AgentVersion(state.AgentVersion);
        self.Notices(state.Notices || []);
        self.TunnelsLoaded(state.TunnelsLoaded);
        self.Rows(state.Rows || []);
        self.Loaded(true);
    }

    async function run(method, ...args) {
        self.Busy(true);
        try {
            const result = await playit(method, ...args);
            if (result.SessionEnded) {
                return;
            }
            else if (result.Restart) {
                openRestart(result.Restart);
            }
            else if (result.Failed || result.Ok === false) {
                await UI.ShowModalAsync("playit.gg", result.Message || "The action failed.", UI.Icons.Exclamation, UI.OKActionOnly);
            }
            else if (result.Message) {
                await UI.ShowModalAsync("playit.gg", result.Message, UI.Icons.Info, UI.OKActionOnly);
            }
        }
        finally {
            self.Busy(false);
            await self.refresh();
        }
    }

    /**
     * Calls one of the plugin's API methods. AMP never settles a call that fails at the network level, such as
     * while ADS restarts, and rejects refused ones. Both come back as { Failed: true }, so nothing waits forever.
     * An ended session is refused as Unauthorized Access, and AMP shows its own login for that.
     */
    async function playit(method, ...args) {
        let timer;
        const timedOut = new Promise(resolve => {
            timer = setTimeout(() => resolve({ Failed: true, Message: "AMP didn't answer in time." }), CallTimeoutMilliseconds);
        });
        try {
            return await Promise.race([API.PlayitPlugin[`${method}Async`](...args), timedOut]);
        }
        catch (error) {
            const response = error?.error;
            return {
                Failed: true,
                SessionEnded: response?.Title === "Unauthorized Access",
                Message: `AMP returned an error: ${response?.Message || response?.Title || error}`,
            };
        }
        finally {
            clearTimeout(timer);
        }
    }

    function openExternal(url) {
        if (url) { window.open(url, "_blank", "noopener"); }
    }
}
