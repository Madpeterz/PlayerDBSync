namespace PlayerDBSync
{
    /// <summary>How often the app does each thing while syncing.</summary>
    internal static class Schedule
    {
        public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(30);
        public static readonly TimeSpan ScreenshotCheckInterval = TimeSpan.FromSeconds(2);

        // The addon gives up on a DemoOCR request after 30 s (10 s before PlayerDB 3.3.0) and rewrites its location every
        // 250 ms; checked often, so the request is answered well within that.
        public static readonly TimeSpan DemoOcrCheckInterval = TimeSpan.FromMilliseconds(500);

        // How often each addon folder is synced (each wait a random pick in this range, so the folders don't all check
        // at once), the raid item ignore list downloaded and waiting screenshots uploaded. A sync with nothing changed
        // only reads the files' sizes and dates; it sends nothing.
        public static readonly TimeSpan SyncIntervalMin = TimeSpan.FromSeconds(30);
        public static readonly TimeSpan SyncIntervalMax = TimeSpan.FromSeconds(45);

        // The PlayerDB Houses folder is checked more often, every 8 s, so a house seen in game reaches the site's map soon.
        public static readonly TimeSpan HouseSyncInterval = TimeSpan.FromSeconds(8);

        // The PlayerDB ForSale folder (landforsale.dat, the housing board as last read) every 3 min.
        public static readonly TimeSpan ForSaleSyncInterval = TimeSpan.FromMinutes(3);

        // The raidstats Players folder (raid members' stats) every 45 s.
        public static readonly TimeSpan StatsSyncInterval = TimeSpan.FromSeconds(45);

        // The GuildChat log every 5 s, so chat reaches the site (and its Discord channel) soon after it's said.
        public static readonly TimeSpan ChatSyncInterval = TimeSpan.FromSeconds(5);
        public static readonly TimeSpan IgnoreListInterval = TimeSpan.FromMinutes(15);
        public static readonly TimeSpan UploadInterval = TimeSpan.FromSeconds(30);

        // How often the site is asked which API flags the user has (the site asks for every 10 min or so).
        public static readonly TimeSpan ApiAccessInterval = TimeSpan.FromMinutes(10);

        // How often GitHub is asked for a newer release, while the app runs.
        public static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(6);

        /// <summary>"5 min", "30 s", for the log.</summary>
        public static string Every(TimeSpan interval) =>
            interval.TotalMinutes >= 1 ? $"{interval.TotalMinutes:0.#} min" : $"{interval.TotalSeconds:0} s";

        /// <summary>"30–45 s" for a range (one unit, when both are under a minute), or as <see cref="Every(TimeSpan)"/> for a single interval.</summary>
        public static string Every(TimeSpan min, TimeSpan max) =>
            min == max ? Every(min)
            : max.TotalMinutes < 1 ? $"{min.TotalSeconds:0}–{max.TotalSeconds:0} s"
            : $"{Every(min)} – {Every(max)}";
    }

    /// <summary>
    ///  Something done every <see cref="Interval"/> (or, given a <see cref="MaxInterval"/>, a random wait between the
    ///  two each time) while syncing, shown as a row (<see cref="Label"/>, a bar and a status) whose bar empties until
    ///  it is done again; <see cref="SyncEngine.Tick"/> does it once the bar is empty. The wait can be longer still
    ///  (a backoff); the bar then covers the longer wait.
    /// </summary>
    internal abstract class TimedEvent(string label, TimeSpan interval, TimeSpan? maxInterval = null)
    {
        public string Label { get; } = label;
        public TimeSpan Interval { get; } = interval;
        public TimeSpan MaxInterval { get; } = maxInterval ?? interval;

        /// <summary>The wait before it's next done.</summary>
        public TimeSpan NextWait() => Interval + (MaxInterval - Interval) * Random.Shared.NextDouble();

        /// <summary>"30–45 s", or "15 min" for a fixed interval, for the log and the Info page.</summary>
        public string Every => Schedule.Every(Interval, MaxInterval);

        /// <summary>Whether it's done this sync: <see cref="Available"/> and <see cref="Allowed"/>.</summary>
        public bool Enabled => Available && Allowed;

        /// <summary>Whether it has what it needs this sync (its folder), whatever the user's API flags.</summary>
        public abstract bool Available { get; }

        /// <summary>The API flag it needs (an <see cref="ApiScope"/>), or null for none.</summary>
        public string? Scope { get; init; }

        /// <summary>Whether the user's API flags allow it (<see cref="Scope"/>); true until the server says otherwise.</summary>
        public bool Allowed { get; set; } = true;
        public bool Running { get; set; }

        // Its last run failed; its bar and status turn red, and clicking its row shows FailureDetails.
        public bool Failing => Error != null;

        /// <summary>Why its last run failed, or null while it works.</summary>
        public string? Error { get; private set; }

        /// <summary>Runs failed in a row, and when the first of them failed.</summary>
        public int FailureCount { get; private set; }
        public DateTime FailingSince { get; private set; }

        public void Failed(string error)
        {
            if (FailureCount++ == 0)
            {
                FailingSince = DateTime.Now;
            }
            Error = error;
        }

        public void Succeeded()
        {
            FailureCount = 0;
            Error = null;
        }

        /// <summary>What it does each run, for <see cref="FailureDetails"/>; null if its label says enough.</summary>
        protected virtual string? Doing => null;

        /// <summary>Shown when a failing row is clicked: why it failed, since when, and when it next tries.</summary>
        public string FailureDetails()
        {
            static string When(DateTime t) => t.Date == DateTime.Today ? $"{t:T}" : $"{t:g}";
            var lines = new List<string>();
            if (Doing is { } doing)
            {
                lines.Add(doing);
                lines.Add("");
            }
            lines.Add($"Why: {Error}");
            lines.Add("");
            lines.Add(FailureCount == 1
                ? $"Failed at {When(FailingSince)}."
                : $"Failing since {When(FailingSince)} ({FailureCount} tries in a row).");
            lines.Add($"Next try at {When(DueAt)}.");
            return string.Join(Environment.NewLine, lines);
        }

        /// <summary>When it was last checked, or that it's failing and when it next tries; for the log and tests.</summary>
        public string Status { get; set; } = "";

        /// <summary>When it last ran without failing this sync; null until then.</summary>
        public DateTime? LastChecked { get; set; }

        /// <summary>
        ///  Shown under its bar, and changing as time passes: "Checked 12 s ago", "Failing – retry in 3 min", or
        ///  "Checking…" while its first run this sync is going.
        /// </summary>
        public string StatusAt(DateTime now)
        {
            if (Failing)
            {
                return Running ? "Retrying…" : $"Failing – retry in {Span(DueAt - now)}";
            }
            if (LastChecked is { } checkedAt)
            {
                var ago = now - checkedAt;
                return ago < TimeSpan.FromSeconds(1) ? "Checked just now" : $"Checked {Span(ago)} ago";
            }
            return Running ? "Checking…" : "";
        }

        /// <summary>"12 s", "3 min", "1 h 5 min": whole units, rounded down.</summary>
        internal static string Span(TimeSpan span)
        {
            if (span < TimeSpan.Zero)
            {
                span = TimeSpan.Zero;
            }
            if (span.TotalMinutes < 1)
            {
                return $"{(int)span.TotalSeconds} s";
            }
            if (span.TotalHours < 1)
            {
                return $"{(int)span.TotalMinutes} min";
            }
            return span.Minutes == 0 ? $"{(int)span.TotalHours} h" : $"{(int)span.TotalHours} h {span.Minutes} min";
        }

        // The wait before it is next done: from when it was last done (or sync started) until it's due.
        public DateTime WaitStart { get; private set; }
        public DateTime DueAt { get; private set; }

        public void WaitUntil(DateTime dueAt)
        {
            WaitStart = DateTime.Now;
            DueAt = dueAt;
        }

        /// <summary>
        ///  The bar's fill: 1 when the event was just done, emptying to 0 as it falls due. A bar steps through this at
        ///  whatever resolution it has.
        /// </summary>
        public double Fraction(DateTime now)
        {
            var wait = (DueAt - WaitStart).TotalMilliseconds;
            var left = (DueAt - now).TotalMilliseconds;
            return wait <= 0 ? 0 : Math.Clamp(left / wait, 0, 1);
        }
    }

    /// <summary>
    ///  One addon data folder pushed to one API endpoint on its own schedule, with its own backoff,
    ///  so a failing endpoint doesn't hold up the others. It's checked every <see cref="Schedule.SyncIntervalMin"/> to
    ///  <see cref="Schedule.SyncIntervalMax"/>, unless given an <paramref name="interval"/> of its own.
    ///  Given <paramref name="together"/>, only those files are synced, always as one upload.
    /// </summary>
    internal sealed class SyncJob(string name, Addon addon, string dataFolderName, string endpointPath,
        Dictionary<string, SyncRecord> syncedFiles, Action<string> log, TimeSpan? interval = null, IEnumerable<string>? ignoredFiles = null,
        IReadOnlyList<string>? together = null)
        : TimedEvent(name, interval ?? Schedule.SyncIntervalMin, interval ?? Schedule.SyncIntervalMax)
    {
        public string Name { get; } = name;

        /// <summary>The addon whose folder the data folder is in.</summary>
        public Addon Addon { get; } = addon;
        public string DataFolderName { get; } = dataFolderName;
        public string EndpointPath { get; } = endpointPath;
        public DatUploader Uploader { get; } = new(m => log($"{name}: {m}"), ignoredFiles, together);
        public Dictionary<string, SyncRecord> SyncedFiles { get; } = syncedFiles;

        // Taken when sync starts. An empty Folder means this job is skipped.
        public string Folder { get; set; } = "";
        public string Url { get; set; } = "";
        public override bool Available => Folder.Length > 0;
        protected override string? Doing => $"Uploads changed files from {Folder} to {Url}.";

        // The last error logged, so a repeat isn't logged again.
        public string? LastError { get; set; }
    }

    /// <summary>
    ///  Work repeated while syncing, unless <paramref name="enabled"/> says it's not needed for this sync.
    ///  <paramref name="run"/> returns why it failed, or null. A failure is logged as "Name: failure: why" when the
    ///  reason changes and the next run retries; once it works again, "Name: recovered" is logged.
    /// </summary>
    internal sealed class PeriodicTask(string name, string label, string failure, string recovered, TimeSpan interval,
        Func<bool> enabled, Func<CancellationToken, Task<string?>> run) : TimedEvent(label, interval)
    {
        public string Name { get; } = name;
        public string Failure { get; } = failure;
        public string Recovered { get; } = recovered;
        public override bool Available => enabled();
        public Func<CancellationToken, Task<string?>> Run { get; } = run;

        public string? LastError { get; set; }
    }
}
