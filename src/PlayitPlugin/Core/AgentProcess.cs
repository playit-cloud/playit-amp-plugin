using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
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

    /// <summary>
    /// Runs playitd as a child of AMP and restarts it when it exits. playitd reads its tunnels from playit's API,
    /// so it only needs the secret file.
    /// </summary>
    public sealed class AgentProcess : IDisposable
    {
        private static readonly TimeSpan MinRestartDelay = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan MaxRestartDelay = TimeSpan.FromMinutes(1);

        /// <summary>A run this long resets the restart delay.</summary>
        private static readonly TimeSpan StableRun = TimeSpan.FromMinutes(2);

        private const int OutputLines = 20;
        private const int OutputLineLength = 300;

        private readonly PluginPaths _paths;
        private readonly PlayitEndpoints _endpoints;
        private readonly IPluginLog _log;
        private readonly string _pluginVersion;
        private readonly object _sync = new();
        private readonly Queue<string> _output = new();

        private CancellationTokenSource? _stop;
        private Task? _supervisor;
        private Process? _process;
        private AgentProcessState _state = AgentProcessState.Stopped;
        private string? _lastExit;

        public AgentProcess(PluginPaths paths, PlayitEndpoints endpoints, IPluginLog log, string pluginVersion)
        {
            _paths = paths;
            _endpoints = endpoints;
            _log = log;
            _pluginVersion = pluginVersion;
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
            KillOrphan();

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
            Process? process;
            lock (_sync)
            {
                stop = _stop;
                supervisor = _supervisor;
                process = _process;
                _stop = null;
                _supervisor = null;
            }

            if (stop == null)
            {
                return;
            }

            stop.Cancel();
            TryKill(process);
            try
            {
                supervisor?.Wait(TimeSpan.FromSeconds(5));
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
                Process? process = null;
                try
                {
                    process = Launch(executable);
                    await process.WaitForExitAsync(stop).ConfigureAwait(false);
                    RecordExit($"playitd exited with code {process.ExitCode}");
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                }
                catch (Exception error)
                {
                    RecordExit($"playitd failed to start: {error.Message}");
                }
                finally
                {
                    ClearProcess();
                    TryKill(process);
                    process?.Dispose();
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

        private Process Launch(string executable)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_paths.LogFile)!);
            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = _paths.DataDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("--secret-path");
            start.ArgumentList.Add(_paths.SecretFile);
            start.ArgumentList.Add("--socket-path");
            start.ArgumentList.Add(_paths.SocketPath);
            start.ArgumentList.Add("--log-path");
            start.ArgumentList.Add(_paths.LogFile);
            File.WriteAllText(_paths.VersionOverridesFile, AmpAgentVariant.Released.ToVersionOverrides(_pluginVersion));
            start.ArgumentList.Add("--version-overrides");
            start.ArgumentList.Add(_paths.VersionOverridesFile);
            start.Environment["API_BASE"] = _endpoints.ApiBaseForAgent;

            var process = new Process { StartInfo = start };
            process.OutputDataReceived += (_, line) => AddOutput(line.Data);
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

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            File.WriteAllText(_paths.PidFile, process.Id.ToString(CultureInfo.InvariantCulture));
            lock (_sync)
            {
                _process = process;
                _state = AgentProcessState.Running;
            }

            _log.Info($"Started playitd (pid {process.Id}).");
            return process;
        }

        /// <summary>
        /// AMP can exit without running the plugin's shutdown, such as when it is killed. A playitd left behind
        /// would keep serving the same tunnels next to the new one, so it is stopped before starting another.
        /// </summary>
        private void KillOrphan()
        {
            try
            {
                if (!File.Exists(_paths.PidFile) || !int.TryParse(File.ReadAllText(_paths.PidFile).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
                {
                    return;
                }

                /* the pid survives reboots and may now belong to another program, such as an installed playit service */
                using var orphan = Process.GetProcessById(pid);
                var executable = orphan.MainModule?.FileName;
                var ours = Path.GetFullPath(_paths.AgentDirectory) + Path.DirectorySeparatorChar;
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (executable != null && Path.GetFullPath(executable).StartsWith(ours, comparison))
                {
                    _log.Warning($"Stopping playitd left over from a previous run (pid {pid}).");
                    orphan.Kill(entireProcessTree: true);
                }
            }
            catch (ArgumentException)
            {
                /* no process with that id */
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                _log.Warning($"Could not check for a leftover playitd: {error.Message}");
            }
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

        private void ClearProcess()
        {
            lock (_sync)
            {
                _process = null;
            }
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
