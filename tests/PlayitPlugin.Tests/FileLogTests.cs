using System;
using System.IO;
using System.Linq;
using PlayitPlugin.Core;
using Xunit;

namespace PlayitPlugin.Tests
{
    public sealed class FileLogTests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "playit-log-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }

        [Fact]
        public void KeepsTheNewestLinesWithinTwiceItsLimit()
        {
            var path = Path.Combine(_directory, "logs", "plugin.log");
            var log = new FileLog(new SilentLog(), path, maxBytes: 200);

            /* each line is about 60 bytes, so the file starts over every few lines */
            for (var i = 0; i < 20; i++)
            {
                log.Info($"Moved playit tunnel for Survival to port {25500 + i}.");
            }

            Assert.True(new FileInfo(path).Length < 300);
            Assert.True(File.Exists(path + ".1"));
            Assert.EndsWith("Moved playit tunnel for Survival to port 25519." + Environment.NewLine, File.ReadAllText(path));

            /* a tail starts at a whole line */
            var tail = FileLog.Tail(path, 100);
            Assert.StartsWith(DateTimeOffset.Now.Year.ToString(), tail);
            Assert.Single(tail.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries), line => line.EndsWith("25519.", StringComparison.Ordinal));

            /* no log yet is an empty view, not an error */
            Assert.Equal("", FileLog.Tail(Path.Combine(_directory, "missing.log"), 100));
        }

        private sealed class SilentLog : IPluginLog
        {
            public void Info(string message) { }

            public void Warning(string message) { }

            public void Error(string message) { }
        }
    }
}
