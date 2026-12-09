using System.Collections.Generic;
using PlayitPlugin.Core;
using Xunit;

namespace PlayitPlugin.Tests
{
    public class ProblemLogTests
    {
        [Fact]
        public void LogsEachProblemWhenItAppearsChangesOrClears()
        {
            var log = new RecordingLog();
            var problems = new ProblemLog(log);

            /* appears: logged once, however often the panel polls */
            problems.Update("tunnels", Problems(("Tunnel A", "account over port limit"), ("Tunnel B", null)));
            problems.Update("tunnels", Problems(("Tunnel A", "account over port limit"), ("Tunnel B", null)));
            Assert.Equal(["WARN Tunnel A: account over port limit"], log.Take());

            /* changes */
            problems.Update("tunnels", Problems(("Tunnel A", "Too many agents assigned to account")));
            Assert.Equal(["WARN Tunnel A: Too many agents assigned to account"], log.Take());

            /* another group keeps its own subjects */
            problems.Update("load", Problems(("playit.gg", null)));
            Assert.Empty(log.Take());

            /* clears */
            problems.Update("tunnels", Problems(("Tunnel A", null)));
            problems.Update("tunnels", Problems(("Tunnel A", null)));
            Assert.Equal(["INFO Tunnel A: problem cleared"], log.Take());

            /* a deleted tunnel is forgotten without a line, and logs again if it comes back */
            problems.Update("tunnels", Problems(("Tunnel A", "Disabled on playit.gg")));
            problems.Update("tunnels", Problems());
            problems.Update("tunnels", Problems(("Tunnel A", "Disabled on playit.gg")));
            Assert.Equal(["WARN Tunnel A: Disabled on playit.gg", "WARN Tunnel A: Disabled on playit.gg"], log.Take());
        }

        private static Dictionary<string, string?> Problems(params (string Subject, string? Problem)[] problems)
        {
            var map = new Dictionary<string, string?>();
            foreach (var (subject, problem) in problems)
            {
                map[subject] = problem;
            }

            return map;
        }

        private sealed class RecordingLog : IPluginLog
        {
            private readonly List<string> _lines = [];

            public void Info(string message) => _lines.Add($"INFO {message}");

            public void Warning(string message) => _lines.Add($"WARN {message}");

            public void Error(string message) => _lines.Add($"ERROR {message}");

            public List<string> Take()
            {
                var lines = new List<string>(_lines);
                _lines.Clear();
                return lines;
            }
        }
    }
}
