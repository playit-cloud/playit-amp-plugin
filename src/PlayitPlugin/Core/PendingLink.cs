using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PlayitPlugin.Core
{
    /// <summary>
    /// An agent submitted with a link code, waiting for the user to approve it on playit.gg. Its key is already in the
    /// secret file. The pending link file marks that key as not approved yet, so an AMP restart resumes waiting
    /// instead of starting playitd with a key playit refuses.
    /// </summary>
    public sealed class PendingLink
    {
        /// <summary>api2 allows 60 status calls per minute for each key.</summary>
        public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(5);

        private const long MaxFileBytes = 4096;

        private string? _problem;

        public PendingLink(Guid agentId, string approvalUrl, string secret)
        {
            AgentId = agentId;
            ApprovalUrl = approvalUrl;
            Secret = secret;
        }

        public Guid AgentId { get; }

        public string ApprovalUrl { get; }

        public string Secret { get; }

        /// <summary>The last error asking playit for the status. Cleared by the next answer.</summary>
        public string? Problem => Volatile.Read(ref _problem);

        /// <summary>
        /// Null when there is no file. A file without a secret beside it is left over from a submit that did not
        /// finish, and is deleted. Throws InvalidDataException for a file the plugin can't read.
        /// </summary>
        public static PendingLink? Read(string path, string? secret)
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return null;
            }

            if (secret == null)
            {
                File.Delete(path);
                return null;
            }

            if (info.Length > MaxFileBytes)
            {
                throw new InvalidDataException($"{path} is larger than {MaxFileBytes} bytes.");
            }

            try
            {
                var saved = PlayitJson.Deserialize<Saved>(File.ReadAllText(path));
                return new PendingLink(saved.AgentId, saved.ApprovalUrl, secret);
            }
            catch (JsonException error)
            {
                throw new InvalidDataException($"{path} is not a pending link: {error.Message}", error);
            }
        }

        /// <summary>Written before the secret, so a crash between the two never leaves an unapproved key that looks approved.</summary>
        public void Write(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, PlayitJson.Write(new Saved(AgentId, ApprovalUrl)));
            File.Move(temp, path, overwrite: true);
        }

        /// <summary>
        /// Asks playit for the status until the user approves or rejects the agent, or the link expires. Network
        /// failures and playit errors are retried. A fail code, such as AgentNotFound, is thrown.
        /// </summary>
        public async Task<LinkStatus> WaitAsync(PlayitApi api, TimeSpan interval, CancellationToken cancel)
        {
            while (true)
            {
                try
                {
                    var status = await api.GetLinkStatusAsync(Secret, cancel).ConfigureAwait(false);
                    Volatile.Write(ref _problem, null);
                    if (status != LinkStatus.Pending)
                    {
                        return status;
                    }
                }
                catch (PlayitApiException error) when (error.Kind != PlayitApiErrorKind.Fail)
                {
                    Volatile.Write(ref _problem, error.Describe());
                }

                await Task.Delay(interval, cancel).ConfigureAwait(false);
            }
        }

        private sealed record Saved(Guid AgentId, string ApprovalUrl);
    }
}
