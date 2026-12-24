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
    ///  Scans a folder (PlayerDB Players, Houses, ForSale, Regrades or Inventory, RaidsDB Raids or Instances, raidstats Players or GuildChat .data) for changed *.dat files and pushes them to an API endpoint in batches.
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

        // If set, the only files synced, and always all of them in one upload: the server takes none without the others.
        private readonly IReadOnlyList<string>? _together;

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

        public DatUploader(Action<string> log, IEnumerable<string>? ignoredFiles = null, IReadOnlyList<string>? together = null)
        {
            _log = log;
            _together = together;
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
            if (_together != null)
            {
                return await SyncTogetherAsync(_together, folder, url, credentials, syncedFiles, ct);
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
        ///  Uploads the files <paramref name="names"/> as one request, in that order, when any of them has changed. Does
        ///  nothing until all of them are there and whole. A set the server rejects is skipped until one of its files changes.
        /// </summary>
        private async Task<SyncResult> SyncTogetherAsync(IReadOnlyList<string> names, string folder, string url, ApiCredentials credentials,
            Dictionary<string, SyncRecord> syncedFiles, CancellationToken ct)
        {
            var files = new List<PendingFile>();
            try
            {
                var infos = names.Select(name => new FileInfo(Path.Combine(folder, name))).ToList();
                if (infos.Any(info => !info.Exists)
                    || infos.All(info => syncedFiles.TryGetValue(info.Name, out var rec) && rec.Size == info.Length && rec.LastWriteUtc == info.LastWriteTimeUtc)
                    || infos.All(_rejected.Contains))
                {
                    return new SyncResult(0, false, null);
                }
                foreach (var info in infos)
                {
                    using var fs = FileHelper.OpenShared(info.FullName);
                    var bytes = new byte[fs.Length];
                    await fs.ReadExactlyAsync(bytes, ct);
                    if (!IsWholeTable(bytes))
                    {
                        return new SyncResult(0, false, null);
                    }
                    files.Add(new PendingFile(info.Name, bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)), info.Length, info.LastWriteTimeUtc));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Usually the game mid-write; silently retry next scan.
                return new SyncResult(0, false, null);
            }

            // Touched but not actually changed: remember the new stamps so they're skipped cheaply next time.
            if (files.All(f => syncedFiles.TryGetValue(f.Name, out var rec) && rec.Hash == f.Hash))
            {
                foreach (var f in files)
                {
                    syncedFiles[f.Name].Size = f.Size;
                    syncedFiles[f.Name].LastWriteUtc = f.LastWriteUtc;
                }
                return new SyncResult(0, true, null);
            }

            var known = files.All(f => _rejected.HasContents(f.Name, f.Hash));
            var (outcome, detail) = known ? (PushOutcome.Rejected, "") : await PushAsync(url, credentials, files, ct);
            var all = string.Join(" and ", names);
            switch (outcome)
            {
                case PushOutcome.Success:
                    var now = DateTime.UtcNow;
                    foreach (var f in files)
                    {
                        syncedFiles[f.Name] = new SyncRecord { Hash = f.Hash, Size = f.Size, LastWriteUtc = f.LastWriteUtc, SyncedAtUtc = now };
                        _rejected.Remove(f.Name);
                    }
                    _log($"Uploaded {all} ({files.Sum(f => (long)f.Bytes.Length):N0} bytes)");
                    return new SyncResult(files.Count, true, null);

                case PushOutcome.Rejected:
                    foreach (var f in files)
                    {
                        _rejected.Add(f.Name, f.Size, f.LastWriteUtc, f.Hash);
                    }
                    if (!known)
                    {
                        _log($"Server rejected {all}: {detail} (will retry when either changes)");
                    }
                    return new SyncResult(0, false, null);

                case PushOutcome.Refused:
                    // With nothing else to compare with, a 418 is taken as the credentials': bad files get a 422.
                    return new SyncResult(0, false, $"Server refused the upload ({detail}); check the user ID, API key and PC clock");

                default:
                    return new SyncResult(0, false, detail);
            }
        }

        /// <summary>Whether a file holds a whole Lua table, up to its closing brace: the game may be halfway through writing it.</summary>
        private static bool IsWholeTable(byte[] bytes) => bytes.AsSpan().TrimEnd(" \t\r\n"u8) is [.., (byte)'}'];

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
