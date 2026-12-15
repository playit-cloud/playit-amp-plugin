/* global API, UI, ko, userHasPermission */
/* AMP runs this file with `new Function`, so `this` is the plugin object AMP reads plugin, tabs and stylesheet from. */

const TabId = "tab_PlayitPlugin_Playit";
const RefreshMilliseconds = 5000;
const CallTimeoutMilliseconds = 30000;
/* these wait while AMP restarts or starts an instance */
const SlowCallTimeoutMilliseconds = { SetUpBedrock: 120000, RestartGeyser: 120000 };
const viewModel = new PlayitViewModel();
let refreshTimer = null;

this.plugin = {
    PostInit: function () {
        const tab = document.getElementById(TabId);
        if (tab == null) { return; }
        /* AMP makes the tab's URL from its name, playit.gg. Its web server answers 404 to a path with a dot, which is what a page refresh requests. */
        const menuItem = UI.GetSideMenuItem(TabId);
        if (menuItem != null) { menuItem.shortName = "playit"; }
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
    self.LinkCodeUrl = ko.observable(null);
    self.ApprovalUrl = ko.observable(null);
    self.LinkCode = ko.observable("");
    self.HasPremium = ko.observable(false);
    self.AccountStatus = ko.observable(null);
    self.AgentState = ko.observable("Stopped");
    self.AgentDownloading = ko.observable(false);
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
    /* Failed retries the saved agent, which needs no code */
    self.NeedsLinkCode = ko.pureComputed(() => self.Phase() !== "Failed");
    self.ShowTunnelColumn = ko.pureComputed(() => self.Rows().some(r => r.ShowsDetail));
    self.Filter = ko.observable("");
    self.clearFilter = () => self.Filter("");
    self.VisibleRows = ko.pureComputed(() => {
        const text = self.Filter().trim().toLowerCase();
        if (!text) { return self.Rows(); }
        return self.Rows().filter(r => [r.ServerName, r.AppName, r.Label, r.TunnelName, r.Address, r.PortRange, r.Protocol]
            .some(value => value != null && String(value).toLowerCase().includes(text)));
    });
    self.CanChangeTunnels = ko.pureComputed(() => self.CanManage() && self.IsConnected() && self.TunnelsLoaded());
    self.AgentLabel = ko.pureComputed(function () {
        const versions = `playitd v${self.AgentVersion()} (plugin v${self.PluginVersion()})`;
        switch (self.AgentState()) {
            case "Running": return `${versions} running`;
            case "Restarting": return `${versions} restarting`;
            default: return `${versions} stopped`;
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

    self.connect = async function () {
        const result = await run("Connect", self.NeedsLinkCode() ? self.LinkCode() : "");
        if (result.Ok) { self.LinkCode(""); }
    };
    self.cancelConnect = () => run("CancelConnect");

    self.setUpBedrock = async function (row) {
        const confirmed = await UI.ShowModalAsync("Set up Bedrock", "This will update Bedrock's configuration file to use the correct port then restart the Bedrock instance.",
            UI.Icons.Question, [new UI.ModalAction("Set up", true, "bgGreen"), new UI.ModalAction("Cancel", false)]);
        if (!confirmed) { return; }
        await run("SetUpBedrock", row.Key);
    };
    self.matchProxyProtocol = (row) => run("MatchProxyProtocol", row.Key);

    /* navigator.clipboard exists only on HTTPS and localhost, and AMP is often opened over plain HTTP */
    self.Copied = ko.observable(null);
    async function copyText(text) {
        try {
            await navigator.clipboard.writeText(text);
        } catch {
            const area = document.createElement("textarea");
            area.value = text;
            document.body.appendChild(area);
            area.select();
            document.execCommand("copy");
            area.remove();
        }
        self.Copied(text);
        setTimeout(() => self.Copied() === text && self.Copied(null), 1500);
    }
    self.copyAddress = (row) => copyText(row.Address);
    self.copyLog = () => copyText(self.LogText());

    self.GeyserSetup = ko.observable(null);
    self.GeyserJava = ko.observable(null);
    self.GeyserSetupMessage = ko.observable(null);
    let geyserRowKey = null;

    self.openGeyserSetup = async function (row) {
        geyserRowKey = row.Key;
        self.GeyserJava(null);
        self.GeyserSetupMessage(null);
        await loadGeyserSetup();
    };

    self.closeGeyserSetup = () => self.GeyserSetup(null);

    /* the settings differ per Java instance, so picking one reloads them */
    self.GeyserJava.subscribe(() => { if (self.GeyserSetup()) { loadGeyserSetup(); } });

    async function loadGeyserSetup() {
        const view = await playit("GetGeyserSetup", geyserRowKey, self.GeyserJava() || "");
        if (view.Failed) {
            if (!view.SessionEnded) { self.GeyserSetupMessage(view.Message); }
            return;
        }
        self.GeyserSetup(view);
        if (view.JavaKey && view.JavaKey !== self.GeyserJava()) { self.GeyserJava(view.JavaKey); }
    }

    /* results show in this tab's own dialogs, since AMP's dialogs open behind them */
    self.applyGeyserSetup = async function () {
        self.Busy(true);
        try {
            const result = await playit("ConfigureGeyser", geyserRowKey, self.GeyserJava() || "");
            if (result.Restart) {
                self.GeyserSetup(null);
                openRestart(result.Restart);
                return;
            }
            self.GeyserSetupMessage(result.Message || (result.Ok ? null : "The action failed."));
            await loadGeyserSetup();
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
            self.RestartMessage(result.Ok ? `${prompt.ServerName} is ${prompt.IsRunning ? "restarting" : "starting"}.` : (result.Message || "The action failed."));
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
    self.openApproval = () => openExternal(self.ApprovalUrl());
    self.configure = (row) => openExternal(row.ConfigureUrl);
    self.approveTunnel = (row) => openExternal(row.ApproveUrl);

    self.AgentStoppedByUser = ko.observable(false);
    self.AgentToggleLabel = ko.pureComputed(() => self.AgentStoppedByUser() ? "Start agent" : "Stop agent");

    self.MenuOpen = ko.observable(false);
    self.toggleMenu = () => self.MenuOpen(!self.MenuOpen());
    /* a click anywhere else closes the menu. The gear's own click doesn't bubble here. */
    document.addEventListener("click", () => self.MenuOpen(false));

    self.menuToggleAgent = function () {
        self.MenuOpen(false);
        self.toggleAgent();
    };

    self.LogText = ko.observable(null);
    self.viewLog = async function () {
        self.MenuOpen(false);
        const log = await playit("GetLog");
        if (log && log.Failed) {
            if (!log.SessionEnded) { await UI.ShowModalAsync("playit.gg", log.Message, UI.Icons.Exclamation, UI.OKActionOnly); }
            return;
        }
        self.LogText(log || "Nothing logged yet.");
        /* the newest lines are at the end */
        setTimeout(() => {
            const box = document.getElementById("playitLogText");
            if (box) { box.scrollTop = box.scrollHeight; }
        }, 0);
    };
    self.closeLog = () => self.LogText(null);

    self.toggleAgent = async function () {
        if (self.AgentStoppedByUser()) {
            await run("StartAgent");
            return;
        }
        const confirmed = await UI.ShowModalAsync("Stop playit agent", "Your tunnels will stop working until the agent is started again.",
            UI.Icons.Question, [new UI.ModalAction("Stop agent", true, "bgRed"), new UI.ModalAction("Cancel", false)]);
        if (!confirmed) { return; }
        await run("StopAgent");
    };

    function apply(state) {
        self.Phase(state.Phase);
        self.Message(state.Message);
        self.LinkCodeUrl(state.LinkCodeUrl);
        self.ApprovalUrl(state.ApprovalUrl);
        self.HasPremium(state.HasPremium);
        self.AccountStatus(state.AccountStatus);
        self.AgentState(state.AgentState);
        self.AgentDownloading(state.AgentDownloading);
        self.AgentStoppedByUser(state.AgentStoppedByUser);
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
                return result;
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
            return result;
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
            timer = setTimeout(() => resolve({ Failed: true, Message: "AMP didn't answer in time." }), SlowCallTimeoutMilliseconds[method] ?? CallTimeoutMilliseconds);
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
