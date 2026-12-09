using System;
using System.IO;
using System.Text;

namespace PlayitPlugin.Core
{
    /// <summary>
    /// Copies each line to a file in the plugin's folder, so the tab can show what the plugin did, such as tunnel
    /// ports it moved. At <see cref="DefaultMaxBytes"/> the file is renamed to .1 and a new one starts, so the two
    /// never hold more than twice that.
    /// </summary>
    public sealed class FileLog : IPluginLog
    {
        public const long DefaultMaxBytes = 1024 * 1024;

        private readonly IPluginLog _inner;
        private readonly string _path;
        private readonly long _maxBytes;
        private readonly object _sync = new();

        public FileLog(IPluginLog inner, string path, long maxBytes = DefaultMaxBytes)
        {
            _inner = inner;
            _path = path;
            _maxBytes = maxBytes;
        }

        public void Info(string message)
        {
            Write("INFO", message);
            _inner.Info(message);
        }

        public void Warning(string message)
        {
            Write("WARN", message);
            _inner.Warning(message);
        }

        public void Error(string message)
        {
            Write("ERROR", message);
            _inner.Error(message);
        }

        /// <summary>The last <paramref name="maxBytes"/> of the log at <paramref name="path"/>, from the start of a line. Empty when there is none.</summary>
        public static string Tail(string path, int maxBytes)
        {
            if (!File.Exists(path))
            {
                return "";
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, stream.Length - maxBytes);
            stream.Seek(start, SeekOrigin.Begin);
            var buffer = new byte[stream.Length - start];
            stream.ReadExactly(buffer);

            var text = Encoding.UTF8.GetString(buffer);
            if (0 < start)
            {
                /* the cut can land inside a line, or inside a character */
                var newline = text.IndexOf('\n');
                text = newline < 0 ? "" : text[(newline + 1)..];
            }

            return text;
        }

        private void Write(string level, string message)
        {
            try
            {
                lock (_sync)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                    var file = new FileInfo(_path);
                    if (file.Exists && _maxBytes <= file.Length)
                    {
                        File.Move(_path, _path + ".1", overwrite: true);
                    }

                    File.AppendAllText(_path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {level} {message}{Environment.NewLine}");
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                /* the AMP log still gets the line */
            }
        }
    }
}
