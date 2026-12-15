using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace PlayitPlugin.Core
{
    public enum ConnectionPhase
    {
        /// <summary>No agent secret. The user can connect.</summary>
        NotConnected,

        /// <summary>An agent submitted with a link code is waiting for the user to approve it on playit.gg.</summary>
        WaitingForApproval,

        /// <summary>Downloading or starting playitd.</summary>
        StartingAgent,

        Connected,

        /// <summary>Reading the saved agent, waiting for approval, or the agent download failed. The message says how.</summary>
        Failed,

        /// <summary>playit rejected the agent's secret, which happens when the agent is deleted on playit.gg.</summary>
        AgentRemoved,

        /// <summary>The plugin is loaded on an instance other than ADS and can't see any game servers.</summary>
        NotOnAds,
    }

    /// <summary>
    /// Connects this AMP install to a playit account and creates tunnels for its game servers. One playitd runs
    /// per AMP install and carries every tunnel the plugin creates.
    /// </summary>
    public sealed class PlayitService : IDisposable
    {
        /// <summary>Several open tabs share one fetch of the agent's tunnels per this period, while playitd isn't pushing its state.</summary>
        private static readonly TimeSpan SnapshotMaxAge = TimeSpan.FromSeconds(5);

        /// <summary>
        /// While playitd pushes its state, a fetch stays current until playitd reports a change, or this long in case
        /// a push was missed.
        /// </summary>
        private static readonly TimeSpan PushedSnapshotMaxAge = TimeSpan.FromMinutes(10);

        /// <summary>A burst of changes pushed by playitd within this time makes one tunnel check.</summary>
        private static readonly TimeSpan PushedChangeDelay = TimeSpan.FromSeconds(2);

        private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(5);

        /// <summary>How often missing tunnels are created, and tunnels compared with AMP's ports while no tab is open.</summary>
        private static readonly TimeSpan TunnelCheckInterval = TimeSpan.FromMinutes(1);

        /// <summary>A row whose create failed waits this long before the next try, unless the plugin reconnects first.</summary>
        internal static readonly TimeSpan CreateRetryDelay = TimeSpan.FromMinutes(5);

        private static readonly TimeSpan CreateTimeout = TimeSpan.FromSeconds(30);

        private static readonly TimeSpan PortUpdateTimeout = TimeSpan.FromSeconds(30);

        /// <summary>How much of the plugin's log View log shows.</summary>
        private const int LogViewBytes = 256 * 1024;

        private readonly PluginPaths _paths;
        private readonly PlayitEndpoints _endpoints;
        private readonly HttpClient _http;
        private readonly PlayitApi _api;
        private readonly IGamePortSource _ports;
        private readonly IInstanceRestarter _restarter;
        private readonly IPluginLog _log;
        private readonly string _pluginVersion;
        private readonly TimeSpan _linkPollInterval;
        private readonly TimeProvider _time;
        private readonly SecretFile _secretFile;
        private readonly AgentRelease? _release;
        private readonly AgentProcess _agent;
        private readonly PortRemapper _remapper = new();
        private Timer? _tunnelCheckTimer;
        private readonly SemaphoreSlim _tunnelCheck = new(1, 1);
        private int _pushedCheckScheduled;

        private readonly object _sync = new();
        private Work _work = new();
        private ConnectionPhase _phase = ConnectionPhase.NotConnected;
        private string? _message;
        private PendingLink? _link;
        private string? _secret;

        /// <summary>The last failed create of each row without a tunnel, by plan key.</summary>
        private readonly Dictionary<string, CreateFailure> _createFailures = new();
        private AgentSnapshot? _snapshot;
        private DateTime _snapshotAt;
        private int _snapshotVersion;

        /// <summary>True while starting the agent means downloading playitd first.</summary>
        private volatile bool _downloadingAgent;
        private Task<AgentSnapshot>? _snapshotFetch;
        private string? _lastLogged;
        private readonly ProblemLog _problems;

        public PlayitService(PluginPaths paths, PlayitEndpoints endpoints, HttpClient http, IGamePortSource ports, IInstanceRestarter restarter, IPluginLog log, string pluginVersion, TimeSpan? linkPollInterval = null, Func<string, AgentChild>? launchAgent = null, TimeProvider? time = null)
        {
            _paths = paths;
            _endpoints = endpoints;
            _http = http;
            _api = new PlayitApi(http, endpoints.ApiBase);
            _ports = ports;
            _restarter = restarter;
            _log = log;
            _problems = new ProblemLog(log);
            _pluginVersion = pluginVersion;
            _linkPollInterval = linkPollInterval ?? PendingLink.DefaultPollInterval;
            _time = time ?? TimeProvider.System;
            _secretFile = new SecretFile(paths.SecretFile);
            _release = AgentRelease.ForCurrentPlatform();
            _agent = new AgentProcess(paths, endpoints, log, pluginVersion, OnAgentStateChanged, launchAgent);
        }

        /// <summary>Starts the agent when this install was connected before, or resumes waiting for its approval.</summary>
        public void Start()
        {
            if (!_ports.IsAvailable)
            {
                SetPhase(ConnectionPhase.NotOnAds, "This plugin must be loaded on the ADS instance, the one that lists your other instances.");
                _log.Error("The playit plugin must be loaded on the ADS instance. It can't see any game servers from here.");
                return;
            }

            if (_release == null)
            {
                SetPhase(ConnectionPhase.Failed, $"playit has no agent build for {RuntimeInformation.OSDescription} on {RuntimeInformation.OSArchitecture}.");
                return;
            }

            _tunnelCheckTimer = new Timer(_ =>
            {
                /* a check that outlasts the interval must not queue more behind it */
                if (_tunnelCheck.CurrentCount > 0)
                {
                    _ = CheckTunnelsAsync(DateTime.UtcNow);
                }
            }, null, TunnelCheckInterval, TunnelCheckInterval);

            if (ReadAgent(out var secret, out var link) != null)
            {
                return;
            }

            if (link != null)
            {
                WaitForApproval(link);
                return;
            }

            if (secret == null)
            {
                return;
            }

            /* stopped by the user before AMP restarted: stays connected, with the agent off */
            if (File.Exists(_paths.AgentStoppedFile))
            {
                BeginWork(ConnectionPhase.Connected, secret);
                _ = CheckTunnelsAsync(DateTime.UtcNow);
                return;
            }

            var work = BeginWork(ConnectionPhase.StartingAgent, secret);
            _ = Task.Run(() => StartAgentAsync(secret, work));
        }

        /// <summary>
        /// Submits a link code from playit.gg and waits for the user to approve the new agent. When this install
        /// already has an agent, retries waiting for its approval or starting it instead, and the code is ignored.
        /// </summary>
        public async Task<ActionView> ConnectAsync(string code, CancellationToken cancel)
        {
            ConnectionPhase phase;
            lock (_sync)
            {
                phase = _phase;
            }

            switch (phase)
            {
                case ConnectionPhase.NotOnAds:
                    return ActionView.Failure("This plugin must be loaded on the ADS instance.");
                case ConnectionPhase.WaitingForApproval or ConnectionPhase.StartingAgent or ConnectionPhase.Connected:
                    return ActionView.Success();
            }

            if (_release == null)
            {
                return ActionView.Failure("playit has no agent build for this platform.");
            }

            /* a rejected secret is replaced by a new link */
            string? secret = null;
            PendingLink? link = null;
            if (phase != ConnectionPhase.AgentRemoved && ReadAgent(out secret, out link) is string problem)
            {
                return ActionView.Failure(problem);
            }

            if (link != null)
            {
                WaitForApproval(link);
                return ActionView.Success();
            }

            if (secret != null)
            {
                var work = BeginWork(ConnectionPhase.StartingAgent, secret);
                _ = Task.Run(() => StartAgentAsync(secret, work));
                return ActionView.Success();
            }

            code = code.Trim();
            if (code.Length == 0)
            {
                /* Try again after a failed read of an agent that is gone now: the panel then asks for a code */
                if (phase == ConnectionPhase.Failed)
                {
                    BeginWork(ConnectionPhase.NotConnected, null);
                    return ActionView.Success();
                }

                return ActionView.Failure("Enter the link code from playit.gg.");
            }

            LinkedAgent linked;
            try
            {
                linked = await _api.SubmitLinkCodeAsync(code, _pluginVersion, cancel).ConfigureAwait(false);
            }
            catch (PlayitApiException error)
            {
                return ActionView.Failure(DescribeSubmitError(error));
            }
            catch (OperationCanceledException)
            {
                return ActionView.Failure("playit.gg didn't answer in time.");
            }

            link = new PendingLink(linked.AgentId, linked.ApprovalUrl, linked.AgentSecretKey);
            try
            {
                link.Write(_paths.PendingLinkFile);
                _secretFile.Write(link.Secret);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return ActionView.Failure($"Could not save the agent secret to {_paths.SecretFile}: {error.Message}");
            }

            _log.Info($"playit agent {link.AgentId} is waiting for approval on playit.gg.");
            WaitForApproval(link);
            return ActionView.Success();
        }

        /// <summary>Stops waiting for approval and discards the agent's key, so a new link code can be entered.</summary>
        public ActionView CancelConnect()
        {
            lock (_sync)
            {
                if (_phase != ConnectionPhase.WaitingForApproval)
                {
                    return ActionView.Success();
                }
            }

            BeginWork(ConnectionPhase.NotConnected, null);
            return DiscardLink() is string problem ? ActionView.Failure(problem) : ActionView.Success();
        }

        private static string DescribeSubmitError(PlayitApiException error)
        {
            return error.Kind != PlayitApiErrorKind.Fail
                ? error.Describe()
                : error.Code switch
                {
                    "CodeNotFound" => "That code was not found. Check the code and try again.",
                    "CodeExpired" => "That code has expired. Get a new code on playit.gg.",
                    "CodeAlreadyUsed" => "That code was already used. Get a new code on playit.gg.",
                    "AgentVersionNotFound" => "This plugin version is not registered with playit.gg. Update the plugin, then try again.",
                    _ => $"playit.gg refused the code: {error.Code}",
                };
        }

        /// <summary>
        /// Stops playitd and keeps it stopped across AMP restarts. The secret stays, so starting it again resumes
        /// the same agent and its tunnels instead of linking a new one.
        /// </summary>
        public ActionView StopAgent()
        {
            lock (_sync)
            {
                if (_phase != ConnectionPhase.Connected)
                {
                    return ActionView.Failure("The playit agent isn't running.");
                }
            }

            File.WriteAllText(_paths.AgentStoppedFile, "");
            _agent.Stop();
            _log.Info("Stopped the playit agent.");
            return ActionView.Success();
        }

        public ActionView StartAgent()
        {
            string? secret;
            lock (_sync)
            {
                secret = _phase == ConnectionPhase.Connected ? _secret : null;
            }

            if (secret == null)
            {
                return ActionView.Failure("Connect to playit.gg first.");
            }

            File.Delete(_paths.AgentStoppedFile);
            var work = BeginWork(ConnectionPhase.StartingAgent, secret);
            _ = Task.Run(() => StartAgentAsync(secret, work));
            return ActionView.Success();
        }

        /// <param name="fresh">Reads playit again instead of the copy shared by tabs for a few seconds.</param>
        public async Task<PluginStateView> GetStateAsync(bool fresh = false)
        {
            ConnectionPhase phase;
            string? message;
            PendingLink? link;
            string? secret;
            lock (_sync)
            {
                phase = _phase;
                message = _message;
                link = _link;
                secret = _secret;
            }

            IReadOnlyList<TunnelPlan> plans = [];
            if (_ports.IsAvailable)
            {
                try
                {
                    plans = TunnelPlanner.Plan(_ports.GetGamePorts());
                }
                catch (Exception error)
                {
                    message ??= $"Could not read AMP's instances: {error.Message}";
                }
            }

            AgentSnapshot? snapshot = null;
            if (phase == ConnectionPhase.Connected && secret != null)
            {
                try
                {
                    snapshot = await GetSnapshotAsync(secret, fresh).ConfigureAwait(false);
                    if (!snapshot.IsSelfManaged)
                    {
                        message = "playit.gg reports this agent is not self-managed, so it can't create tunnels. Delete the agent on playit.gg, then connect again.";
                    }
                    else
                    {
                        StartPortUpdates(secret, plans, snapshot);
                    }
                }
                catch (PlayitApiException error) when (error.IsAgentKeyRejected)
                {
                    HandleSecretRejected(secret);
                    phase = ConnectionPhase.AgentRemoved;
                    message = SecretRejectedMessage;
                }
                catch (PlayitApiException error)
                {
                    message = $"Could not load tunnels from playit.gg: {error.Code}";
                    ReportLoadProblem(message);
                }
                catch (Exception error)
                {
                    ReportLoadProblem($"Could not load tunnels from playit.gg: {error}");
                    message = $"Could not load tunnels from playit.gg: {error.Message}";
                }
            }

            if (phase == ConnectionPhase.WaitingForApproval && link?.Problem is string linkProblem)
            {
                message = linkProblem;
            }

            var rows = RowsFor(plans, snapshot);
            if (snapshot != null)
            {
                /* without tunnels, rows lose their tunnel's problems, which would log as cleared */
                ReportRowProblems(rows);
            }

            return new PluginStateView
            {
                Phase = phase.ToString(),
                Message = message,
                LinkCodeUrl = _endpoints.LinkCodeUrl,
                ApprovalUrl = phase == ConnectionPhase.WaitingForApproval ? link?.ApprovalUrl : null,
                HasPremium = snapshot?.HasPremium ?? false,
                AccountStatus = snapshot?.AccountStatus,
                AgentState = _agent.State.ToString(),
                AgentDownloading = _downloadingAgent,
                AgentStoppedByUser = File.Exists(_paths.AgentStoppedFile),
                AgentLastExit = _agent.LastExit,
                PluginVersion = _pluginVersion,
                AgentVersion = AgentRelease.Version,
                Notices = snapshot?.Notices ?? [],
                TunnelsLoaded = snapshot != null,
                Rows = rows,
            };
        }

        private IReadOnlyList<TunnelRowView> RowsFor(IReadOnlyList<TunnelPlan> plans, AgentSnapshot? snapshot)
        {
            var now = DateTime.UtcNow;
            return plans
                    .OrderBy(p => p.ServerName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(p => p.InstanceId)
                    .ThenBy(p => p.TunnelType == null)
                    .ThenBy(p => p.LocalPort)
                    .Select(p => ToView(p, TunnelFor(snapshot, p), plans.Count(other => other.InstanceId == p.InstanceId) > 1, now))
                    .ToList();
        }

        /// <summary>The tunnel the plugin created for the plan's AMP port, wherever AMP has moved that port since.</summary>
        private static PlayitTunnel? TunnelFor(AgentSnapshot? snapshot, TunnelPlan plan)
        {
            return snapshot?.Tunnels.FirstOrDefault(t => t.AmpId == plan.Key);
        }

        /// <summary>
        /// Points a Geyser at its playit tunnel. A standalone Geyser is also pointed at the Java instance
        /// <paramref name="javaKey"/>, since nothing else tells it where to forward players.
        /// </summary>
        public async Task<ActionView> ConfigureGeyserAsync(string planKey, string? javaKey)
        {
            string? secret;
            lock (_sync)
            {
                secret = _phase == ConnectionPhase.Connected ? _secret : null;
            }

            if (secret == null)
            {
                return ActionView.Failure("Connect to playit.gg first.");
            }

            var plans = TunnelPlanner.Plan(_ports.GetGamePorts());
            var plan = plans.FirstOrDefault(p => p.Key == planKey && p.Geyser != null);
            if (plan == null)
            {
                return ActionView.Failure("That Geyser is no longer part of an AMP instance.");
            }

            JavaTarget? java = null;
            if (plan.Geyser!.IsStandalone)
            {
                java = JavaInstancesOf(plans).FirstOrDefault(j => j.Key == javaKey)?.Target;
                if (java == null)
                {
                    return ActionView.Failure("Select the Minecraft Java instance Geyser forwards players to.");
                }
            }

            try
            {
                return await SetUpGeyserAsync(secret, plan, java).ConfigureAwait(false);
            }
            catch (PlayitApiException error)
            {
                return ActionView.Failure($"Could not load tunnels from playit.gg: {error.Code}");
            }
        }

        /// <summary>
        /// The Set up Geyser dialog for a Geyser row, with the settings for Java instance <paramref name="javaKey"/>.
        /// With no key, the Java instance config.yml already forwards to is picked, if any.
        /// </summary>
        public async Task<GeyserSetupView> GetGeyserSetupAsync(string planKey, string? javaKey)
        {
            var plans = TunnelPlanner.Plan(_ports.IsAvailable ? _ports.GetGamePorts() : []);
            var plan = plans.FirstOrDefault(p => p.Key == planKey && p.Geyser != null);
            if (plan == null)
            {
                return new GeyserSetupView { Key = planKey, InstanceName = "", Settings = [], Problem = "That Geyser is no longer part of an AMP instance." };
            }

            string? secret;
            lock (_sync)
            {
                secret = _phase == ConnectionPhase.Connected ? _secret : null;
            }

            AgentSnapshot? snapshot = null;
            if (secret != null)
            {
                try
                {
                    snapshot = await GetSnapshotAsync(secret, fresh: false).ConfigureAwait(false);
                }
                catch (PlayitApiException)
                {
                    /* the settings still show, with the token counted as a change */
                }
            }

            var javas = plan.Geyser!.IsStandalone ? JavaInstancesOf(plans) : null;
            JavaInstance? java = null;
            IReadOnlyList<GeyserSettingState> settings = [];
            string? problem = null;
            if (!plan.Geyser.Exists)
            {
                problem = $"Start {plan.ServerName} once so Geyser creates its config.";
            }
            else
            {
                try
                {
                    var current = javas == null ? null : plan.Geyser.Java();
                    java = javaKey != null
                        ? javas?.FirstOrDefault(j => j.Key == javaKey)
                        : javas?.FirstOrDefault(j => j.Target == current) ?? (javas?.Count == 1 ? javas[0] : null);
                    settings = plan.Geyser.Settings(TunnelFor(snapshot, plan)?.NetherNetToken, java?.Target);
                }
                catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException)
                {
                    problem = $"Could not read {plan.Geyser.Path}: {error.Message}";
                }
            }

            return new GeyserSetupView
            {
                Key = plan.Key,
                InstanceName = plan.ServerName,
                JavaInstances = javas?.Select(j => new JavaInstanceView(j.Key, j.Name)).ToList(),
                JavaKey = java?.Key,
                Settings = settings,
                Problem = problem,
            };
        }

        /// <summary>The Java instances a standalone Geyser can forward to: each Minecraft Java game port.</summary>
        private static List<JavaInstance> JavaInstancesOf(IReadOnlyList<TunnelPlan> plans)
        {
            return plans
                .Where(p => p.TunnelType == "minecraft-java")
                .Select(p => new JavaInstance(p.Key, $"{p.ServerName} ({p.LocalIp}:{p.LocalPort.ToString(CultureInfo.InvariantCulture)})", new JavaTarget(p.LocalIp, p.LocalPort)))
                .ToList();
        }

        /// <param name="Key">The Java row's key.</param>
        private sealed record JavaInstance(string Key, string Name, JavaTarget Target);

        /// <summary>Restarts, or starts, the instance a Geyser row belongs to, so Geyser loads its new config.</summary>
        public async Task<ActionView> RestartGeyserAsync(string planKey)
        {
            var plan = TunnelPlanner.Plan(_ports.GetGamePorts()).FirstOrDefault(p => p.Key == planKey && p.Geyser != null);
            if (plan == null)
            {
                return ActionView.Failure("That Geyser is no longer part of an AMP instance.");
            }

            var wasRunning = _restarter.IsRunning(plan.InstanceId);
            string? problem;
            try
            {
                problem = wasRunning
                    ? await _restarter.RestartAsync(plan.InstanceId).ConfigureAwait(false)
                    : await _restarter.StartAsync(plan.InstanceId).ConfigureAwait(false);
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                problem = $"AMP didn't answer: {error.Message}";
            }

            var verb = wasRunning ? "restart" : "start";
            if (problem != null)
            {
                return ActionView.Failure($"Could not {verb} {plan.ServerName}: {problem}");
            }

            _log.Info($"Asked {plan.ServerName} to {verb} so Geyser loads its playit config.");
            return ActionView.Success();
        }

        /// <summary>The end of the plugin's log, for the tab's View log.</summary>
        public string ReadLog()
        {
            try
            {
                return FileLog.Tail(_paths.PluginLogFile, LogViewBytes);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return $"Could not read {_paths.PluginLogFile}: {error.Message}";
            }
        }

        /// <summary>Sets the tunnel's proxy_protocol to what the Minecraft server's config expects.</summary>
        public async Task<ActionView> MatchProxyProtocolAsync(string planKey)
        {
            string? secret;
            lock (_sync)
            {
                secret = _phase == ConnectionPhase.Connected ? _secret : null;
            }

            if (secret == null)
            {
                return ActionView.Failure("Connect to playit.gg first.");
            }

            var plan = TunnelPlanner.Plan(_ports.GetGamePorts()).FirstOrDefault(p => p.Key == planKey);
            if (plan?.ProxyProtocol is not bool expected)
            {
                return ActionView.Failure("This instance's proxy-protocol setting couldn't be read.");
            }

            try
            {
                var tunnel = TunnelFor(await GetSnapshotAsync(secret, fresh: true).ConfigureAwait(false), plan);
                if (tunnel == null)
                {
                    return ActionView.Failure("This port has no tunnel.");
                }

                if (tunnel.Config.SendsProxyProtocol == expected)
                {
                    return ActionView.Success();
                }

                using var timeout = new CancellationTokenSource(PortUpdateTimeout);
                await _api.SetTunnelConfigAsync(secret, tunnel.Id, tunnel.Config.WithProxyProtocol(expected), timeout.Token).ConfigureAwait(false);
                InvalidateSnapshot();
                _log.Info($"Turned proxy-protocol {(expected ? "on" : "off")} for playit tunnel {tunnel.Id} of {plan.ServerName}.");
                return ActionView.Success();
            }
            catch (PlayitApiException error) when (error.IsAgentKeyRejected)
            {
                HandleSecretRejected(secret);
                return ActionView.Failure(SecretRejectedMessage);
            }
            catch (PlayitApiException error)
            {
                return ActionView.Failure(error.Kind == PlayitApiErrorKind.Fail ? $"playit.gg refused the change: {error.Code}" : DescribeCreateError(error));
            }
            catch (OperationCanceledException)
            {
                return ActionView.Failure("playit.gg didn't answer in time.");
            }
        }

        /// <summary>
        /// Points Bedrock Dedicated Server's NetherNet UDP Transport Ports at the game port alone. AMP restarts the
        /// instance to apply it but leaves BDS stopped, so BDS is started again when it was running.
        /// </summary>
        public async Task<ActionView> SetUpBedrockAsync(string planKey)
        {
            var plan = TunnelPlanner.Plan(_ports.GetGamePorts()).FirstOrDefault(p => p.Key == planKey && p.UdpTransportPorts != null);
            if (plan == null)
            {
                return ActionView.Failure("That Bedrock instance is no longer part of AMP.");
            }

            if (plan.BedrockState == BedrockState.SetUp)
            {
                return ActionView.Success();
            }

            var wasRunning = _restarter.IsRunning(plan.InstanceId);
            string? problem;
            try
            {
                problem = await _ports.SetPortAsync(plan.UdpTransportPorts!, plan.LocalPort, count: 1).ConfigureAwait(false);
            }
            catch (Exception error) when (error is InvalidOperationException or System.Text.Json.JsonException)
            {
                problem = error.Message;
            }

            if (problem != null)
            {
                return ActionView.Failure($"AMP didn't change {plan.ServerName}'s ports: {problem}");
            }

            _log.Info($"Moved {plan.ServerName}'s NetherNet UDP Transport Ports to {plan.LocalPort}.");
            if (!wasRunning)
            {
                return ActionView.Success();
            }

            try
            {
                problem = await _restarter.StartAsync(plan.InstanceId).ConfigureAwait(false);
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                problem = $"AMP didn't answer: {error.Message}";
            }

            return problem == null
                ? ActionView.Success()
                : ActionView.Success($"{plan.ServerName} is set up, but didn't start again: {problem}");
        }

        public void Dispose()
        {
            _tunnelCheckTimer?.Dispose();
            BeginWork(ConnectionPhase.NotConnected, null);
            _agent.Dispose();
        }

        /// <summary>
        /// Creates the tunnel of each row that has none, and compares tunnels with AMP's ports when no open tab
        /// does, since AMP moves ports from other pages. One check runs at a time.
        /// </summary>
        internal async Task CheckTunnelsAsync(DateTime now)
        {
            await _tunnelCheck.WaitAsync().ConfigureAwait(false);
            try
            {
                string? secret;
                lock (_sync)
                {
                    secret = _phase == ConnectionPhase.Connected ? _secret : null;
                }

                if (secret == null || !_ports.IsAvailable)
                {
                    return;
                }

                var snapshot = await GetSnapshotAsync(secret, fresh: false).ConfigureAwait(false);
                if (snapshot.IsSelfManaged)
                {
                    var plans = TunnelPlanner.Plan(_ports.GetGamePorts());
                    StartPortUpdates(secret, plans, snapshot);
                    await CreateMissingTunnelsAsync(secret, plans, snapshot, now).ConfigureAwait(false);
                }
            }
            catch (PlayitApiException error) when (error.IsAgentKeyRejected)
            {
                /* GetState reports it when a tab opens */
            }
            catch (Exception error)
            {
                LogOnce($"Checking tunnels failed: {error.Message}");
            }
            finally
            {
                _tunnelCheck.Release();
            }
        }

        /// <summary>
        /// Creates each missing tunnel in turn. A row whose create failed waits <see cref="CreateRetryDelay"/>.
        /// When playit can't be reached or rate limits the plugin, the next row would fail the same way, so the
        /// rest wait for the next check.
        /// </summary>
        private async Task CreateMissingTunnelsAsync(string secret, IReadOnlyList<TunnelPlan> plans, AgentSnapshot snapshot, DateTime now)
        {
            lock (_sync)
            {
                foreach (var gone in _createFailures.Keys.Where(key => !plans.Any(p => p.Key == key)).ToList())
                {
                    _createFailures.Remove(gone);
                }
            }

            foreach (var plan in plans)
            {
                if (TunnelFor(snapshot, plan) != null)
                {
                    continue;
                }

                CreateFailure? previous;
                lock (_sync)
                {
                    previous = _createFailures.GetValueOrDefault(plan.Key);
                }

                if (previous != null && now - previous.At < CreateRetryDelay)
                {
                    continue;
                }

                string problem;
                var endsCheck = false;
                try
                {
                    using var timeout = new CancellationTokenSource(CreateTimeout);
                    var id = await _api.CreateTunnelAsync(secret, plan, timeout.Token).ConfigureAwait(false);
                    InvalidateSnapshot();
                    lock (_sync)
                    {
                        _createFailures.Remove(plan.Key);
                    }

                    _log.Info($"Created playit tunnel {id} ({plan.TunnelType ?? plan.PortType.Label()}) for {plan.ServerName} port {plan.LocalPort}.");
                    continue;
                }
                catch (PlayitApiException error) when (error.IsAgentKeyRejected)
                {
                    HandleSecretRejected(secret);
                    return;
                }
                catch (PlayitApiException error)
                {
                    problem = DescribeCreateError(error);
                    endsCheck = error.Kind != PlayitApiErrorKind.Fail;
                }
                catch (OperationCanceledException)
                {
                    problem = "playit.gg didn't answer in time.";
                    endsCheck = true;
                }

                lock (_sync)
                {
                    _createFailures[plan.Key] = new CreateFailure(problem, now);
                }

                if (previous?.Message != problem)
                {
                    _log.Warning($"Could not create a playit tunnel for {plan.ServerName} port {plan.LocalPort}: {problem}");
                }

                if (endsCheck)
                {
                    return;
                }
            }
        }

        private sealed record CreateFailure(string Message, DateTime At);

        /// <summary>Starts moving each tunnel whose local port isn't the one AMP gives its game, as the remapper allows.</summary>
        private void StartPortUpdates(string secret, IReadOnlyList<TunnelPlan> plans, AgentSnapshot snapshot)
        {
            var now = DateTime.UtcNow;
            foreach (var plan in plans)
            {
                var tunnel = TunnelFor(snapshot, plan);
                if (tunnel?.LocalPort is int port && port != plan.LocalPort && _remapper.TryBegin(tunnel.Id, plan.LocalPort, now))
                {
                    _ = Task.Run(() => MovePortAsync(secret, tunnel, plan));
                }
            }
        }

        /// <summary>Points the tunnel at the plan's port. Returns why that failed, or null.</summary>
        private async Task<string?> MovePortAsync(string secret, PlayitTunnel tunnel, TunnelPlan plan)
        {
            string? problem = null;
            try
            {
                using var timeout = new CancellationTokenSource(PortUpdateTimeout);
                await _api.SetTunnelConfigAsync(secret, tunnel.Id, tunnel.Config.WithLocalPort(plan.LocalPort), timeout.Token).ConfigureAwait(false);
                InvalidateSnapshot();
                _log.Info($"Moved playit tunnel {tunnel.Id} for {plan.ServerName} from port {tunnel.LocalPort} to {plan.LocalPort}.");
            }
            catch (PlayitApiException error) when (error.IsAgentKeyRejected)
            {
                HandleSecretRejected(secret);
                problem = SecretRejectedMessage;
            }
            catch (PlayitApiException error)
            {
                problem = error.Kind == PlayitApiErrorKind.Fail ? $"playit.gg refused the change: {error.Code}" : DescribeCreateError(error);
            }
            catch (OperationCanceledException)
            {
                problem = "playit.gg didn't answer in time.";
            }
            catch (Exception error)
            {
                _log.Error($"Moving playit tunnel {tunnel.Id} to port {plan.LocalPort} failed: {error}");
                problem = error.Message;
            }

            _remapper.Finish(tunnel.Id, problem, DateTime.UtcNow);
            if (problem != null)
            {
                _log.Warning($"Could not move playit tunnel {tunnel.Id} for {plan.ServerName} to port {plan.LocalPort}: {problem}");
            }

            return problem;
        }

        private const string SecretRejectedMessage =
            "playit.gg no longer accepts this agent's secret. This happens when the agent is deleted on playit.gg. Connect again to set up a new agent.";

        /// <summary>Writes the tunnel's NetherNet token, and for a standalone Geyser its Java target, into config.yml.</summary>
        private async Task<ActionView> SetUpGeyserAsync(string secret, TunnelPlan plan, JavaTarget? java)
        {
            /* fresh, since the token of a tunnel created moments ago isn't in the cached snapshot */
            var snapshot = await GetSnapshotAsync(secret, fresh: true).ConfigureAwait(false);
            var tunnel = TunnelFor(snapshot, plan);
            if (tunnel == null)
            {
                return ActionView.Failure("This Geyser has no tunnel yet.");
            }

            var token = tunnel.NetherNetToken;
            if (token == null)
            {
                return ActionView.Failure("playit.gg didn't return the tunnel's NetherNet token.");
            }

            if (!plan.Geyser!.Exists)
            {
                return ActionView.Failure($"Start {plan.ServerName} once so Geyser creates its config, then try again.");
            }

            try
            {
                plan.Geyser.SetUpFor(token, java);
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException or ArgumentException)
            {
                return ActionView.Failure($"Could not update {plan.Geyser!.Path}: {error.Message}");
            }

            _log.Info($"Pointed Geyser in {plan.ServerName} at playit tunnel {tunnel.Id}.");
            return new ActionView { Ok = true, Restart = new RestartView(plan.Key, plan.ServerName, _restarter.IsRunning(plan.InstanceId)) };
        }

        private void WaitForApproval(PendingLink link)
        {
            var work = BeginWork(ConnectionPhase.WaitingForApproval, null, link);
            _ = Task.Run(() => RunLinkAsync(link, work));
        }

        private async Task RunLinkAsync(PendingLink link, Work work)
        {
            LinkStatus status;
            try
            {
                status = await link.WaitAsync(_api, _linkPollInterval, work.Cancel.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (PlayitApiException error) when (error is { Kind: PlayitApiErrorKind.Fail, Code: "AgentNotFound" })
            {
                EndLink(work, "playit.gg did not find this agent. Get a new link code to connect again.");
                return;
            }
            catch (Exception error)
            {
                _log.Error($"Waiting for approval on playit.gg failed: {error}");
                FinishWork(work, ConnectionPhase.Failed, $"Connecting failed: {error.Message}");
                return;
            }

            switch (status)
            {
                case LinkStatus.Rejected:
                    EndLink(work, "The connection was rejected on playit.gg.");
                    return;
                case LinkStatus.Expired:
                    EndLink(work, "The connection was not approved within 24 hours. Get a new link code to connect again.");
                    return;
            }

            if (!IsCurrent(work))
            {
                return;
            }

            try
            {
                File.Delete(_paths.PendingLinkFile);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                FinishWork(work, ConnectionPhase.Failed, $"Could not delete {_paths.PendingLinkFile}: {error.Message}");
                return;
            }

            _log.Info("Connected to playit.gg.");
            var secret = link.Secret;
            lock (_sync)
            {
                if (!ReferenceEquals(_work, work))
                {
                    return;
                }

                _link = null;
                _secret = secret;
                _phase = ConnectionPhase.StartingAgent;
            }

            await StartAgentAsync(secret, work).ConfigureAwait(false);
        }

        private async Task StartAgentAsync(string secret, Work work)
        {
            string executable;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(work.Cancel.Token);
                timeout.CancelAfter(DownloadTimeout);
                _downloadingAgent = _endpoints.PlayitdPath == null && !await _release!.IsInstalledAsync(_paths.AgentDirectory, timeout.Token).ConfigureAwait(false);
                executable = _endpoints.PlayitdPath ?? await _release!.InstallAsync(_paths.AgentDirectory, _http, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (work.Cancel.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                _log.Error($"Could not install playitd {AgentRelease.Version}: {error.Message}");
                FinishWork(work, ConnectionPhase.Failed, $"Could not download playitd {AgentRelease.Version} from GitHub: {error.Message}");
                return;
            }
            finally
            {
                _downloadingAgent = false;
            }

            if (!IsCurrent(work))
            {
                return;
            }

            _agent.Start(executable);
            if (!FinishWork(work, ConnectionPhase.Connected, null))
            {
                /* newer work, such as a new link, replaced this start */
                _agent.Stop();
                return;
            }

            await CheckTunnelsAsync(DateTime.UtcNow).ConfigureAwait(false);
        }

        private async Task<AgentSnapshot> GetSnapshotAsync(string secret, bool fresh)
        {
            Task<AgentSnapshot> fetch;
            int version;
            var maxAge = _agent.PushesState ? PushedSnapshotMaxAge : SnapshotMaxAge;
            lock (_sync)
            {
                if (!fresh && _snapshot != null && _time.GetUtcNow().UtcDateTime - _snapshotAt < maxAge)
                {
                    return _snapshot;
                }

                if (fresh || _snapshotFetch == null)
                {
                    _snapshotFetch = Task.Run(() => _api.GetAgentSnapshotAsync(secret, CancellationToken.None));
                }

                fetch = _snapshotFetch;
                version = _snapshotVersion;
            }

            try
            {
                var snapshot = await fetch.ConfigureAwait(false);
                ReportLoadProblem(null);
                _problems.Update("tunnels", snapshot.Tunnels.ToDictionary(t => t.Name == null ? $"Tunnel {t.Id}" : $"Tunnel {t.Name} ({t.Id})", t => t.Problem));
                lock (_sync)
                {
                    if (version == _snapshotVersion && _secret == secret)
                    {
                        _snapshot = snapshot;
                        _snapshotAt = _time.GetUtcNow().UtcDateTime;
                    }
                }

                return snapshot;
            }
            finally
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_snapshotFetch, fetch))
                    {
                        _snapshotFetch = null;
                    }
                }
            }
        }

        private void ReportRowProblems(IReadOnlyList<TunnelRowView> rows)
        {
            var problems = new Dictionary<string, string?>();
            foreach (var row in rows)
            {
                problems[$"{row.ServerName} {row.Label} port {row.PortRange}"] = RowProblem(row);
            }

            _problems.Update("rows", problems);
        }

        /// <summary>The row's warnings as the panel words them. Tunnel problems from playit are logged with the tunnel.</summary>
        private static string? RowProblem(TunnelRowView row)
        {
            var problems = new List<string>();
            if (row.PortMismatch && row.PortUpdate == null)
            {
                problems.Add("Tunnel and game configured port do not match.");
            }

            switch (row.ProxyProtocolMismatch)
            {
                case nameof(ProxyProtocolMismatch.ServerExpectsHeader):
                    problems.Add("proxy-protocol is enabled on this server. Players can not connect until this is enabled on this tunnel.");
                    break;
                case nameof(ProxyProtocolMismatch.TunnelSendsHeader):
                    problems.Add("proxy-protocol is disabled on this server. Players can not connect until this is disabled on this tunnel.");
                    break;
            }

            switch (row.GeyserState)
            {
                case nameof(GeyserState.NotSetUp):
                    problems.Add("Geyser isn't set up for this tunnel.");
                    break;
                case nameof(GeyserState.NotStarted):
                    problems.Add("Start Geyser once to create its config.");
                    break;
                case nameof(GeyserState.Unknown):
                    problems.Add("Geyser's config couldn't be checked.");
                    break;
            }

            switch (row.BedrockState)
            {
                case nameof(BedrockState.NotSetUp):
                    problems.Add($"Instance must be configured to use port {row.PortRange} only.");
                    break;
                case nameof(BedrockState.NoUdpTransportPorts):
                    problems.Add("This instance's AMP template has no NetherNet UDP Transport Ports.");
                    break;
            }

            return problems.Count == 0 ? null : string.Join(" ", problems);
        }

        private void ReportLoadProblem(string? problem)
        {
            _problems.Update("load", new Dictionary<string, string?> { ["playit.gg"] = problem });
        }

        /// <summary>Logs the message the panel shows for an action, so the log holds what the user saw.</summary>
        public ActionView LogResult(string action, ActionView result)
        {
            if (!result.Ok)
            {
                _log.Warning($"{action} failed: {result.Message}");
            }
            else if (result.Message != null)
            {
                _log.Info($"{action}: {result.Message}");
            }

            return result;
        }

        /// <summary>playitd pushed a change to its tunnels or state.</summary>
        private void OnAgentStateChanged()
        {
            InvalidateSnapshot();
            if (Interlocked.Exchange(ref _pushedCheckScheduled, 1) == 1)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                await Task.Delay(PushedChangeDelay).ConfigureAwait(false);
                Volatile.Write(ref _pushedCheckScheduled, 0);
                await CheckTunnelsAsync(DateTime.UtcNow).ConfigureAwait(false);
            });
        }

        private void InvalidateSnapshot()
        {
            lock (_sync)
            {
                _snapshot = null;
                _snapshotFetch = null;
                _snapshotVersion++;
            }
        }

        /// <summary>
        /// A rejected secret stays on disk. If the rejection was a playit outage, the next AMP start recovers.
        /// Otherwise the next link replaces it.
        /// </summary>
        private void HandleSecretRejected(string secret)
        {
            lock (_sync)
            {
                if (_secret != secret)
                {
                    return;
                }
            }

            BeginWork(ConnectionPhase.AgentRemoved, null);
            SetMessage(SecretRejectedMessage);
            _agent.Stop();
            _log.Warning("playit.gg rejected the agent secret. The agent was probably deleted on playit.gg.");
        }

        /// <summary>Cancels in-flight approval waits and downloads, and moves to a new phase.</summary>
        private Work BeginWork(ConnectionPhase phase, string? secret, PendingLink? link = null)
        {
            var work = new Work();
            Work previous;
            lock (_sync)
            {
                previous = _work;
                _work = work;
                _phase = phase;
                _message = null;
                _link = link;
                _secret = secret;
                _snapshot = null;
                _snapshotFetch = null;
                _snapshotVersion++;
                _createFailures.Clear();
            }

            previous.Cancel.Cancel();
            return work;
        }

        /// <summary>Applies the outcome of background work unless newer work replaced it. Returns whether it applied.</summary>
        private bool FinishWork(Work work, ConnectionPhase phase, string? message)
        {
            lock (_sync)
            {
                if (!ReferenceEquals(_work, work))
                {
                    return false;
                }

                _phase = phase;
                _message = message;
                if (phase != ConnectionPhase.WaitingForApproval)
                {
                    _link = null;
                }

                return true;
            }
        }

        private bool IsCurrent(Work work)
        {
            lock (_sync)
            {
                return ReferenceEquals(_work, work);
            }
        }

        /// <summary>
        /// Reads the saved agent: its secret, and whether that secret still waits for approval. Returns why that
        /// failed, with the phase set to Failed, or null.
        /// </summary>
        private string? ReadAgent(out string? secret, out PendingLink? link)
        {
            try
            {
                secret = _secretFile.Read();
                link = PendingLink.Read(_paths.PendingLinkFile, secret);
                return null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                secret = null;
                link = null;
                var problem = $"Could not read the saved playit agent: {error.Message}";
                _log.Error(problem);
                SetPhase(ConnectionPhase.Failed, problem);
                return problem;
            }
        }

        /// <summary>Ends a wait for approval that won't be approved. The agent's key is discarded so a new code can be entered.</summary>
        private void EndLink(Work work, string message)
        {
            if (!IsCurrent(work))
            {
                return;
            }

            _log.Info(message);

            /* Failed keeps the key, so Try again reaches this again instead of a new code resuming the old wait */
            var problem = DiscardLink();
            FinishWork(work, problem == null ? ConnectionPhase.NotConnected : ConnectionPhase.Failed, problem ?? message);
        }

        /// <summary>
        /// Deletes the secret before the pending link file. A crash between the two leaves a pending link file
        /// alone, which the next read deletes. Returns why deleting failed, or null.
        /// </summary>
        private string? DiscardLink()
        {
            try
            {
                _secretFile.Delete();
                File.Delete(_paths.PendingLinkFile);
                return null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                var problem = $"Could not delete the saved playit agent: {error.Message}";
                _log.Error(problem);
                return problem;
            }
        }

        /// <summary>The tab polls every few seconds, so a lasting problem is logged when it first appears.</summary>
        private void LogOnce(string message)
        {
            lock (_sync)
            {
                if (message == _lastLogged)
                {
                    return;
                }

                _lastLogged = message;
            }

            _log.Error(message);
        }

        private void SetPhase(ConnectionPhase phase, string? message)
        {
            lock (_sync)
            {
                _phase = phase;
                _message = message;
            }
        }

        private void SetMessage(string message)
        {
            lock (_sync)
            {
                _message = message;
            }
        }

        private TunnelRowView ToView(TunnelPlan plan, PlayitTunnel? tunnel, bool serverHasOtherRows, DateTime now)
        {
            var portMismatch = tunnel?.LocalPort is int tunnelPort && tunnelPort != plan.LocalPort;
            string? createProblem;
            lock (_sync)
            {
                createProblem = tunnel == null ? _createFailures.GetValueOrDefault(plan.Key)?.Message : null;
            }

            return new TunnelRowView
            {
                Key = plan.Key,
                ServerName = plan.ServerName,
                AppName = plan.AppName,
                Label = plan.Label,
                ShowsDetail = serverHasOtherRows || plan.TunnelType == null,
                IsGameTunnel = plan.TunnelType != null,
                Protocol = plan.PortType.Label(),
                PortRange = plan.PortCount > 1
                    ? $"{plan.LocalPort.ToString(CultureInfo.InvariantCulture)}-{plan.LastLocalPort.ToString(CultureInfo.InvariantCulture)}"
                    : plan.LocalPort.ToString(CultureInfo.InvariantCulture),
                BedrockState = plan.BedrockState?.ToString(),
                IsGeyser = plan.Geyser != null,
                ProxyProtocolMismatch = ProxyProtocolMismatchOf(plan, tunnel)?.ToString(),
                GeyserState = plan.Geyser != null && tunnel != null ? GeyserStateOf(plan.Geyser, tunnel).ToString() : null,
                TunnelId = tunnel?.Id,
                TunnelName = tunnel?.Name,
                Address = tunnel?.Address,
                TunnelProblem = tunnel?.Problem ?? createProblem,
                UpgradeUrl = tunnel?.PremiumFixesProblem == true ? _endpoints.UpgradeUrl : null,
                ConfigureUrl = tunnel == null ? null : _endpoints.TunnelUrl(tunnel.Id),
                ApproveUrl = tunnel?.WaitsForApproval == true ? _endpoints.ApproveTunnelUrl(tunnel.Id) : null,
                PortMismatch = portMismatch,
                PortUpdate = portMismatch ? _remapper.StatusOf(tunnel!.Id, plan.LocalPort, now) : null,
            };
        }

        private static ProxyProtocolMismatch? ProxyProtocolMismatchOf(TunnelPlan plan, PlayitTunnel? tunnel)
        {
            return (plan.ProxyProtocol, tunnel?.Config.SendsProxyProtocol) switch
            {
                (true, false) => ProxyProtocolMismatch.ServerExpectsHeader,
                (false, true) => ProxyProtocolMismatch.TunnelSendsHeader,
                _ => null,
            };
        }

        private GeyserState GeyserStateOf(GeyserConfig geyser, PlayitTunnel tunnel)
        {
            if (!geyser.Exists)
            {
                return GeyserState.NotStarted;
            }

            if (tunnel.NetherNetToken == null)
            {
                return GeyserState.Unknown;
            }

            try
            {
                return geyser.IsSetUpFor(tunnel.NetherNetToken) ? GeyserState.SetUp : GeyserState.NotSetUp;
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException)
            {
                return GeyserState.Unknown;
            }
        }

        private static string DescribeCreateError(PlayitApiException error)
        {
            return error.Kind != PlayitApiErrorKind.Fail
                ? error.Describe()
                : error.Code switch
                {
                    "RequiresPlayitPremium" => "playit.gg requires Premium for TCP tunnels other than Minecraft Java and Terraria.",
                    "RequiresVerifiedAccount" => "Verify your playit.gg email address to create tunnels for this game.",
                    "AgentVersionTooOld" => "playitd has not registered with playit.gg yet.",
                    "AccountTunnelLimitReached" => "Your playit.gg account has reached its tunnel limit.",
                    "AccountUnassignedTunnelLimitReached" => "Your playit.gg account has too many tunnels waiting for an address. Approve or delete one on playit.gg.",
                    "EndpointNotAllowedForLinkedAgent" => "playit.gg does not let this agent choose the tunnel's public address.",
                    "TunnelTypeBlockedOnRegion" => "playit.gg does not allow this tunnel type in the global region.",
                    "InvalidPortCount" => "playit.gg does not accept a tunnel with this many ports.",
                    "AccountHasFlaggedTunnel" => "Your playit.gg account has a flagged tunnel. Resolve it on playit.gg first.",
                    _ => $"playit.gg refused the tunnel: {error.Code}",
                };
        }

        /// <summary>Background work for one connect attempt. Replacing it cancels the old attempt.</summary>
        private sealed class Work
        {
            public CancellationTokenSource Cancel { get; } = new();
        }
    }
}
