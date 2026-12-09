using System.Collections.Generic;

namespace PlayitPlugin.Core
{
    /// <summary>
    /// Logs a problem the panel shows when it appears, changes, or clears. The panel polls every few seconds, so
    /// logging on each poll would bury everything else in the log.
    /// </summary>
    public sealed class ProblemLog
    {
        private readonly IPluginLog _log;
        private readonly Dictionary<string, Dictionary<string, string>> _groups = new();
        private readonly object _sync = new();

        public ProblemLog(IPluginLog log)
        {
            _log = log;
        }

        /// <summary>
        /// Replaces the problems of <paramref name="group"/>, keyed by subject. A null problem clears it. A subject
        /// missing from <paramref name="current"/> is forgotten without a line, since it no longer exists.
        /// </summary>
        public void Update(string group, IReadOnlyDictionary<string, string?> current)
        {
            var appeared = new List<string>();
            var cleared = new List<string>();
            lock (_sync)
            {
                var shown = _groups.GetValueOrDefault(group) ?? new Dictionary<string, string>();
                var next = new Dictionary<string, string>();
                foreach (var (subject, problem) in current)
                {
                    var previous = shown.GetValueOrDefault(subject);
                    if (problem != null)
                    {
                        next[subject] = problem;
                        if (problem != previous)
                        {
                            appeared.Add($"{subject}: {problem}");
                        }
                    }
                    else if (previous != null)
                    {
                        cleared.Add($"{subject}: problem cleared");
                    }
                }

                _groups[group] = next;
            }

            appeared.ForEach(_log.Warning);
            cleared.ForEach(_log.Info);
        }
    }
}
