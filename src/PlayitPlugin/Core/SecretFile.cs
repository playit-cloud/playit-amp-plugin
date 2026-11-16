using System;
using System.IO;
using System.Text.RegularExpressions;

namespace PlayitPlugin.Core
{
    /// <summary>
    /// The agent secret in playitd's format, <c>secret_key = "hex"</c>. The secret can create and delete this
    /// agent's tunnels, so the file is readable by the AMP user only.
    /// </summary>
    public sealed partial class SecretFile
    {
        /// <summary>api2 accepts agent secrets of up to 128 characters.</summary>
        public const int MaxSecretLength = 128;

        private const long MaxFileBytes = 4096;

        private readonly string _path;

        public SecretFile(string path)
        {
            _path = path;
        }

        public static bool IsValidSecret(string? secret)
        {
            return secret is { Length: > 0 and <= MaxSecretLength } && HexPattern().IsMatch(secret);
        }

        /// <summary>Null when there is no file or it doesn't hold a valid secret.</summary>
        public string? Read()
        {
            var info = new FileInfo(_path);
            if (!info.Exists || info.Length > MaxFileBytes)
            {
                return null;
            }

            var match = SecretLinePattern().Match(File.ReadAllText(_path));
            var secret = match.Success ? match.Groups[1].Value : null;
            return IsValidSecret(secret) ? secret : null;
        }

        public void Write(string secret)
        {
            if (!IsValidSecret(secret))
            {
                throw new ArgumentException("not a playit agent secret", nameof(secret));
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.Delete(temp);
            using (var stream = OperatingSystem.IsWindows()
                ? new FileStream(temp, FileMode.CreateNew, FileAccess.Write)
                : new FileStream(temp, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                }))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write($"secret_key = \"{secret}\"\n");
            }

            File.Move(temp, _path, overwrite: true);
        }

        public void Delete()
        {
            File.Delete(_path);
        }

        [GeneratedRegex("^[0-9a-fA-F]+$")]
        private static partial Regex HexPattern();

        [GeneratedRegex("^\\s*secret_key\\s*=\\s*\"([^\"]*)\"\\s*$", RegexOptions.Multiline)]
        private static partial Regex SecretLinePattern();
    }
}
