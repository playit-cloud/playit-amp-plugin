using System;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace PlayitPlugin.Core
{
    /// <summary>
    /// The playitd build the plugin runs, pinned by SHA-256 so a replaced release asset is refused. Updating the
    /// agent means updating <see cref="Version"/> and the hashes, which GitHub lists per asset as "digest".
    /// </summary>
    public sealed record AgentRelease(string AssetName, string Sha256, string FileName)
    {
        public const string Version = "2.1.1";

        /// <summary>Largest playitd download accepted. Release assets are under 10 MB.</summary>
        private const long MaxDownloadBytes = 64 * 1024 * 1024;

        public Uri DownloadUri => new($"https://github.com/playit-cloud/playit-agent/releases/download/v{Version}/{AssetName}");

        /// <summary>The platforms AMP runs on. Null on anything else.</summary>
        public static AgentRelease? ForCurrentPlatform()
        {
            return (OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), RuntimeInformation.OSArchitecture) switch
            {
                (true, _, Architecture.X64) => new("playitd-windows-x86_64-signed.exe", "7b39d362b045b929e93c52a389172bfc0f323c4e0578255854391a9478d0b636", "playitd.exe"),
                (_, true, Architecture.X64) => new("playit-linux-amd64", "b7ec3d5894257881b47b0955f67c5e23961338c934e5fdbbabfe44ad9330eb09", "playitd"),
                (_, true, Architecture.Arm64) => new("playit-linux-aarch64", "99e3ad83e8c84976be530cd16f08edf952319cb4f3a3e84d2a2117e689c6373f", "playitd"),
                _ => null,
            };
        }

        /// <summary>True when a verified playitd is already in place, so starting it needs no download.</summary>
        public async Task<bool> IsInstalledAsync(string agentDirectory, CancellationToken cancel)
        {
            var executable = Path.Combine(agentDirectory, Version, FileName);
            return File.Exists(executable) && await HashFileAsync(executable, cancel).ConfigureAwait(false) == Sha256;
        }

        /// <summary>Returns the path of a verified playitd, downloading it when missing or altered.</summary>
        public async Task<string> InstallAsync(string agentDirectory, HttpClient http, CancellationToken cancel)
        {
            var directory = Path.Combine(agentDirectory, Version);
            var executable = Path.Combine(directory, FileName);
            if (await IsInstalledAsync(agentDirectory, cancel).ConfigureAwait(false))
            {
                return executable;
            }

            Directory.CreateDirectory(directory);
            var temp = executable + ".download";
            try
            {
                using (var response = await http.GetAsync(DownloadUri, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    if (response.Content.Headers.ContentLength > MaxDownloadBytes)
                    {
                        throw new InvalidDataException($"{AssetName} is larger than {MaxDownloadBytes} bytes");
                    }

                    await using var source = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
                    await using var target = new FileStream(temp, FileMode.Create, FileAccess.Write);
                    await CopyCappedAsync(source, target, cancel).ConfigureAwait(false);
                }

                var actual = await HashFileAsync(temp, cancel).ConfigureAwait(false);
                if (actual != Sha256)
                {
                    throw new InvalidDataException($"{AssetName} has SHA-256 {actual}, expected {Sha256}");
                }

                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }

                File.Move(temp, executable, overwrite: true);
                return executable;
            }
            finally
            {
                File.Delete(temp);
            }
        }

        private static async Task CopyCappedAsync(Stream source, Stream target, CancellationToken cancel)
        {
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > MaxDownloadBytes)
                {
                    throw new InvalidDataException($"download is larger than {MaxDownloadBytes} bytes");
                }

                await target.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
            }
        }

        private static async Task<string> HashFileAsync(string path, CancellationToken cancel)
        {
            await using var stream = File.OpenRead(path);
            var hash = await SHA256.HashDataAsync(stream, cancel).ConfigureAwait(false);
            return Convert.ToHexStringLower(hash);
        }
    }
}
