using System.Security.Cryptography;

namespace PlayerDBSync
{
    /// <summary>What <see cref="SyncEngine.PlanClear"/> found in one data folder.</summary>
    internal sealed record ClearFolder(SyncJob Job, string Path, string[] Files);

    /// <summary>What <see cref="SyncEngine.Clear"/> did.</summary>
    internal sealed record ClearResult(int Cleared, IReadOnlyList<string> Failed, string Summary);

    /// <summary>
    ///  Everything the app does while syncing, with no window of its own: each addon folder pushed to its endpoint on
    ///  its own schedule, the raid item ignore list, the screenshot watchers and their uploads. A window (WinForms or
    ///  Avalonia) fills in the settings, calls <see cref="Start"/> and <see cref="Stop"/>, calls <see cref="Tick"/> a few times a
    ///  second, and shows the <see cref="Scheduled"/> events' progress and what <see cref="Logged"/> says.
    ///  Make it on the window's thread and call it only from there: it continues there after each await, and the
    ///  screenshot threads hand their results back to it through the <see cref="SynchronizationContext"/> it was made in.
    /// </summary>
    internal sealed class SyncEngine : IDisposable
    {
        // Debug logs PlayerDB before 3.3.0 kept in its ForSale folder: not boards, so the site would turn them away.
        private static readonly string[] ForSaleDebugFiles = ["events.dat", "landforsale_rawsample.dat"];

        // The guild the GuildChat log is of, and the log itself: the site takes neither without the other.
        private static readonly string[] ChatFiles = ["logguild.dat", "chatlog.dat"];

        private const string DemoOcrNeedsDemosFolder =
            "Demo OCR: needs the PlayerDB addon's Demos folder; update the addon, run the game with it enabled, then stop and start again";

        private readonly AppSettings _settings;
        private readonly IGameCapture _capture;
        private readonly SynchronizationContext? _ui;
        private bool _disposed;

        private readonly SyncJob _players;
        private readonly SyncJob _activity;
        private readonly SyncJob _houses;
        private readonly SyncJob _forSale;
        private readonly SyncJob _regrades;
        private readonly SyncJob _inventory;
        private readonly SyncJob _raids;
        private readonly SyncJob _instances;
        private readonly SyncJob _stats;
        private readonly SyncJob _chat;
        private CancellationTokenSource? _cts;

        // While RaidsDB is synced: the raid item ignore list, downloaded every IgnoreListInterval, and the raid
        // screenshots waiting in RaidScreenshot.OutputFolder, uploaded every UploadInterval.
        private readonly PeriodicTask _ignoreList;
        private readonly PeriodicTask _imageUploads;
        private readonly RaidImageUploader _imageUploader;

        // Raid screenshots are taken on their own thread, started with the sync and ended by its cancellation.
        private Thread? _screenshotThread;
        // Mirrors the checkbox so the screenshot thread can read it.
        private volatile bool _screenshotsOn;

        // Demo OCR screenshots waiting in DemoOcr.OutputFolder, uploaded every UploadInterval while the PlayerDB Demos folder is synced.
        private readonly PeriodicTask _demoOcrUploads;
        private readonly DemoOcrUploader _demoOcrUploader;
        private string _demosFolder = "";

        // Demo OCR screenshots are taken on their own thread, started with the sync and ended by its cancellation.
        private Thread? _demoOcrThread;
        // Mirror the checkbox and the size dropdown so the Demo OCR thread can read them.
        private volatile bool _demoOcrOn;
        private volatile ScreenSize _demoOcrSize;

        // The user's API flags, asked for when sync starts and every ApiAccessInterval: what they may not use isn't done.
        private readonly PeriodicTask _apiAccess;
        private ApiAccess _access = ApiAccess.Unknown;
        // Mirror the flags the screenshot threads need, so they can read them: a screenshot that can't be uploaded isn't taken.
        private volatile bool _raidsAllowed = true;
        private volatile bool _demoOcrAllowed = true;

        // Snapshot of the server and credentials taken when sync starts, so edits to the boxes don't affect a running sync.
        private string _baseUrl = "";
        private ApiCredentials _credentials;

        /// <summary>
        ///  Something to show in the log. Raised on the window's thread. (The window puts its own time on it.)
        /// </summary>
        public event Action<string>? Logged;

        /// <summary>An event's <see cref="TimedEvent.Status"/> changed.</summary>
        public event Action<TimedEvent>? StatusChanged;

        /// <summary>
        ///  The user's API flags changed what is done (<see cref="TimedEvent.Allowed"/>), so which events are
        ///  <see cref="TimedEvent.Enabled"/> may have too.
        /// </summary>
        public event Action? AccessChanged;

        /// <summary>Files were uploaded, so the addon's version shown may have changed.</summary>
        public event Action? AddonDataChanged;

        public SyncEngine(AppSettings settings, IGameCapture capture, SynchronizationContext? ui = null)
        {
            _settings = settings;
            _capture = capture;
            _ui = ui ?? SynchronizationContext.Current;
            _screenshotsOn = settings.RaidScreenshots;
            _demoOcrOn = settings.DemoOcrScreenshots;
            _demoOcrSize = DemoOcr.SizeFrom(settings.DemoOcrSize);

            _players = new SyncJob("Players", AddonFolders.PlayerDb, AppSettings.PlayersFolder, "/api/players", settings.SyncedFiles, Log) { Scope = ApiScope.Players };
            _activity = new SyncJob("Activity", AddonFolders.PlayerDb, AppSettings.ActivityFolder, "/api/activity", settings.ActivitySyncedFiles, Log) { Scope = ApiScope.Players };
            _houses = new SyncJob("Houses", AddonFolders.PlayerDb, AppSettings.HousesFolder, "/api/houses", settings.HouseSyncedFiles, Log, Schedule.HouseSyncInterval) { Scope = ApiScope.Houses };
            _forSale = new SyncJob("For sale", AddonFolders.PlayerDb, AppSettings.ForSaleFolder, "/api/forsale", settings.ForSaleSyncedFiles, Log, Schedule.ForSaleSyncInterval,
                ForSaleDebugFiles) { Scope = ApiScope.ForSale };
            _regrades = new SyncJob("Regrades", AddonFolders.PlayerDb, AppSettings.RegradesFolder, "/api/regrades", settings.RegradeSyncedFiles, Log) { Scope = ApiScope.Regrades };
            _inventory = new SyncJob("Inventory", AddonFolders.PlayerDb, AppSettings.InventoryFolder, "/api/inventory", settings.InventorySyncedFiles, Log) { Scope = ApiScope.Inventory };
            _raids = new SyncJob("Raids", AddonFolders.RaidsDb, AppSettings.RaidsFolder, "/api/raids", settings.RaidSyncedFiles, Log) { Scope = ApiScope.Raids };
            _instances = new SyncJob("Instances", AddonFolders.RaidsDb, AppSettings.InstancesFolder, "/api/instances", settings.InstanceSyncedFiles, Log) { Scope = ApiScope.Instances };
            _stats = new SyncJob("Stats", AddonFolders.RaidStats, AppSettings.PlayersFolder, "/api/stats", settings.StatsSyncedFiles, Log, Schedule.StatsSyncInterval) { Scope = ApiScope.Stats };
            _chat = new SyncJob("GuildChat", AddonFolders.GuildChat, AppSettings.ChatDataFolder, "/api/guildchat", settings.ChatSyncedFiles, Log, Schedule.ChatSyncInterval,
                together: ChatFiles) { Scope = ApiScope.GuildChat };

            _imageUploader = new RaidImageUploader(m => Log($"Screenshots: {m}"));
            _demoOcrUploader = new DemoOcrUploader(m => Log($"Demo OCR: {m}"));
            _ignoreList = new PeriodicTask("Raids", "Raid ignore list", "couldn't update the item ignore list", "ignore list download working again",
                Schedule.IgnoreListInterval, () => _raids.Available, RefreshIgnoreListAsync) { Scope = ApiScope.Raids };
            _imageUploads = new PeriodicTask("Screenshots", "Screenshots", "couldn't upload", "uploading working again",
                Schedule.UploadInterval, () => _raids.Available,
                async ct => (await _imageUploader.UploadNextAsync(_baseUrl + RaidImageUploader.EndpointPath, _credentials, ct)).Error) { Scope = ApiScope.Raids };
            _demoOcrUploads = new PeriodicTask("Demo OCR", "Demo OCR", "couldn't upload", "uploading working again",
                Schedule.UploadInterval, () => _demosFolder.Length > 0,
                async ct => (await _demoOcrUploader.UploadNextAsync(_baseUrl + DemoOcrUploader.EndpointPath, _credentials, ct)).Error) { Scope = ApiScope.DemoOcr };
            _apiAccess = new PeriodicTask("API access", "API access", "couldn't check the account's API flags", "checking the API flags working again",
                Schedule.ApiAccessInterval, () => true, RefreshAccessAsync);
        }

        public AppSettings Settings => _settings;

        /// <summary>True from <see cref="Start"/> until <see cref="Stop"/>.</summary>
        public bool Syncing => _cts != null;

        public IReadOnlyList<SyncJob> Jobs => [_players, _activity, _houses, _forSale, _regrades, _inventory, _raids, _instances, _stats, _chat];

        public IReadOnlyList<PeriodicTask> Tasks => [_ignoreList, _imageUploads, _demoOcrUploads, _apiAccess];

        /// <summary>The user's API flags as the server last gave them this sync; <see cref="ApiAccess.Unknown"/> until it has.</summary>
        public ApiAccess Access => _access;

        /// <summary>Everything that is done on a schedule, in the order its rows are shown.</summary>
        public IReadOnlyList<TimedEvent> Scheduled => [.. Jobs, .. Tasks];

        /// <summary>True if the RaidsDB addon's Raids folder is being synced (so raid screenshots and the ignore list can work).</summary>
        public bool RaidsEnabled => _raids.Enabled;

        /// <summary>True if the PlayerDB addon's Demos folder is there, so Demo OCR can work.</summary>
        public bool DemoOcrEnabled => _demosFolder.Length > 0;

        // ---- settings ----

        /// <summary>Whether raid screenshots are taken on request; read by the screenshot thread.</summary>
        public bool RaidScreenshots
        {
            get => _screenshotsOn;
            set => _screenshotsOn = value;
        }

        /// <summary>Whether Demo OCR screenshots are taken on request; read by the Demo OCR thread.</summary>
        public bool DemoOcrScreenshots
        {
            get => _demoOcrOn;
            set => _demoOcrOn = value;
        }

        /// <summary>
        ///  The game's screen size Demo OCR screenshots are taken at; one of another size is turned away and the request
        ///  retried. Taken from the next request on, while syncing too. Put in the settings, to be saved with <see cref="SaveSettings"/>.
        /// </summary>
        public ScreenSize DemoOcrSize
        {
            get => _demoOcrSize;
            set
            {
                _demoOcrSize = value;
                _settings.DemoOcrSize = value.ToString();
            }
        }

        /// <summary>Puts the settings as typed in the settings, to be saved with <see cref="SaveSettings"/>.</summary>
        public void Apply(SyncInput input, bool raidScreenshots, bool demoOcrScreenshots)
        {
            _settings.Folder = input.AddonFolder.Trim();
            _settings.RaidFolder = input.RaidFolder.Trim();
            _settings.StatsFolder = input.StatsFolder.Trim();
            _settings.ChatFolder = input.ChatFolder.Trim();
            _settings.Url = input.Url.Trim();
            _settings.UserId = input.UserId.Trim();
            _settings.SetApiKey(input.ApiKey);
            _settings.RaidScreenshots = raidScreenshots;
            _settings.DemoOcrScreenshots = demoOcrScreenshots;
        }

        public void SaveSettings()
        {
            try
            {
                _settings.Save();
            }
            catch (Exception ex)
            {
                Log($"Could not save settings: {ex.Message}");
            }
        }

        /// <summary>Says so in the log if raid screenshots were just switched on while syncing without the RaidsDB addon folder.</summary>
        public void NoteRaidScreenshotsSwitchedOn()
        {
            if (Syncing && !_raids.Available)
            {
                Log("Screenshots: needs the RaidsDB addon folder; stop and set it to use this");
            }
        }

        /// <summary>Says so in the log if Demo OCR was just switched on while syncing without the PlayerDB addon's Demos folder.</summary>
        public void NoteDemoOcrSwitchedOn()
        {
            if (Syncing && _demosFolder.Length == 0)
            {
                Log(DemoOcrNeedsDemosFolder);
            }
        }

        // ---- starting and stopping ----

        /// <summary>
        ///  Checks <paramref name="input"/> and, if it's fine, starts syncing with it: everything is done once now (the
        ///  returned task ends when those first runs have), then <see cref="Tick"/> does each when it's due. If
        ///  something's wrong the problem is returned and nothing starts. The settings are saved.
        /// </summary>
        public (InputProblem? Problem, Task FirstRuns) Start(SyncInput input, bool raidScreenshots, bool demoOcrScreenshots)
        {
            if (Syncing)
            {
                return (null, Task.CompletedTask);
            }
            if (Rebuilding)
            {
                // The Players and Activity folders are about to be rewritten; wait for the rebuild.
                return (new(RebuildRunning, InputField.AddonFolder), Task.CompletedTask);
            }
            if (AddonFolders.Check(input) is { } problem)
            {
                return (problem, Task.CompletedTask);
            }

            var url = AppSettings.NormalizeBaseUrl(input.Url);
            input = input with { Url = url };
            foreach (var job in Jobs)
            {
                var addonFolder = input.FolderOf(job.Addon);
                job.Folder = AddonFolders.DataFolder(addonFolder, job.DataFolderName);
                job.Url = url + job.EndpointPath;
                if (addonFolder.Length > 0 && !job.Available)
                {
                    Log($"{job.Name}: skipped, the {job.Addon.Name} addon has no {job.DataFolderName} folder yet (stop and start again once it has)");
                }
            }
            _demosFolder = AddonFolders.DataFolder(input.AddonFolder.Trim(), AppSettings.DemosFolder);
            _baseUrl = url;
            _credentials = new ApiCredentials(long.Parse(input.UserId.Trim()), input.ApiKey);
            _screenshotsOn = raidScreenshots;
            _demoOcrOn = demoOcrScreenshots;

            Apply(input, raidScreenshots, demoOcrScreenshots);
            SaveSettings();

            _settings.SyncTarget = Retarget(_players, _settings.SyncTarget);
            _settings.ActivitySyncTarget = Retarget(_activity, _settings.ActivitySyncTarget);
            _settings.HouseSyncTarget = Retarget(_houses, _settings.HouseSyncTarget);
            _settings.ForSaleSyncTarget = Retarget(_forSale, _settings.ForSaleSyncTarget);
            _settings.RegradeSyncTarget = Retarget(_regrades, _settings.RegradeSyncTarget);
            _settings.InventorySyncTarget = Retarget(_inventory, _settings.InventorySyncTarget);
            _settings.RaidSyncTarget = Retarget(_raids, _settings.RaidSyncTarget);
            _settings.InstanceSyncTarget = Retarget(_instances, _settings.InstanceSyncTarget);
            _settings.StatsSyncTarget = Retarget(_stats, _settings.StatsSyncTarget);
            _settings.ChatSyncTarget = Retarget(_chat, _settings.ChatSyncTarget);

            // Asked for again first thing (FirstRunsAsync): until then everything is allowed.
            _access = ApiAccess.Unknown;
            _raidsAllowed = true;
            _demoOcrAllowed = true;
            foreach (var ev in Scheduled)
            {
                ev.Allowed = true;
            }

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            foreach (var job in Jobs)
            {
                job.Uploader.ResetCache();
                job.LastError = null;
                if (job.Enabled)
                {
                    Log($"{job.Name}: watching {job.Folder} (checking every {job.Every})");
                }
            }
            foreach (var task in Tasks)
            {
                task.LastError = null;
            }
            // Each is done once now (below); this only holds off Tick until that has started.
            foreach (var ev in Scheduled)
            {
                ev.Succeeded();
                ev.Status = "";
                ev.LastChecked = null;
                ev.WaitUntil(DateTime.Now + ev.NextWait());
            }
            _imageUploader.ResetCache();
            _demoOcrUploader.ResetCache();
            if (_demosFolder.Length > 0)
            {
                Log($"Demo OCR: uploading new screenshots from {DemoOcr.OutputFolder} every {_demoOcrUploads.Every}");
                var demosFolder = _demosFolder;
                _demoOcrThread = StartWatcher(_demoOcrThread, "Demo OCR screenshots", () => WatchDemoOcrRequests(demosFolder, token));
            }
            else if (_demoOcrOn)
            {
                Log(DemoOcrNeedsDemosFolder);
            }
            if (_raids.Enabled)
            {
                Log($"Raids: downloading the item ignore list every {_ignoreList.Every}");
                Log($"Screenshots: uploading new ones from {RaidScreenshot.OutputFolder} every {_imageUploads.Every}, up to {RaidImageUploader.MaxPerUpload} at a time");
                var raidsFolder = _raids.Folder;
                _screenshotThread = StartWatcher(_screenshotThread, "Raid screenshots", () => WatchScreenshotRequests(raidsFolder, token));
            }

            return (null, FirstRunsAsync());
        }

        /// <summary>
        ///  Everything done once when sync starts: the API flags first, so nothing the user may not use is sent (if they
        ///  can't be had, everything is tried and the server turns away what it won't take), then the rest.
        /// </summary>
        private async Task FirstRunsAsync()
        {
            await RunAsync(_apiAccess);
            await Task.WhenAll(Jobs.Select(RunSyncAsync)
                .Append(RunAsync(_ignoreList))
                .Append(StartImageUploadsAsync())
                .Append(RunAsync(_demoOcrUploads)));
        }

        public void Stop()
        {
            if (_cts == null)
            {
                return;
            }
            _cts.Cancel();
            _cts.Dispose();
            _cts = null;
            Log("Stopped");
        }

        /// <summary>The window is closing: whatever is running is told to end. (The settings are the window's to save.)</summary>
        public void Dispose()
        {
            _disposed = true;
            _cts?.Cancel();
        }

        /// <summary>Does whatever is due. Call it every few hundred milliseconds while syncing.</summary>
        public void Tick()
        {
            var now = DateTime.Now;
            foreach (var ev in Scheduled.Where(ev => ev.Enabled))
            {
                if (!ev.Running && now >= ev.DueAt)
                {
                    // Both catch their own errors.
                    _ = ev switch
                    {
                        SyncJob job => RunSyncAsync(job),
                        PeriodicTask task => RunAsync(task),
                        _ => Task.CompletedTask,
                    };
                }
            }
        }

        /// <summary>
        ///  The sync target <paramref name="job"/> will record against. If the folder, endpoint or user changed,
        ///  its records are cleared so everything is pushed again. A skipped job keeps its old records and target.
        /// </summary>
        private string Retarget(SyncJob job, string oldTarget)
        {
            if (!job.Available)
            {
                return oldTarget;
            }
            var target = Target(job.Folder, job.Url, _credentials.UserId);
            if (!string.Equals(oldTarget, target, StringComparison.OrdinalIgnoreCase))
            {
                job.SyncedFiles.Clear();
            }
            return target;
        }

        /// <summary>What a job's sync records are kept for: its folder, its endpoint and the user.</summary>
        private static string Target(string folder, string url, long userId) => $"{folder}|{url}|{userId}";

        // ---- the scheduled work ----

        private async Task RunAsync(PeriodicTask task)
        {
            if (task.Running || _cts == null || !task.Enabled)
            {
                return;
            }

            task.Running = true;
            var ct = _cts.Token;
            string? error;
            try
            {
                error = await task.Run(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            finally
            {
                task.Running = false;
            }

            task.WaitUntil(DateTime.Now + task.NextWait());
            if (error == null)
            {
                task.Succeeded();
                if (task.LastError != null)
                {
                    Log($"{task.Name}: {task.Recovered}");
                }
                task.LastError = null;
                task.LastChecked = DateTime.Now;
                SetStatus(task, $"Last checked {DateTime.Now:T}");
                return;
            }
            task.Failed(error);
            SetStatus(task, $"Failing – next try {task.DueAt:T}");

            // Only log when the error changes; the next run retries.
            error = $"{task.Name}: {task.Failure}: {error} – retrying in {task.Every}";
            if (error != task.LastError)
            {
                Log(error);
                task.LastError = error;
            }
        }

        /// <summary>Downloads the raid item ignore list into the RaidsDB addon folder; returns why it couldn't, if it couldn't.</summary>
        private async Task<string?> RefreshIgnoreListAsync(CancellationToken ct)
        {
            var (items, error) = await RaidIgnoreList.DownloadAsync(_baseUrl + RaidIgnoreList.EndpointPath, _credentials, ct);
            if (items == null)
            {
                return error;
            }
            var addonFolder = Path.GetDirectoryName(_raids.Folder)!;
            if (await Task.Run(() => RaidIgnoreList.Save(addonFolder, items), ct))
            {
                Log($"Raids: saved the item ignore list ({items.Count} items) to {Path.Combine(addonFolder, RaidIgnoreList.FileName)}");
            }
            return null;
        }

        /// <summary>Asks the server for the user's API flags and turns off what they don't have; returns why it couldn't, if it couldn't.</summary>
        private async Task<string?> RefreshAccessAsync(CancellationToken ct)
        {
            var (access, error) = await ApiAccess.DownloadAsync(_baseUrl + ApiAccess.EndpointPath, _credentials, ct);
            if (access == null)
            {
                // The flags it had are kept.
                return error;
            }
            ApplyAccess(access);
            return null;
        }

        /// <summary>
        ///  Turns each event on or off by <paramref name="access"/>, saying so in the log for those that have their folder.
        ///  One turned back on is done straight away.
        /// </summary>
        private void ApplyAccess(ApiAccess access)
        {
            var wasEnabled = _access.Enabled;
            _access = access;
            if (access.Enabled != wasEnabled)
            {
                Log(access.Enabled
                    ? "API access is on again for your account"
                    : $"API access is off for your account, so nothing is uploaded until an admin turns it on {FlagsAreSet}");
            }

            bool changed = false;
            foreach (var ev in Scheduled)
            {
                var allowed = access.Allows(ev.Scope);
                if (allowed == ev.Allowed)
                {
                    continue;
                }
                ev.Allowed = allowed;
                changed = true;
                if (!ev.Available)
                {
                    continue;
                }
                // With API access off, the line above says it for all of them.
                if (access.Enabled)
                {
                    var flag = ApiScope.Label(ev.Scope!);
                    Log(allowed
                        ? $"{ev.Label}: on again, your account now has the {flag} API flag"
                        : $"{ev.Label}: off, your account doesn't have the {flag} API flag {FlagsAreSet}");
                }
                if (allowed)
                {
                    ev.WaitUntil(DateTime.Now);
                }
            }
            _raidsAllowed = access.Allows(ApiScope.Raids);
            _demoOcrAllowed = access.Allows(ApiScope.DemoOcr);
            if (changed)
            {
                AccessChanged?.Invoke();
            }
        }

        private const string FlagsAreSet = "(an admin sets the API flags on the site's Users page)";

        /// <summary>When sync starts: scales down screenshots waiting from before, then uploads the first few.</summary>
        private async Task StartImageUploadsAsync()
        {
            if (_cts == null || !_imageUploads.Enabled)
            {
                return;
            }
            var ct = _cts.Token;
            try
            {
                await _imageUploader.ShrinkWaitingAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Log($"Screenshots: couldn't resize the waiting screenshots: {ex.Message}");
            }
            await RunAsync(_imageUploads);
        }

        private async Task RunSyncAsync(SyncJob job)
        {
            if (job.Running || _cts == null || !job.Enabled)
            {
                return;
            }

            job.Running = true;
            var ct = _cts.Token;
            SetStatus(job, "Checking for changes…");
            try
            {
                var result = await job.Uploader.SyncAsync(job.Folder, job.Url, _credentials, job.SyncedFiles, ct);
                if (result.StateChanged)
                {
                    SaveSettings();
                }
                if (result.Uploaded > 0)
                {
                    // New files may come from an updated addon.
                    AddonDataChanged?.Invoke();
                }

                if (result.Error == null)
                {
                    OnSyncSucceeded(job);
                }
                else
                {
                    OnSyncFailed(job, result.Error);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                OnSyncFailed(job, $"Sync error: {ex.Message}");
            }
            finally
            {
                job.Running = false;
            }
        }

        private void OnSyncSucceeded(SyncJob job)
        {
            if (job.FailureCount > 0)
            {
                Log($"{job.Name}: connection restored");
            }
            job.Succeeded();
            job.LastError = null;
            job.WaitUntil(DateTime.Now + job.NextWait());
            job.LastChecked = DateTime.Now;
            SetStatus(job, $"Last checked {DateTime.Now:T}");
        }

        private void OnSyncFailed(SyncJob job, string error)
        {
            job.Failed(error);

            // A sync's wait (30–45 s, 8 s for houses, 3 min for houses for sale, 45 s for stats or 5 s for guild chat), doubled for each failure in a row, up to 30 min.
            var delay = job.NextWait() * Math.Pow(2, Math.Min(job.FailureCount - 1, 10));
            if (delay > Schedule.MaxBackoff)
            {
                delay = Schedule.MaxBackoff;
            }
            job.WaitUntil(DateTime.Now + delay);

            // Only log when the error changes; repeats just update the status line.
            if (error != job.LastError)
            {
                Log($"{job.Name}: {error} – retrying with backoff");
                job.LastError = error;
            }
            SetStatus(job, $"Failing ({job.FailureCount}x) – next try {job.DueAt:T}");
        }

        private void SetStatus(TimedEvent ev, string status)
        {
            ev.Status = status;
            StatusChanged?.Invoke(ev);
        }

        // ---- screenshots ----

        /// <summary>
        ///  Starts a screenshot thread for this sync, once <paramref name="previous"/> (the last sync's, which may still be
        ///  finishing a screenshot) has had time to end. It runs all the time; it does nothing while its box is unticked.
        /// </summary>
        private static Thread StartWatcher(Thread? previous, string name, ThreadStart watch)
        {
            previous?.Join(TimeSpan.FromSeconds(10));
            var thread = new Thread(watch)
            {
                IsBackground = true,
                Name = name,
            };
            thread.Start();
            return thread;
        }

        /// <summary>
        ///  The screenshot thread: checks for request.sht every <see cref="Schedule.ScreenshotCheckInterval"/> and answers it.
        ///  Capturing, encoding and file work all happen here, never on the window's thread.
        /// </summary>
        private void WatchScreenshotRequests(string raidsFolder, CancellationToken ct)
        {
            var addonFolder = Path.GetDirectoryName(raidsFolder)!;
            // The current request.sht already has its screenshot saved but couldn't be removed yet.
            bool requestAnswered = false;
            string? lastError = null;

            while (WaitForNextCheck(ct))
            {
                if (!_screenshotsOn || !_raidsAllowed)
                {
                    continue;
                }
                if (!RaidScreenshot.HasRequest(raidsFolder))
                {
                    requestAnswered = false;
                    continue;
                }
                if (requestAnswered)
                {
                    // Don't take a second screenshot for the same request; just finish removing it.
                    requestAnswered = !RaidScreenshot.TryRemoveRequest(raidsFolder);
                    continue;
                }

                string error;
                try
                {
                    var request = RaidScreenshot.ReadRequest(raidsFolder);
                    if (request == null)
                    {
                        // Most likely the game is still writing it; read again next check.
                        error = "Screenshot requested but request.sht couldn't be read yet – retrying";
                    }
                    else
                    {
                        var (image, captureError) = _capture.Capture();
                        if (image != null)
                        {
                            using (image)
                            {
                                // The request names the raid; older requests don't, so fall back to current.dat.
                                var name = request.Value.RaidStart ?? RaidScreenshot.RaidStartName(addonFolder);
                                if (name == null)
                                {
                                    LogFromThread("Screenshot: no raid is recording in current.dat, naming it after the current time");
                                    name = RaidScreenshot.FileStamp(DateTime.UtcNow);
                                }
                                var path = RaidScreenshot.NextPath(name, request.Value.Number, request.Value.Reason, request.Value.Seconds);
                                RaidScreenshot.SaveWebp(image, path);
                                LogFromThread($"Screenshot saved: {path}");
                            }
                            lastError = null;
                            requestAnswered = !RaidScreenshot.TryRemoveRequest(raidsFolder);
                            continue;
                        }
                        error = $"Screenshot requested but {captureError} – retrying";
                    }
                }
                catch (Exception ex)
                {
                    error = $"Screenshot error: {ex.Message} – retrying";
                }

                // The request is kept, so this retries every check; only log when the reason changes.
                if (error != lastError)
                {
                    LogFromThread(error);
                    lastError = error;
                }
            }
        }

        /// <summary>
        ///  The Demo OCR thread: checks the PlayerDB addon's Demos\request.dat every <see cref="Schedule.DemoOcrCheckInterval"/>.
        ///  While it says <c>status = true</c> and location.dat is up to date, it captures the game, saves the picture
        ///  named after that location and answers by setting the request to <c>status = false</c>; the upload follows.
        /// </summary>
        private void WatchDemoOcrRequests(string demosFolder, CancellationToken ct)
        {
            // The current request already has its screenshot saved but couldn't be answered yet.
            bool requestAnswered = false;
            string? lastError = null;

            while (WaitForNextCheck(ct, Schedule.DemoOcrCheckInterval))
            {
                if (!_demoOcrOn || !_demoOcrAllowed)
                {
                    continue;
                }
                var requested = DemoOcr.IsRequested(demosFolder);
                if (requested == null)
                {
                    // Most likely the game is writing it; read again next check.
                    continue;
                }
                if (requested == false)
                {
                    requestAnswered = false;
                    lastError = null;
                    continue;
                }
                if (requestAnswered)
                {
                    // Don't take a second screenshot for the same request; just finish answering it.
                    requestAnswered = !DemoOcr.TryMarkDone(demosFolder);
                    continue;
                }

                string error;
                try
                {
                    var location = DemoOcr.ReadLocation(demosFolder, out var upToDate);
                    if (location == null || !upToDate)
                    {
                        error = "Demo OCR requested but location.dat isn't up to date yet – waiting";
                    }
                    else
                    {
                        var (image, captureError) = _capture.Capture();
                        if (image != null)
                        {
                            using (image)
                            {
                                // The location must still be the one the picture was taken at.
                                var after = DemoOcr.ReadLocation(demosFolder, out var stillUpToDate);
                                var size = _demoOcrSize;
                                if (image.Width != size.Width || image.Height != size.Height)
                                {
                                    // Linux takes the whole screen picked under Capture, not the game's window, so
                                    // there it is the screen's size that's wrong: running the game smaller won't help.
                                    error = _capture switch
                                    {
                                        LinuxScreenCapture { LastArea: null } =>
                                            $"Demo OCR requested but Capture is set to the whole desktop (all screens, {image.Width}x{image.Height}), it needs to be one screen of {size} (the Game screen size picked). Under Capture pick the screen the game is on – retrying",
                                        LinuxScreenCapture =>
                                            $"Demo OCR requested but the screen picked under Capture is {image.Width}x{image.Height}, it needs to be {size} (the Game screen size picked). On Linux the whole screen is captured, not the game window, so pick the size the screen is, or a screen of {size} – retrying",
                                        _ => $"Demo OCR requested but the game window is {image.Width}x{image.Height}, it needs to be {size} (the size picked under Screenshots) – retrying",
                                    };
                                }
                                else if (after != location || !stillUpToDate)
                                {
                                    error = "Demo OCR requested but the location changed while taking the screenshot – retrying";
                                }
                                else
                                {
                                    var path = DemoOcr.PathFor(DateTime.UtcNow, location.Value);
                                    DemoOcr.SaveWebp(image, path);
                                    LogFromThread($"Demo OCR: screenshot saved at {location.Value.Sextant}: {path}");
                                    lastError = null;
                                    requestAnswered = !DemoOcr.TryMarkDone(demosFolder);
                                    BeginUploadDemoOcr();
                                    continue;
                                }
                            }
                        }
                        else
                        {
                            error = $"Demo OCR requested but {captureError} – retrying";
                        }
                    }
                }
                catch (Exception ex)
                {
                    error = $"Demo OCR error: {ex.Message} – retrying";
                }

                // The request is kept, so this retries every check; only log when the reason changes.
                if (error != lastError)
                {
                    LogFromThread(error);
                    lastError = error;
                }
            }
        }

        /// <summary>
        ///  Starts an upload from a background thread once the new screenshot has settled
        ///  (<see cref="DemoOcrUploader.SettleTime"/>), so it isn't left waiting for the next tick.
        /// </summary>
        private void BeginUploadDemoOcr() => PostToUi(async () =>
        {
            await Task.Delay(DemoOcrUploader.SettleTime + TimeSpan.FromMilliseconds(250));
            await RunAsync(_demoOcrUploads);
        });

        /// <summary>Waits until the next check; false once the sync has stopped.</summary>
        private static bool WaitForNextCheck(CancellationToken ct, TimeSpan? interval = null)
        {
            try
            {
                return !ct.WaitHandle.WaitOne(interval ?? Schedule.ScreenshotCheckInterval);
            }
            catch (ObjectDisposedException)
            {
                // Stopping cancels and disposes the token source, possibly while a screenshot was being taken.
                return false;
            }
        }

        // ---- clearing the addons' data ----

        /// <summary>
        ///  The *.dat files in each addon data folder that exists (Players, Activity, Houses, ForSale, Regrades, Inventory, Raids, Instances, raidstats' Players and GuildChat's .data), for
        ///  <see cref="Clear"/> to move to the Recycle Bin or Trash; not the addon's file index (<see cref="DatUploader.IndexFile"/>).
        /// </summary>
        public List<ClearFolder> PlanClear(SyncInput input) => Jobs
            .Select(job => (Job: job, Path: AddonFolders.DataFolder(input.FolderOf(job.Addon), job.DataFolderName)))
            .Where(f => f.Path.Length > 0)
            .Select(f => new ClearFolder(f.Job, f.Path, Directory.GetFiles(f.Path, "*.dat", SearchOption.TopDirectoryOnly)
                .Where(path => !string.Equals(Path.GetFileName(path), DatUploader.IndexFile, StringComparison.OrdinalIgnoreCase))
                .ToArray()))
            .ToList();

        /// <summary>
        ///  Moves the planned files to the Recycle Bin (or the Trash), so files saved by an addon version the server
        ///  doesn't take stop failing every sync. Their sync records go too: anything collected from now on is new,
        ///  whatever its file is called.
        /// </summary>
        public ClearResult Clear(IEnumerable<ClearFolder> folders)
        {
            int cleared = 0;
            var failed = new List<string>();
            foreach (var (job, _, files) in folders)
            {
                foreach (var file in files)
                {
                    try
                    {
                        Trash.Move(file);
                        cleared++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
                    {
                        failed.Add($"{Path.GetFileName(file)}: {ex.Message}");
                    }
                }
                job.SyncedFiles.Clear();
                job.Uploader.ResetCache();
            }
            SaveSettings();

            var summary = $"Cleared {Words.Count(cleared, "addon data file")} (moved to the {(OperatingSystem.IsWindows() ? "Recycle Bin" : "Trash")})";
            Log(summary);
            foreach (var failure in failed)
            {
                Log($"Couldn't clear {failure}");
            }
            AddonDataChanged?.Invoke();
            return new ClearResult(cleared, failed, summary);
        }

        // ---- rebuilding the Players and Activity folders ----

        /// <summary>Why sync can't start while <see cref="Rebuilding"/>.</summary>
        public const string RebuildRunning = "Wait for the rebuild of the Players and Activity folders to finish.";

        /// <summary>True while <see cref="PlanRebuildAsync"/> is downloading; sync doesn't start meanwhile.</summary>
        public bool Rebuilding { get; private set; }

        /// <summary>The first thing wrong with the settings for a rebuild: those for syncing, with a PlayerDB addon folder.</summary>
        public static InputProblem? CheckRebuild(SyncInput input) =>
            input.AddonFolder.Trim().Length == 0
                ? new("Select the PlayerDB addon folder to rebuild its Players and Activity folders.", InputField.AddonFolder)
                : AddonFolders.Check(input);

        /// <summary>
        ///  Downloads every player the server knows and when they were last seen, for <see cref="Rebuild"/> to write as the
        ///  PlayerDB addon's Players and Activity folders, and finds the files there now and how many of them have changes not
        ///  uploaded yet. Nothing is changed. Only while not syncing (nor already rebuilding); otherwise, or if the settings are
        ///  wrong or the download fails, the reason is returned.
        /// </summary>
        public async Task<(RebuildPlan? Plan, string? Error)> PlanRebuildAsync(SyncInput input, CancellationToken ct = default)
        {
            if (Syncing)
            {
                return (null, "Stop syncing first.");
            }
            if (Rebuilding)
            {
                return (null, "A rebuild is already running.");
            }
            if (CheckRebuild(input) is { } problem)
            {
                return (null, problem.Message);
            }

            Rebuilding = true;
            try
            {
                var url = AppSettings.NormalizeBaseUrl(input.Url);
                var credentials = new ApiCredentials(long.Parse(input.UserId.Trim()), input.ApiKey);
                // Not asked for without the flag; if the flags can't be had, the download says what's wrong.
                var (access, _) = await ApiAccess.DownloadAsync(url + ApiAccess.EndpointPath, credentials, ct);
                if (access != null && !access.Allows(ApiScope.Rebuild))
                {
                    var why = access.Enabled
                        ? $"Your account doesn't have the Rebuild API flag {FlagsAreSet}."
                        : $"API access is off for your account {FlagsAreSet}.";
                    Log($"Rebuild: {why}");
                    return (null, why);
                }
                Log("Rebuild: downloading every player…");
                var (players, activity, serverVersion, error) = await PlayerRebuild.DownloadAsync(url + PlayerRebuild.EndpointPath, credentials, ct);
                if (players == null || activity == null)
                {
                    Log($"Rebuild: couldn't download the players: {error}");
                    return (null, error);
                }
                Log($"Rebuild: downloaded {Words.Count(players.Count, "player")} and when {Words.Count(activity.Count, "player")} {(activity.Count == 1 ? "was" : "were")} last seen");

                var addonFolder = input.AddonFolder.Trim();
                // Stamped as the installed addon would stamp them; failing that, the version the server takes.
                var version = AddonVersion.Installed(addonFolder) ?? serverVersion
                    ?? AddonVersion.Newest(addonFolder, [AppSettings.PlayersFolder, AppSettings.ActivityFolder]) ?? "unknown";
                var playersFolder = PlanFolder(_players, _settings.SyncTarget, addonFolder, url, credentials, PlayerRebuild.PlayerFiles(players, version));
                var activityFolder = PlanFolder(_activity, _settings.ActivitySyncTarget, addonFolder, url, credentials, PlayerRebuild.ActivityFiles(activity, version));
                return (new RebuildPlan(players.Count, playersFolder.Folder, activityFolder.Folder, version, playersFolder.Unsynced + activityFolder.Unsynced), null);
            }
            finally
            {
                Rebuilding = false;
            }
        }

        /// <summary>
        ///  <paramref name="job"/>'s folder to rebuild with <paramref name="files"/>, the files there now, and how many of them have
        ///  changes not uploaded yet, by its records if they were made for the same target (<paramref name="oldTarget"/>).
        /// </summary>
        private static (RebuildFolder Folder, int Unsynced) PlanFolder(SyncJob job, string oldTarget, string addonFolder, string url,
            ApiCredentials credentials, SortedDictionary<string, string> files)
        {
            var folder = Path.Combine(addonFolder, job.DataFolderName);
            var oldFiles = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.dat", SearchOption.TopDirectoryOnly) : [];
            // As Start would record the job against.
            var target = Target(folder, url + job.EndpointPath, credentials.UserId);
            var records = string.Equals(oldTarget, target, StringComparison.OrdinalIgnoreCase) ? job.SyncedFiles : null;
            int unsynced = oldFiles.Count(f => !DatUploader.IsIgnored(f) && !IsUploaded(f, records));
            return (new RebuildFolder(folder, files, oldFiles, target), unsynced);
        }

        /// <summary>Whether <paramref name="path"/> is as it was last uploaded, by <paramref name="records"/> (none: it isn't).</summary>
        private static bool IsUploaded(string path, Dictionary<string, SyncRecord>? records)
        {
            if (records == null || !records.TryGetValue(Path.GetFileName(path), out var rec))
            {
                return false;
            }
            try
            {
                var info = new FileInfo(path);
                if (rec.Size == info.Length && rec.LastWriteUtc == info.LastWriteTimeUtc)
                {
                    return true;
                }
                using var fs = FileHelper.OpenShared(path);
                return Convert.ToHexStringLower(SHA256.HashData(fs)) == rec.Hash;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>
        ///  Writes the Players and Activity folders afresh from <paramref name="plan"/>: the files in each now are moved to the
        ///  Recycle Bin (or the Trash) first, so they can be restored, then the new ones are written (with _files.dat, and the
        ///  Players folder's _count.dat). The new files are recorded as uploaded, as the server already has them. Not while
        ///  syncing: the addon's folders would change under it.
        /// </summary>
        public RebuildResult Rebuild(RebuildPlan plan)
        {
            if (Syncing)
            {
                return new RebuildResult(0, 0, 0, [], "Not rebuilt: stop syncing first");
            }

            var failed = new List<string>();
            var (playersTrashed, playersWritten) = RebuildFolder(plan.PlayersFolder, _players, _settings.SyncTarget,
                target => _settings.SyncTarget = target, failed);
            var (activityTrashed, activityWritten) = RebuildFolder(plan.ActivityFolder, _activity, _settings.ActivitySyncTarget,
                target => _settings.ActivitySyncTarget = target, failed);
            SaveSettings();

            int written = playersWritten + activityWritten;
            int trashed = playersTrashed + activityTrashed;
            var bin = OperatingSystem.IsWindows() ? "Recycle Bin" : "Trash";
            var summary = $"Rebuilt the Players and Activity folders: {Words.Count(plan.Players, "player")} in {Words.Count(written, "file")}"
                + (trashed > 0 ? $", the {Words.Count(trashed, "old file")} moved to the {bin}" : "");
            Log(summary);
            foreach (var failure in failed)
            {
                Log($"Rebuild: couldn't write or clear {failure}");
            }
            AddonDataChanged?.Invoke();
            return new RebuildResult(plan.Players, written, trashed, failed, summary);
        }

        /// <summary>
        ///  Moves <paramref name="folder"/>'s old files to the Recycle Bin or Trash and writes its new ones, recording them as
        ///  uploaded in <paramref name="job"/>'s records (cleared first if they were for another target). What couldn't be
        ///  done is added to <paramref name="failed"/>.
        /// </summary>
        private static (int Trashed, int Written) RebuildFolder(RebuildFolder folder, SyncJob job, string oldTarget,
            Action<string> setTarget, List<string> failed)
        {
            int trashed = 0;
            foreach (var file in folder.OldFiles)
            {
                try
                {
                    Trash.Move(file);
                    trashed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
                {
                    failed.Add($"{Path.GetFileName(file)}: {ex.Message}");
                }
            }

            if (!string.Equals(oldTarget, folder.Target, StringComparison.OrdinalIgnoreCase))
            {
                job.SyncedFiles.Clear();
                setTarget(folder.Target);
            }
            foreach (var file in folder.OldFiles)
            {
                job.SyncedFiles.Remove(Path.GetFileName(file));
            }

            int written = 0;
            var now = DateTime.UtcNow;
            try
            {
                Directory.CreateDirectory(folder.Path);
                foreach (var (name, text) in folder.Files)
                {
                    var path = Path.Combine(folder.Path, name);
                    try
                    {
                        FileHelper.WriteAtomic(path, text);
                        written++;
                        if (!DatUploader.IsIgnored(name))
                        {
                            var info = new FileInfo(path);
                            job.SyncedFiles[name] = new SyncRecord
                            {
                                Hash = PlayerRebuild.Hash(text), Size = info.Length, LastWriteUtc = info.LastWriteTimeUtc, SyncedAtUtc = now,
                            };
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        failed.Add($"{name}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add($"{folder.Path}: {ex.Message}");
            }
            job.Uploader.ResetCache();
            return (trashed, written);
        }

        // ---- logging and the window's thread ----

        private void Log(string message) => Logged?.Invoke(message);

        /// <summary>Logs from a background thread; dropped if the window has closed meanwhile.</summary>
        private void LogFromThread(string message) => PostToUi(() => Log(message));

        private void PostToUi(Action action) => PostToUi(() =>
        {
            action();
            return Task.CompletedTask;
        });

        private void PostToUi(Func<Task> action)
        {
            if (_disposed)
            {
                return;
            }
            if (_ui == null)
            {
                _ = Task.Run(action);
                return;
            }
            _ui.Post(async _ =>
            {
                if (!_disposed)
                {
                    await action();
                }
            }, null);
        }
    }
}
