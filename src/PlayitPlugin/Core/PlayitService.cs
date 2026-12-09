using System;
using System.Collections.Concurrent;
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

        /// <summary>A claim link is open and waiting for the user to approve it on playit.gg.</summary>
        WaitingForApproval,

        /// <summary>Downloading or starting playitd.</summary>
        StartingAgent,

        Connected,

        /// <summary>The claim or the agent download failed. The message says how.</summary>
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
        /// <summary>Several open tabs share one fetch of the agent's tunnels per this period.</summary>
        private static readonly TimeSpan SnapshotMaxAge = TimeSpan.FromSeconds(5);

        private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(5);

        /// <summary>How often tunnels are compared with AMP's ports while no tab is open.</summary>
        private static readonly TimeSpan PortCheckInterval = TimeSpan.FromMinutes(1);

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
        private readonly ClaimTiming _claimTiming;
        private readonly SecretFile _secretFile;
        private readonly AgentRelease? _release;
        private readonly AgentProcess _agent;
        private readonly ConcurrentDictionary<string, byte> _creating = new();
        private readonly PortRemapper _remapper = new();
        private Timer? _portCheck;
        private int _checkingPorts;

        private readonly object _sync = new();
        private Work _work = new();
        private ConnectionPhase _phase = ConnectionPhase.NotConnected;
        private string? _message;
        private ClaimFlow? _claim;
        private string? _secret;
        private AgentSnapshot? _snapshot;
        private DateTime _snapshotAt;
        private int _snapshotVersion;

        /// <summary>True while starting the agent means downloading playitd first.</summary>
        private volatile bool _downloadingAgent;
        private Task<AgentSnapshot>? _snapshotFetch;
        private string? _lastLogged;
        private readonly ProblemLog _problems;

        public PlayitService(PluginPaths paths, PlayitEndpoints endpoints, HttpClient http, IGamePortSource ports, IInstanceRestarter restarter, IPluginLog log, string pluginVersion, ClaimTiming? claimTiming = null)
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
            _claimTiming = claimTiming ?? ClaimTiming.Default;
            _secretFile = new SecretFile(paths.SecretFile);
            _release = AgentRelease.ForCurrentPlatform();
            _agent = new AgentProcess(paths, endpoints, log, pluginVersion);
        }

        /// <summary>Starts the agent when this install was connected before.</summary>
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

            _portCheck = new Timer(_ => _ = CheckPortsAsync(), null, PortCheckInterval, PortCheckInterval);

            if (!TryReadSecret(out var secret))
            {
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
                return;
            }

            var work = BeginWork(ConnectionPhase.StartingAgent, secret);
            _ = Task.Run(() => StartAgentAsync(secret, work));
        }

        /// <summary>Starts a claim, or retries starting the agent when this install already has a secret.</summary>
        public ActionView Connect()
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

            /* a rejected secret is replaced by a new claim */
            string? secret = null;
            if (phase != ConnectionPhase.AgentRemoved && !TryReadSecret(out secret))
            {
                return ActionView.Failure($"Could not read {_paths.SecretFile}.");
            }

            if (secret != null)
            {
                var work = BeginWork(ConnectionPhase.StartingAgent, secret);
                _ = Task.Run(() => StartAgentAsync(secret, work));
                return ActionView.Success();
            }

            var claim = new ClaimFlow(_api, ClaimFlow.NewCode(), $"playit-amp {_pluginVersion}", _claimTiming);
            var claimWork = BeginWork(ConnectionPhase.WaitingForApproval, null, claim);
            _ = Task.Run(() => RunClaimAsync(claim, claimWork));
            return ActionView.Success();
        }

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
            return ActionView.Success();
        }

        /// <summary>
        /// Stops playitd and keeps it stopped across AMP restarts. The secret stays, so starting it again resumes
        /// the same agent and its tunnels instead of claiming a new one.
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
            ClaimFlow? claim;
            string? secret;
            lock (_sync)
            {
                phase = _phase;
                message = _message;
                claim = _claim;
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

            if (phase == ConnectionPhase.WaitingForApproval && claim?.Problem is string claimProblem)
            {
                message = claimProblem;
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
                ClaimUrl = phase == ConnectionPhase.WaitingForApproval && claim != null ? _endpoints.ClaimUrl(claim.Code) : null,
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

        public async Task<ActionView> CreateTunnelAsync(string planKey, CancellationToken cancel)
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
            if (plan == null)
            {
                return ActionView.Failure("That port is no longer part of an AMP instance.");
            }

            if (!_creating.TryAdd(planKey, 0))
            {
                return ActionView.Failure("This tunnel is already being created.");
            }

            try
            {
                /* fresh, so a tunnel created moments ago by another tab isn't created twice */
                var snapshot = await GetSnapshotAsync(secret, fresh: true).ConfigureAwait(false);
                if (TunnelFor(snapshot, plan) != null)
                {
                    return ActionView.Success("This port already has a tunnel.");
                }

                if (!snapshot.IsSelfManaged)
                {
                    return ActionView.Failure("playit.gg reports this agent is not self-managed, so it can't create tunnels.");
                }

                var id = await _api.CreateTunnelAsync(secret, plan, cancel).ConfigureAwait(false);
                InvalidateSnapshot();
                _log.Info($"Created playit tunnel {id} ({plan.TunnelType ?? plan.PortType.Label()}) for {plan.ServerName} port {plan.LocalPort}.");
                return ActionView.Success();
            }
            catch (PlayitApiException error) when (error.IsAgentKeyRejected)
            {
                HandleSecretRejected(secret);
                return ActionView.Failure(SecretRejectedMessage);
            }
            catch (PlayitApiException error)
            {
                return ActionView.Failure(DescribeCreateError(error));
            }
            finally
            {
                _creating.TryRemove(planKey, out _);
            }
        }

        /// <summary>
        /// Points a Geyser at playit, adding its tunnel first when it has none. A standalone Geyser is also pointed
        /// at the Java instance <paramref name="javaKey"/>, since nothing else tells it where to forward players.
        /// </summary>
        public async Task<ActionView> ConfigureGeyserAsync(string planKey, string? javaKey, CancellationToken cancel)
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
                var snapshot = await GetSnapshotAsync(secret, fresh: true).ConfigureAwait(false);
                if (TunnelFor(snapshot, plan) == null)
                {
                    var created = await CreateTunnelAsync(planKey, cancel).ConfigureAwait(false);
                    if (!created.Ok)
                    {
                        return created;
                    }
                }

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
                return new GeyserSetupView { Key = planKey, InstanceName = "", HasTunnel = false, Settings = [], Problem = "That Geyser is no longer part of an AMP instance." };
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
                HasTunnel = TunnelFor(snapshot, plan) != null,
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
            _portCheck?.Dispose();
            BeginWork(ConnectionPhase.NotConnected, null);
            _agent.Dispose();
        }

        /// <summary>Compares tunnels with AMP's ports when no open tab does, since AMP moves ports from other pages.</summary>
        private async Task CheckPortsAsync()
        {
            if (Interlocked.Exchange(ref _checkingPorts, 1) == 1)
            {
                return;
            }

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
                    StartPortUpdates(secret, TunnelPlanner.Plan(_ports.GetGamePorts()), snapshot);
                }
            }
            catch (PlayitApiException error) when (error.IsAgentKeyRejected)
            {
                /* GetState reports it when a tab opens */
            }
            catch (Exception error)
            {
                LogOnce($"Checking tunnel ports failed: {error.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _checkingPorts, 0);
            }
        }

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
            var token = tunnel?.NetherNetToken;
            if (tunnel == null || token == null)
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

        private async Task RunClaimAsync(ClaimFlow claim, Work work)
        {
            string? secret;
            try
            {
                secret = await claim.RunAsync(work.Cancel.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception error)
            {
                _log.Error($"playit claim failed: {error}");
                FinishWork(work, ConnectionPhase.Failed, $"Connecting failed: {error.Message}");
                return;
            }

            if (secret == null)
            {
                var (phase, message) = claim.Stage switch
                {
                    ClaimStage.Rejected => (ConnectionPhase.NotConnected, "The agent was not approved on playit.gg."),
                    ClaimStage.Expired => (ConnectionPhase.NotConnected, "The claim link expired. Connect again for a new one."),
                    _ => (ConnectionPhase.Failed, claim.Problem ?? "Connecting to playit.gg failed."),
                };
                FinishWork(work, phase, message);
                return;
            }

            if (!IsCurrent(work))
            {
                return;
            }

            try
            {
                _secretFile.Write(secret);
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
            {
                FinishWork(work, ConnectionPhase.Failed, $"Could not save the agent secret to {_paths.SecretFile}: {error.Message}");
                return;
            }

            _log.Info("Connected to playit.gg.");
            lock (_sync)
            {
                if (!ReferenceEquals(_work, work))
                {
                    return;
                }

                _claim = null;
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
                _downloadingAgent = !await _release!.IsInstalledAsync(_paths.AgentDirectory, timeout.Token).ConfigureAwait(false);
                executable = await _release.InstallAsync(_paths.AgentDirectory, _http, timeout.Token).ConfigureAwait(false);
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
                /* newer work, such as a new claim, replaced this start */
                _agent.Stop();
            }
        }

        private async Task<AgentSnapshot> GetSnapshotAsync(string secret, bool fresh)
        {
            Task<AgentSnapshot> fetch;
            int version;
            lock (_sync)
            {
                if (!fresh && _snapshot != null && DateTime.UtcNow - _snapshotAt < SnapshotMaxAge)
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
                        _snapshotAt = DateTime.UtcNow;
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
        /// Otherwise the next claim replaces it.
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

        /// <summary>Cancels in-flight claims and downloads, and moves to a new phase.</summary>
        private Work BeginWork(ConnectionPhase phase, string? secret, ClaimFlow? claim = null)
        {
            var work = new Work();
            Work previous;
            lock (_sync)
            {
                previous = _work;
                _work = work;
                _phase = phase;
                _message = null;
                _claim = claim;
                _secret = secret;
                _snapshot = null;
                _snapshotFetch = null;
                _snapshotVersion++;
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
                    _claim = null;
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

        /// <summary>False, with the phase set to Failed, when the secret file exists but can't be read.</summary>
        private bool TryReadSecret(out string? secret)
        {
            try
            {
                secret = _secretFile.Read();
                return true;
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
            {
                secret = null;
                _log.Error($"Could not read {_paths.SecretFile}: {error.Message}");
                SetPhase(ConnectionPhase.Failed, $"Could not read {_paths.SecretFile}: {error.Message}");
                return false;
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
                TunnelProblem = tunnel?.Problem,
                UpgradeUrl = tunnel?.PremiumFixesProblem == true ? _endpoints.UpgradeUrl : null,
                ConfigureUrl = tunnel == null ? null : _endpoints.TunnelUrl(tunnel.Id),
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
            return error.Kind switch
            {
                PlayitApiErrorKind.Transport => $"Could not reach playit.gg: {error.Code}",
                PlayitApiErrorKind.UnexpectedResponse => $"playit.gg sent a response this plugin doesn't understand: {error.Code}",
                PlayitApiErrorKind.Error => $"playit.gg returned an error ({error.ErrorType}): {error.Code}",
                _ => error.Code switch
                {
                    "RequiresPlayitPremium" => "playit.gg requires Premium for TCP tunnels other than Minecraft Java and Terraria.",
                    "RequiresVerifiedAccount" => "Verify your playit.gg email address to create tunnels for this game.",
                    "AgentVersionTooOld" => "playitd has not registered with playit.gg yet. Try again once the agent shows as running.",
                    "AccountTunnelLimitReached" => "Your playit.gg account has reached its tunnel limit.",
                    "AccountUnassignedTunnelLimitReached" => "Your playit.gg account has too many tunnels waiting for an address. Try again when they have one.",
                    "TunnelTypeBlockedOnRegion" => "playit.gg does not allow this tunnel type in the global region.",
                    "InvalidPortCount" => "playit.gg does not accept a tunnel with this many ports.",
                    "AccountHasFlaggedTunnel" => "Your playit.gg account has a flagged tunnel. Resolve it on playit.gg first.",
                    _ => $"playit.gg refused the tunnel: {error.Code}",
                },
            };
        }

        /// <summary>Background work for one connect attempt. Replacing it cancels the old attempt.</summary>
        private sealed class Work
        {
            public CancellationTokenSource Cancel { get; } = new();
        }
    }
}
