using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PlayitPlugin.Core
{
    public enum AgentProcessState
    {
        Stopped,
        Running,
        Restarting,
    }

    /// <summary>A started playitd: its stdout and stdin, a task that ends with its exit code, and a way to kill it.</summary>
    public sealed record AgentChild(TextReader Output, TextWriter Input, Task<int> Exited, Action Kill);

    /// <summary>
    /// Runs playitd as a child of AMP and restarts it when it exits. playitd reads its tunnels from playit's API,
    /// so it only needs the secret file. It serves its IPC protocol on its stdin and stdout, and exits when its
    /// stdin closes, including when AMP exits without running the plugin's shutdown.
    /// </summary>
    public sealed class AgentProcess : IDisposable
    {
        private static readonly TimeSpan MinRestartDelay = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan MaxRestartDelay = TimeSpan.FromMinutes(1);

        /// <summary>A run this long resets the restart delay.</summary>
        private static readonly TimeSpan StableRun = TimeSpan.FromMinutes(2);

        /// <summary>How long Stop waits for playitd to exit after closing its stdin, before killing it.</summary>
        private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(3);

        private const int OutputLines = 20;
        private const int OutputLineLength = 300;

        private readonly PluginPaths _paths;
        private readonly PlayitEndpoints _endpoints;
        private readonly IPluginLog _log;
        private readonly string _pluginVersion;
        private readonly Action _stateChanged;
        private readonly Func<string, AgentChild> _launch;
        private readonly object _sync = new();
        private readonly Queue<string> _output = new();

        private CancellationTokenSource? _stop;
        private Task? _supervisor;
        private AgentChild? _child;
        private AgentChannel? _channel;
        private AgentProcessState _state = AgentProcessState.Stopped;
        private string? _lastExit;

        /// <param name="stateChanged">Called when playitd reports a change to its tunnels or state.</param>
        /// <param name="launch">Starts playitd from its path. Tests pass a fake playitd.</param>
        public AgentProcess(PluginPaths paths, PlayitEndpoints endpoints, IPluginLog log, string pluginVersion, Action stateChanged, Func<string, AgentChild>? launch = null)
        {
            _paths = paths;
            _endpoints = endpoints;
            _log = log;
            _pluginVersion = pluginVersion;
            _stateChanged = stateChanged;
            _launch = launch ?? Launch;
        }

        public AgentProcessState State
        {
            get
            {
                lock (_sync)
                {
                    return _state;
                }
            }
        }

        /// <summary>True while playitd runs and pushes each change to its state.</summary>
        public bool PushesState
        {
            get
            {
                lock (_sync)
                {
                    return _channel?.IsSubscribed == true;
                }
            }
        }

        /// <summary>How the last run ended, with playitd's final output lines. Null until a run ends.</summary>
        public string? LastExit
        {
            get
            {
                lock (_sync)
                {
                    return _lastExit;
                }
            }
        }

        public void Start(string executable)
        {
            Stop();

            var stop = new CancellationTokenSource();
            lock (_sync)
            {
                _stop = stop;
                _lastExit = null;
                _supervisor = Task.Run(() => SuperviseAsync(executable, stop.Token));
            }
        }

        public void Stop()
        {
            CancellationTokenSource? stop;
            Task? supervisor;
            lock (_sync)
            {
                stop = _stop;
                supervisor = _supervisor;
                _stop = null;
                _supervisor = null;
            }

            if (stop == null || supervisor == null)
            {
                return;
            }

            stop.Cancel();
            AgentChannel? channel;
            lock (_sync)
            {
                channel = _channel;
            }

            channel?.Close();
            try
            {
                if (!supervisor.Wait(StopWait))
                {
                    AgentChild? child;
                    lock (_sync)
                    {
                        child = _child;
                    }

                    child?.Kill();
                    supervisor.Wait(StopWait);
                }
            }
            catch (AggregateException)
            {
                /* the supervisor logs its own failures */
            }

            stop.Dispose();
        }

        public void Dispose()
        {
            Stop();
        }

        private async Task SuperviseAsync(string executable, CancellationToken stop)
        {
            var delay = MinRestartDelay;
            while (!stop.IsCancellationRequested)
            {
                var startedAt = Stopwatch.StartNew();
                AgentChild? child = null;
                try
                {
                    child = _launch(executable);
                    var channel = new AgentChannel(child.Output, child.Input, _log, _stateChanged);
                    lock (_sync)
                    {
                        _child = child;
                        _channel = channel;
                        _state = AgentProcessState.Running;
                    }

                    /* Stop cancelled before it could see this channel to close */
                    if (stop.IsCancellationRequested)
                    {
                        channel.Close();
                    }

                    _ = channel.RunAsync();
                    var code = await child.Exited.ConfigureAwait(false);
                    if (!stop.IsCancellationRequested)
                    {
                        RecordExit($"playitd exited with code {code}");
                    }
                }
                catch (Exception error)
                {
                    RecordExit($"playitd failed to start: {error.Message}");
                }
                finally
                {
                    lock (_sync)
                    {
                        _child = null;
                        _channel = null;
                    }

                    child?.Kill();
                }

                if (stop.IsCancellationRequested)
                {
                    break;
                }

                if (startedAt.Elapsed >= StableRun)
                {
                    delay = MinRestartDelay;
                }

                SetState(AgentProcessState.Restarting);
                try
                {
                    await Task.Delay(delay, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRestartDelay.Ticks));
            }

            SetState(AgentProcessState.Stopped);
        }

        private AgentChild Launch(string executable)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_paths.LogFile)!);

            /* playitd speaks UTF-8. A byte order mark would break the first line it reads. */
            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = _paths.DataDirectory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = utf8,
                StandardOutputEncoding = utf8,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("--secret-path");
            start.ArgumentList.Add(_paths.SecretFile);
            start.ArgumentList.Add("--ipc");
            start.ArgumentList.Add("stdio");
            start.ArgumentList.Add("--log-path");
            start.ArgumentList.Add(_paths.LogFile);
            File.WriteAllText(_paths.VersionOverridesFile, AmpAgentVariant.Released.ToVersionOverrides(_pluginVersion));
            start.ArgumentList.Add("--version-overrides");
            start.ArgumentList.Add(_paths.VersionOverridesFile);
            start.Environment["API_BASE"] = _endpoints.ApiBaseForAgent;

            var process = new Process { StartInfo = start };
            process.ErrorDataReceived += (_, line) => AddOutput(line.Data);
            try
            {
                process.Start();
            }
            catch
            {
                process.Dispose();
                throw;
            }

            process.BeginErrorReadLine();
            _log.Info($"Started playitd (pid {process.Id}).");
            return new AgentChild(process.StandardOutput, process.StandardInput, ExitCodeOf(process), () => TryKill(process));
        }

        private static async Task<int> ExitCodeOf(Process process)
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            var code = process.ExitCode;
            process.Dispose();
            return code;
        }

        private void AddOutput(string? line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            var trimmed = line.Length <= OutputLineLength ? line : line[..OutputLineLength];
            lock (_sync)
            {
                _output.Enqueue(trimmed);
                while (_output.Count > OutputLines)
                {
                    _output.Dequeue();
                }
            }
        }

        private void RecordExit(string summary)
        {
            string message;
            lock (_sync)
            {
                var lastLine = _output.Count > 0 ? _output.ToArray()[^1] : null;
                message = lastLine == null ? summary : $"{summary}: {lastLine}";
                _lastExit = message;
            }

            _log.Warning(message);
        }

        private void SetState(AgentProcessState state)
        {
            lock (_sync)
            {
                _state = state;
            }
        }

        private static void TryKill(Process? process)
        {
            try
            {
                if (process is { HasExited: false })
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                /* already gone */
            }
        }
    }
}
