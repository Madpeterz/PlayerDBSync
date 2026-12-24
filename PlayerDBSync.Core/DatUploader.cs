using System.Net;
using System.Security.Cryptography;

namespace PlayerDBSync
{
    /// <summary>
    ///  Result of one scan. <see cref="StateChanged"/> means sync records were added or updated and should be saved.
    ///  <see cref="Error"/> is set when the scan was cut short by a problem
    ///  that affects every file (server down, auth failure, missing folder), so the caller should back off.
    /// </summary>
    internal readonly record struct SyncResult(int Uploaded, bool StateChanged, string? Error);

    /// <summary>
    ///  Scans a folder (PlayerDB Players, Houses, ForSale, Regrades or Inventory, RaidsDB Raids or Instances, or raidstats Players) for changed *.dat files and pushes them to an API endpoint in batches.
    /// </summary>
    internal sealed class DatUploader
    {
        /// <summary>The most files the server takes in one upload (its VerifiesUploads MAX_FILES).</summary>
        public const int MaxBatchSize = 500;

        // Bookkeeping files the addons keep next to their records.
        private static readonly HashSet<string> IgnoredFiles = new(StringComparer.OrdinalIgnoreCase) { "_count.dat", "_files.dat" };

        /// <summary>True for a bookkeeping file that is never uploaded (or read for its version).</summary>
        public static bool IsIgnored(string path) => IgnoredFiles.Contains(Path.GetFileName(path));

        /// <summary>
        ///  The addons' index of the files they wrote (PlayerDB's datafiles.lua): kept when the data is cleared, as the
        ///  addon only reads it once a session and would otherwise lose track of files it writes meanwhile.
        /// </summary>
        public const string IndexFile = "_files.dat";

        private readonly Action<string> _log;

        // Files in this folder that aren't records, besides the bookkeeping ones: never uploaded.
        private readonly HashSet<string> _ignored;

        // Contents the server rejected as invalid.
        private readonly RejectedFiles _rejected = new();

        // The server answers 418 both for a bad file and for bad credentials/clock. If two files are refused with it
        // on their own before anything this scan was accepted, it's almost certainly the credentials. (A 400, 413 or
        // 422 is about the file itself, e.g. one from an addon older than the server takes, so it doesn't count.)
        private const int SingleRejectsMeaningAuthFailure = 2;
        private bool _anyAcceptedThisScan;
        private readonly List<string> _rejectedThisScan = new();

        private sealed record PendingFile(string Name, byte[] Bytes, string Hash, long Size, DateTime LastWriteUtc);

        // Refused is a 418, which may be the file or the credentials; Rejected is the file for certain.
        private enum PushOutcome { Success, Rejected, Refused, ServerError }

        public DatUploader(Action<string> log, IEnumerable<string>? ignoredFiles = null)
        {
            _log = log;
            _ignored = new HashSet<string>(ignoredFiles ?? [], StringComparer.OrdinalIgnoreCase);
        }

        public void ResetCache() => _rejected.Clear();

        /// <summary>
        ///  Uploads every *.dat file whose contents differ from <paramref name="syncedFiles"/>, recording
        ///  successful uploads there. Files whose size and modified time match their record are skipped
        ///  without being read. Changed files are sent in batches of up to <see cref="MaxBatchSize"/>.
        ///  Stops at the first server-level failure so a dead endpoint costs one request per scan.
        /// </summary>
        public async Task<SyncResult> SyncAsync(string folder, string url, ApiCredentials credentials,
            Dictionary<string, SyncRecord> syncedFiles, CancellationToken ct)
        {
            if (!Directory.Exists(folder))
            {
                return new SyncResult(0, false, $"Folder not found: {folder}");
            }

            int uploaded = 0;
            bool changed = false;
            var pending = new List<PendingFile>();
            _anyAcceptedThisScan = false;
            _rejectedThisScan.Clear();

            foreach (var path in Directory.EnumerateFiles(folder, "*.dat", SearchOption.TopDirectoryOnly))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                if (IgnoredFiles.Contains(name) || _ignored.Contains(name))
                {
                    continue;
                }

                FileInfo info;
                byte[] bytes;
                try
                {
                    info = new FileInfo(path);
                    if (syncedFiles.TryGetValue(name, out var rec) && rec.Size == info.Length && rec.LastWriteUtc == info.LastWriteTimeUtc)
                    {
                        continue;
                    }
                    if (_rejected.Contains(info))
                    {
                        continue;
                    }

                    using (var fs = FileHelper.OpenShared(path))
                    {
                        bytes = new byte[fs.Length];
                        await fs.ReadExactlyAsync(bytes, ct);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Usually the game mid-write; silently retry next scan.
                    continue;
                }

                var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));

                // Touched but not actually changed: remember the new stamp so it's skipped cheaply next time.
                if (syncedFiles.TryGetValue(name, out var existing) && existing.Hash == hash)
                {
                    existing.Size = info.Length;
                    existing.LastWriteUtc = info.LastWriteTimeUtc;
                    changed = true;
                    continue;
                }
                if (_rejected.HasContents(name, hash))
                {
                    _rejected.Add(name, info.Length, info.LastWriteTimeUtc, hash);
                    continue;
                }

                pending.Add(new PendingFile(name, bytes, hash, info.Length, info.LastWriteTimeUtc));
                if (pending.Count == MaxBatchSize)
                {
                    var (count, error) = await UploadAsync(pending, url, credentials, syncedFiles, ct);
                    uploaded += count;
                    changed |= count > 0;
                    if (error != null)
                    {
                        return new SyncResult(uploaded, changed, error);
                    }
                    pending.Clear();
                }
            }

            if (pending.Count > 0)
            {
                var (count, error) = await UploadAsync(pending, url, credentials, syncedFiles, ct);
                uploaded += count;
                changed |= count > 0;
                if (error != null)
                {
                    return new SyncResult(uploaded, changed, error);
                }
            }
            return new SyncResult(uploaded, changed, null);
        }

        /// <summary>
        ///  Uploads <paramref name="files"/> as one request. If the server rejects the batch's data, it is split
        ///  in half and retried, which isolates a bad file (and copes with a too-large request) in a few requests.
        /// </summary>
        /// <returns>Files uploaded, and the server-level error that stopped the upload, if any.</returns>
        private async Task<(int Uploaded, string? Error)> UploadAsync(IReadOnlyList<PendingFile> files, string url,
            ApiCredentials credentials, Dictionary<string, SyncRecord> syncedFiles, CancellationToken ct)
        {
            var (outcome, detail) = await PushAsync(url, credentials, files, ct);
            switch (outcome)
            {
                case PushOutcome.Success:
                    _anyAcceptedThisScan = true;
                    var now = DateTime.UtcNow;
                    foreach (var f in files)
                    {
                        syncedFiles[f.Name] = new SyncRecord { Hash = f.Hash, Size = f.Size, LastWriteUtc = f.LastWriteUtc, SyncedAtUtc = now };
                        _rejected.Remove(f.Name);
                    }
                    _log(files.Count == 1
                        ? $"Uploaded {files[0].Name} ({files[0].Bytes.Length:N0} bytes)"
                        : $"Uploaded {files.Count} files ({files.Sum(f => (long)f.Bytes.Length):N0} bytes)");
                    return (files.Count, null);

                case PushOutcome.Rejected or PushOutcome.Refused when files.Count == 1:
                    var bad = files[0];
                    _rejected.Add(bad.Name, bad.Size, bad.LastWriteUtc, bad.Hash);
                    if (outcome == PushOutcome.Refused)
                    {
                        _rejectedThisScan.Add(bad.Name);
                    }

                    if (!_anyAcceptedThisScan && _rejectedThisScan.Count >= SingleRejectsMeaningAuthFailure)
                    {
                        // Not the files' fault after all: un-mark them so they're retried after backoff.
                        foreach (var name in _rejectedThisScan)
                        {
                            _rejected.Remove(name);
                        }
                        return (0, $"Server refused every upload ({detail}); check the user ID, API key and PC clock");
                    }

                    _log($"Server rejected {bad.Name}: {detail} (will retry when the file changes)");
                    return (0, null);

                case PushOutcome.Rejected or PushOutcome.Refused:
                    int half = files.Count / 2;
                    var first = await UploadAsync(files.Take(half).ToList(), url, credentials, syncedFiles, ct);
                    if (first.Error != null)
                    {
                        return first;
                    }
                    var second = await UploadAsync(files.Skip(half).ToList(), url, credentials, syncedFiles, ct);
                    return (first.Uploaded + second.Uploaded, second.Error);

                default:
                    return (0, detail);
            }
        }

        private static async Task<(PushOutcome, string)> PushAsync(string url, ApiCredentials credentials,
            IReadOnlyList<PendingFile> files, CancellationToken ct)
        {
            var blobs = files.Select(f => Convert.ToBase64String(f.Bytes)).ToArray();

            // A single file keeps the original string form; batches send an array.
            object blobdat = blobs.Length == 1 ? blobs[0] : blobs;

            try
            {
                using var response = await ApiClient.PostAsync(url, credentials, [("blobdat", blobdat)], ct);
                if (response.IsSuccessStatusCode)
                {
                    return (PushOutcome.Success, "");
                }
                var detail = await ApiClient.DescribeAsync(response, ct);

                // Possibly a problem with the submitted data (the server answers 418 for any refusal, bad
                // credentials included; UploadAsync tells those apart). Anything else (404, 429, 5xx) affects every file.
                if ((int)response.StatusCode == 418)
                {
                    return (PushOutcome.Refused, detail);
                }
                var dataProblem = response.StatusCode is HttpStatusCode.BadRequest
                    or HttpStatusCode.RequestEntityTooLarge
                    or HttpStatusCode.UnprocessableEntity;
                return (dataProblem ? PushOutcome.Rejected : PushOutcome.ServerError, detail);
            }
            catch (Exception ex) when (ApiClient.FailureOf(ex, ct) is string failure)
            {
                return (PushOutcome.ServerError, failure);
            }
        }
    }
}
