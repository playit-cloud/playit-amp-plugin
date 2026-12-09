using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace PlayitPlugin.Core
{
    /// <param name="Setting">The key path in config.yml, such as bedrock.signaling.mode.</param>
    /// <param name="Current">The value now, or "not set". Tokens show only as "playit token", "set" or "empty".</param>
    /// <param name="Recommended">The value playit needs, or "playit token".</param>
    /// <param name="CurrentIsDescription">True when Current describes the value instead of being it.</param>
    /// <param name="RecommendedIsDescription">True when Recommended describes the value instead of being it.</param>
    public sealed record GeyserSettingState(
        string Setting,
        string Current,
        string Recommended,
        bool IsCorrect,
        bool CurrentIsDescription = false,
        bool RecommendedIsDescription = false);

    /// <summary>The Minecraft Java server Geyser forwards players to, from config.yml's java section.</summary>
    public sealed record JavaTarget(string Address, int Port);

    /// <summary>
    /// A Geyser config.yml. Pointing Geyser at a playit nethernet tunnel sets these bedrock keys, as playit.gg's
    /// tunnel page documents:
    /// <list type="bullet">
    /// <item>transport nethernet.</item>
    /// <item>NXS signaling at nethernet.playit.gg with the tunnel's token, and no STUN discovery.</item>
    /// <item>webrtc-port 0 and clone-remote-port false, where the Geyser version has them.</item>
    /// </list>
    /// A standalone Geyser also gets the address and port of the Java server it forwards to.
    /// Edits are line based, so the rest of the file and its comments stay as they are.
    /// </summary>
    public sealed partial class GeyserConfig
    {
        public const string PlayitEndpoint = "https://nethernet.playit.gg";

        /// <summary>Geyser's port when config.yml doesn't set one.</summary>
        public const int DefaultPort = 19132;

        private const long MaxFileBytes = 1024 * 1024;

        /// <summary>
        /// Where Geyser keeps config.yml, relative to an AMP instance folder:
        /// <list type="bullet">
        /// <item>AMP's Geyser template, which passes the port on Geyser's command line.</item>
        /// <item>The Geyser plugin or mod inside AMP's Minecraft module, which reads the port from config.yml.</item>
        /// </list>
        /// </summary>
        private static readonly (string Path, bool Standalone)[] Locations =
        [
            ("geyser/config.yml", true),
            ("Minecraft/plugins/Geyser-Spigot/config.yml", false),
            ("Minecraft/config/Geyser-Fabric/config.yml", false),
            ("Minecraft/config/Geyser-NeoForge/config.yml", false),
        ];

        private GeyserConfig(string path, bool isStandalone)
        {
            Path = path;
            IsStandalone = isStandalone;
        }

        public string Path { get; }

        /// <summary>True for AMP's Geyser template, where AMP's port setting overrides bedrock.port.</summary>
        public bool IsStandalone { get; }

        /// <param name="instanceDirectory">The AMP instance's folder.</param>
        /// <param name="isGeyserTemplate">
        /// True for instances of AMP's Geyser template. Geyser writes config.yml on its first start, so these are
        /// Geyser before the file exists. Other instances are Geyser only when they have its config.yml.
        /// </param>
        public static GeyserConfig? FindIn(string instanceDirectory, bool isGeyserTemplate)
        {
            foreach (var (relative, standalone) in Locations)
            {
                var path = System.IO.Path.Combine(instanceDirectory, relative);
                if (File.Exists(path) || (standalone && isGeyserTemplate))
                {
                    return new GeyserConfig(path, standalone);
                }
            }

            return null;
        }

        /// <summary>False until Geyser's first start writes config.yml.</summary>
        public bool Exists => File.Exists(Path);

        public static GeyserConfig At(string path, bool isStandalone)
        {
            return new GeyserConfig(path, isStandalone);
        }

        public int BedrockPort()
        {
            var text = Load().Value("bedrock", "port");
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= GamePort.MaxPort
                ? port
                : DefaultPort;
        }

        /// <summary>The Java server config.yml forwards to, or null when it names none.</summary>
        public JavaTarget? Java()
        {
            var yaml = Load();
            var address = yaml.Value("java", "address");
            var port = yaml.Value("java", "port");
            return address != null && int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? new JavaTarget(address, number)
                : null;
        }

        /// <summary>True when Geyser would sign in to playit's signaling server with this tunnel's token.</summary>
        public bool IsSetUpFor(string token)
        {
            return Settings(token).All(s => s.IsCorrect);
        }

        /// <summary>
        /// Each setting playit needs, with its value now. With no token yet, the token is never correct. Token
        /// values are never included, only whether one is set.
        /// </summary>
        public IReadOnlyList<GeyserSettingState> Settings(string? token, JavaTarget? java = null)
        {
            var yaml = Load();
            var states = new List<GeyserSettingState>();
            foreach (var setting in PlayitSettings(token ?? "", java))
            {
                var current = yaml.Value(setting.Path);
                if (setting.OnlyIfPresent && current == null)
                {
                    continue;
                }

                var (shown, described) = setting.IsToken
                    ? (string.IsNullOrEmpty(current) ? "empty" : current == token ? "playit token" : "set", true)
                    : (current ?? "not set", current == null);
                states.Add(new GeyserSettingState(
                    string.Join('.', setting.Path),
                    shown.Length <= 80 ? shown : shown[..80] + "...",
                    setting.IsToken ? "playit token" : setting.Value,
                    setting.IsToken ? token != null && current == token : setting.Matches(current),
                    CurrentIsDescription: described,
                    RecommendedIsDescription: setting.IsToken));
            }

            return states;
        }

        /// <summary>
        /// Points Geyser at the tunnel. The first change saves the original as config.yml.before-playit. Geyser
        /// reads config.yml at startup, so the server must restart to use it.
        /// </summary>
        public void SetUpFor(string token, JavaTarget? java = null)
        {
            if (!TokenPattern().IsMatch(token))
            {
                throw new ArgumentException("not a playit NetherNet token", nameof(token));
            }

            var yaml = Load();
            if (yaml.Value("bedrock") == null)
            {
                throw new InvalidDataException("Geyser's config.yml has no bedrock section");
            }

            if (java != null && yaml.Value("java") == null)
            {
                throw new InvalidDataException("Geyser's config.yml has no java section");
            }

            foreach (var setting in PlayitSettings(token, java))
            {
                if (!setting.OnlyIfPresent || yaml.Value(setting.Path) != null)
                {
                    yaml.Set(setting.IsToken ? $"'{token}'" : setting.Value, setting.Path);
                }
            }

            var backup = Path + ".before-playit";
            if (!File.Exists(backup))
            {
                File.Copy(Path, backup);
            }

            var temp = Path + ".playit-tmp";
            File.WriteAllText(temp, yaml.ToText());
            if (!OperatingSystem.IsWindows())
            {
                /* the file now holds the tunnel token, so it keeps the original's permissions rather than the umask's */
                File.SetUnixFileMode(temp, File.GetUnixFileMode(Path));
            }

            File.Move(temp, Path, overwrite: true);
        }

        private YamlLines Load()
        {
            var info = new FileInfo(Path);
            if (info.Length > MaxFileBytes)
            {
                throw new InvalidDataException($"{Path} is larger than {MaxFileBytes} bytes");
            }

            return new YamlLines(File.ReadAllText(Path));
        }

        private static Setting[] PlayitSettings(string token, JavaTarget? java)
        {
            Setting[] target = java == null
                ? []
                : [new(["java", "address"], java.Address), new(["java", "port"], java.Port.ToString(CultureInfo.InvariantCulture))];
            return
            [
                .. target,
                new(["bedrock", "transport"], "nethernet"),
                new(["bedrock", "signaling", "mode"], "nxs"),
                new(["bedrock", "signaling", "stun-discovery"], "false"),
                new(["bedrock", "signaling", "nxs", "token"], token) { IsToken = true },
                new(["bedrock", "signaling", "nxs", "endpoint"], PlayitEndpoint),

                /* Geyser versions differ in which of these exist, and an unknown key is better left out */
                new(["bedrock", "webrtc-port"], "0") { OnlyIfPresent = true },
                new(["bedrock", "clone-remote-port"], "false") { OnlyIfPresent = true },
            ];
        }

        private sealed record Setting(string[] Path, string Value)
        {
            public bool IsToken { get; init; }

            public bool OnlyIfPresent { get; init; }

            public bool Matches(string? current)
            {
                return string.Equals(current?.TrimEnd('/'), Value, StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>playit tokens look like pnx1.&lt;id&gt;.&lt;secret&gt;. Anything else could break out of the quoted YAML value.</summary>
        [GeneratedRegex("^[A-Za-z0-9._~+/=-]{1,512}$")]
        private static partial Regex TokenPattern();

        /// <summary>The block-style YAML subset Geyser writes: two-space indents, comments on their own lines.</summary>
        private sealed class YamlLines
        {
            private readonly List<string> _lines;
            private readonly string _newline;
            private readonly bool _endsWithNewline;

            public YamlLines(string text)
            {
                _newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                _endsWithNewline = text.EndsWith('\n');
                _lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
                if (_endsWithNewline)
                {
                    _lines.RemoveAt(_lines.Count - 1);
                }
            }

            public string ToText()
            {
                return string.Join(_newline, _lines) + (_endsWithNewline ? _newline : "");
            }

            /// <summary>The scalar at a key path such as bedrock, signaling, mode. Null when any key is missing.</summary>
            public string? Value(params string[] path)
            {
                var start = 0;
                var end = _lines.Count;
                var indent = 0;
                var index = -1;
                foreach (var key in path)
                {
                    index = Find(start, end, indent, key);
                    if (index < 0)
                    {
                        return null;
                    }

                    start = index + 1;
                    end = BlockEnd(index);
                    indent = ChildIndent(index, end);
                }

                return Scalar(_lines[index]);
            }

            /// <summary>Sets the scalar at a key path, adding missing keys at the end of their parent's block.</summary>
            public void Set(string value, params string[] path)
            {
                var step = Step();
                var start = 0;
                var end = _lines.Count;
                var indent = 0;
                var parent = -1;
                for (var depth = 0; depth < path.Length; depth++)
                {
                    var key = path[depth];
                    var index = Find(start, end, indent, key);
                    if (index < 0)
                    {
                        var at = parent < 0 ? _lines.Count : ContentEnd(parent, end);
                        _lines.InsertRange(at, NewKeys(path[depth..], indent, step, value));
                        return;
                    }

                    if (depth == path.Length - 1)
                    {
                        _lines[index] = KeyLine(indent, key, value);
                        return;
                    }

                    /* an inline value such as {} can't take child keys */
                    if (!string.IsNullOrEmpty(Scalar(_lines[index])))
                    {
                        _lines[index] = KeyLine(indent, key);
                    }

                    parent = index;
                    start = index + 1;
                    end = BlockEnd(index);
                    indent = ChildIndent(index, end);
                }
            }

            /// <summary>Lines for keys that don't exist yet, each nested under the one before, with the value on the last.</summary>
            private static List<string> NewKeys(string[] keys, int indent, int step, string value)
            {
                var lines = new List<string>(keys.Length);
                for (var i = 0; i < keys.Length - 1; i++)
                {
                    lines.Add(KeyLine(indent + i * step, keys[i]));
                }

                lines.Add(KeyLine(indent + (keys.Length - 1) * step, keys[^1], value));
                return lines;
            }

            /// <summary>A "key:" line that opens a block, or a "key: value" line.</summary>
            private static string KeyLine(int indent, string key, string? value = null)
            {
                var line = new string(' ', indent) + key + ":";
                return value == null ? line : line + " " + value;
            }

            /// <summary>The file's indent width, taken from its first indented key.</summary>
            private int Step()
            {
                var first = _lines.FirstOrDefault(l => IsContent(l) && Indent(l) > 0);
                return first == null ? 2 : Indent(first);
            }

            private int Find(int start, int end, int indent, string key)
            {
                for (var i = start; i < end; i++)
                {
                    var line = _lines[i];
                    if (IsContent(line) && Indent(line) == indent && line.AsSpan(indent).StartsWith(key + ":", StringComparison.Ordinal))
                    {
                        return i;
                    }
                }

                return -1;
            }

            /// <summary>The line after the last line belonging to the key at index.</summary>
            private int BlockEnd(int index)
            {
                var own = Indent(_lines[index]);
                for (var i = index + 1; i < _lines.Count; i++)
                {
                    if (IsContent(_lines[i]) && Indent(_lines[i]) <= own)
                    {
                        return i;
                    }
                }

                return _lines.Count;
            }

            /// <summary>Moves a block end back over blank lines and over comments that describe the next key.</summary>
            private int ContentEnd(int index, int end)
            {
                var own = Indent(_lines[index]);
                while (end - 1 > index && (string.IsNullOrWhiteSpace(_lines[end - 1]) || (_lines[end - 1].TrimStart().StartsWith('#') && Indent(_lines[end - 1]) <= own)))
                {
                    end--;
                }

                return end;
            }

            private int ChildIndent(int index, int end)
            {
                for (var i = index + 1; i < end; i++)
                {
                    if (IsContent(_lines[i]))
                    {
                        return Indent(_lines[i]);
                    }
                }

                return Indent(_lines[index]) + 2;
            }

            private static string? Scalar(string line)
            {
                var colon = line.IndexOf(':');
                var value = line[(colon + 1)..].Trim();
                if (value.StartsWith('#'))
                {
                    return "";
                }

                if (value.StartsWith('\''))
                {
                    /* in single quotes, '' is an escaped quote */
                    var close = 1;
                    while (close < value.Length && !(value[close] == '\'' && (close + 1 == value.Length || value[close + 1] != '\'')))
                    {
                        close += value[close] == '\'' ? 2 : 1;
                    }

                    return value[1..Math.Min(close, value.Length)].Replace("''", "'", StringComparison.Ordinal);
                }

                if (value.StartsWith('"'))
                {
                    var close = value.IndexOf('"', 1);
                    return close > 0 ? value[1..close] : value[1..];
                }

                var comment = value.IndexOf(" #", StringComparison.Ordinal);
                return (comment >= 0 ? value[..comment] : value).Trim();
            }

            private static bool IsContent(string line)
            {
                var trimmed = line.TrimStart();
                return trimmed.Length > 0 && !trimmed.StartsWith('#');
            }

            private static int Indent(string line)
            {
                return line.Length - line.TrimStart(' ').Length;
            }
        }
    }
}
