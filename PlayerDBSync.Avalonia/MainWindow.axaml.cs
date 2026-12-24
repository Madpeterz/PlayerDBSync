using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace PlayerDBSync
{
    /// <summary>The cross-platform window: fills in the settings, shows what <see cref="SyncEngine"/> is doing, and sits in the tray.</summary>
    public partial class MainWindow : Window
    {
        private const int MaxLogLines = 500;

        private readonly AppSettings _settings = AppSettings.Load();
        private readonly SyncEngine _engine;
        private readonly DispatcherTimer _scheduleTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
        private readonly Backdrop? _backdrop;
        private readonly List<string> _log = [];
        private TrayIcon? _tray;
        private NativeMenuItem? _trayStartStop;

        // Bumped on each version lookup, so a slow earlier one can't overwrite a newer result.
        private int _versionLookup;

        // The newer release the update buttons offer, once one is found.
        private string? _updateTag;

        // The row each event has while syncing: its bar and its status.
        private readonly Dictionary<TimedEvent, (ProgressBar Bar, TextBlock Status, Control[] Cells)> _rows = new();

        private readonly (Button Tab, Control Page)[] _pages;

        public MainWindow()
        {
            InitializeComponent();
            _pages = [(tabConfig, pageConfig), (tabRunning, pageRunning), (tabInfo, pageInfo)];
            foreach (var (tab, page) in _pages)
            {
                tab.Click += (_, _) => ShowPage(page);
            }

            try
            {
                _backdrop = new Backdrop(backdropA, backdropB);
            }
            catch (Exception ex)
            {
                // The pictures are only decoration.
                System.Diagnostics.Debug.WriteLine($"No backdrop: {ex.Message}");
            }
            // As tapping your name on the site: a different background now. A hidden extra, so nothing shows it can be clicked.
            lblBrand.PointerPressed += (_, _) => _backdrop?.ChangeNow();

            _engine = new SyncEngine(_settings, Platform.CreateGameCapture(_settings), SynchronizationContext.Current);
            _engine.Logged += Log;
            _engine.StatusChanged += ShowStatus;
            _engine.AddonDataChanged += () => _ = RefreshVersionsAsync();
            // Tiles for what the account's API flags allow.
            _engine.AccessChanged += () => ShowScheduleRows(_engine.Syncing);

            if (!OperatingSystem.IsWindows())
            {
                gridCaptureScreen.IsVisible = true;
                lblCaptureNote.Text = "Pick the screen the game is on, or Place box… to drag a box over the game. Screenshots need maim or ImageMagick (import) installed, or grim on Wayland.";
                lblCaptureNote.IsVisible = true;
                cboScreen.SelectionChanged += (_, _) => CaptureScreenChanged();
                btnPlaceBox.Click += async (_, _) => await PlaceCaptureBoxAsync();
                Opened += (_, _) => FillScreens();
                if (Screens is { } screens)
                {
                    screens.Changed += (_, _) => FillScreens();
                }
            }

            btnStart.Click += (_, _) => _ = ToggleSyncAsync();
            btnBrowse.Click += async (_, _) => await BrowseAddonFolderAsync(txtFolder, AddonFolders.PlayerDb, Platform.FolderPickerStart());
            btnBrowseRaid.Click += async (_, _) => await BrowseAddonFolderAsync(txtRaidFolder, AddonFolders.RaidsDb, "");
            btnBrowseStats.Click += async (_, _) => await BrowseAddonFolderAsync(txtStatsFolder, AddonFolders.RaidStats, "");
            btnBrowseChat.Click += async (_, _) => await BrowseAddonFolderAsync(txtChatFolder, AddonFolders.GuildChat, "");
            btnClear.Click += async (_, _) => await ClearDataAsync();
            btnRebuild.Click += async (_, _) => await RebuildPlayersAsync();
            btnOpenShots.Click += (_, _) => OpenFolder(RaidScreenshot.OutputFolder);
            txtFolder.TextChanged += async (_, _) => await RefreshVersionsAsync();
            txtRaidFolder.TextChanged += async (_, _) => await RefreshVersionsAsync();
            txtStatsFolder.TextChanged += async (_, _) => await RefreshVersionsAsync();
            txtChatFolder.TextChanged += async (_, _) => await RefreshVersionsAsync();
            chkRaid.IsCheckedChanged += (_, _) => RaidScreenshotsChanged();
            chkDemo.IsCheckedChanged += (_, _) => DemoOcrChanged();
            cboDemoSize.ItemsSource = DemoOcr.Sizes;
            cboDemoSize.SelectionChanged += (_, _) => DemoOcrSizeChanged();
            lnkSite.Click += (_, _) => OpenSite();
            lnkReleases.Click += (_, _) => OpenUrl($"{AppInfo.RepositoryUrl}/releases/latest");
            lnkReadme.Click += (_, _) => OpenUrl($"{AppInfo.RepositoryUrl}#readme");
            btnUpdate.Click += (_, _) => OpenUpdate();
            btnUpdateOrb.Click += (_, _) => OpenUpdate();
            _scheduleTimer.Tick += (_, _) => ScheduleTick();

            LoadSettings();
            ShowInfo();
            CreateTray();

            // A dev build always has the update orb, leading to the latest release; a release only once a newer one is out.
            if (!UpdateCheck.IsRelease(AppInfo.Version))
            {
                ToolTip.SetTip(btnUpdateOrb, $"Dev build ({AppInfo.Version}): click for the latest release");
                btnUpdateOrb.IsVisible = true;
            }

            var updateTimer = new DispatcherTimer { Interval = Schedule.UpdateCheckInterval };
            updateTimer.Tick += async (_, _) => await CheckForUpdateAsync();
            updateTimer.Start();

            Opened += async (_, _) => await OnOpenedAsync();
            Closing += (_, _) => OnClosing();
        }

        private void LoadSettings()
        {
            txtFolder.Text = _settings.Folder;
            txtRaidFolder.Text = _settings.RaidFolder;
            txtStatsFolder.Text = _settings.StatsFolder ?? AddonFolders.FindBeside(AddonFolders.RaidStats, _settings.Folder, _settings.RaidFolder);
            txtChatFolder.Text = _settings.ChatFolder ?? AddonFolders.FindBeside(AddonFolders.GuildChat, _settings.Folder, _settings.RaidFolder, txtStatsFolder.Text);
            txtUrl.Text = _settings.Url;
            txtUserId.Text = _settings.UserId;
            txtApiKey.Text = _settings.GetApiKey();
            chkRaid.IsChecked = _settings.RaidScreenshots;
            chkDemo.IsChecked = _settings.DemoOcrScreenshots;
            cboDemoSize.SelectedItem = DemoOcr.SizeFrom(_settings.DemoOcrSize);
        }

        // True while the screen list is rebuilt, so that isn't taken for the user picking one.
        private bool _fillingScreens;

        /// <summary>
        ///  Lists the whole desktop, each screen and the box placed (if one is), with the one in the settings picked: the
        ///  whole desktop if that screen has gone, or the box is no longer on the desktop.
        /// </summary>
        private void FillScreens()
        {
            _fillingScreens = true;
            try
            {
                var items = new List<ComboBoxItem> { new() { Content = "Whole desktop (all screens)", Tag = null } };
                var screens = (Screens?.All ?? []).Select(screen => (Area: ToArea(screen.Bounds), screen.IsPrimary)).ToList();
                for (var i = 0; i < screens.Count; i++)
                {
                    var (area, primary) = screens[i];
                    items.Add(new ComboBoxItem { Content = $"Screen {i + 1}: {area}" + (primary ? " (primary)" : ""), Tag = area });
                }
                // A box placed stays while it's on the desktop (or while the screens aren't known yet).
                var desktop = CaptureArea.Around(screens.Select(screen => screen.Area));
                if (_settings.CaptureArea is { } saved && !screens.Any(screen => screen.Area == saved) && desktop?.Contains(saved) != false)
                {
                    items.Add(new ComboBoxItem { Content = $"Box placed: {saved}", Tag = saved });
                }
                cboScreen.ItemsSource = items;
                var picked = items.FirstOrDefault(item => Equals(item.Tag, _settings.CaptureArea));
                // A screen that has gone (or been moved) is no longer meant: the whole desktop is what gets captured.
                // But no screens at all is the desktop not being known yet (or for a moment), not every screen going:
                // keep the one picked rather than lose it.
                if (screens.Count > 0)
                {
                    _settings.CaptureArea = picked?.Tag as CaptureArea;
                }
                cboScreen.SelectedItem = picked ?? items[0];
            }
            finally
            {
                _fillingScreens = false;
            }
        }

        private static CaptureArea ToArea(PixelRect bounds) => new(bounds.X, bounds.Y, bounds.Width, bounds.Height);

        /// <summary>Shows the box to drag over the game, and captures what's inside it from then on if the user says so.</summary>
        private async Task PlaceCaptureBoxAsync()
        {
            var gameSize = _engine.DemoOcrSize;
            // Where it was last, or else the Game screen size in the middle of the screen this window is on.
            var start = _settings.CaptureArea;
            if (start == null)
            {
                var screen = (Screens?.ScreenFromWindow(this) ?? Screens?.Primary)?.Bounds ?? new PixelRect(0, 0, gameSize.Width, gameSize.Height);
                start = CaptureArea.CentredIn(ToArea(screen), gameSize.Width, gameSize.Height);
            }

            btnPlaceBox.IsEnabled = false;
            CaptureArea? placed;
            try
            {
                placed = await CaptureBox.PlaceAsync(start, gameSize, RenderScaling);
            }
            finally
            {
                btnPlaceBox.IsEnabled = true;
            }
            if (placed == null)
            {
                return;
            }

            _settings.CaptureArea = placed;
            SaveSettings();
            FillScreens();
            Log($"Capture: screenshots are now taken of the box placed: {placed}");
            if (chkDemo.IsChecked == true && (placed.Width, placed.Height) != (gameSize.Width, gameSize.Height))
            {
                Log($"Capture: Demo OCR needs {gameSize} and the box is {placed.Width}x{placed.Height}; use Make it {gameSize} in the box, or pick another Game screen size");
            }
        }

        private void CaptureScreenChanged()
        {
            if (_fillingScreens || cboScreen.SelectedItem is not ComboBoxItem item)
            {
                return;
            }
            _settings.CaptureArea = item.Tag as CaptureArea;
            SaveSettings();
        }

        private SyncInput CurrentInput() =>
            new(txtFolder.Text ?? "", txtRaidFolder.Text ?? "", txtUrl.Text ?? "", txtUserId.Text ?? "", txtApiKey.Text ?? "", txtStatsFolder.Text ?? "", txtChatFolder.Text ?? "");

        private async Task OnOpenedAsync()
        {
            // No taller than a small (or much scaled) screen; the Config page scrolls.
            if (Screens.ScreenFromWindow(this) is { } shownOn)
            {
                Height = Math.Min(Height, shownOn.WorkingArea.Height / shownOn.Scaling);
            }
            // Resume syncing automatically when a previous run left complete settings;
            // otherwise wait for the user to fill them in and press Start.
            if (AddonFolders.Check(CurrentInput()) == null)
            {
                await ToggleSyncAsync();
            }
            await CheckForUpdateAsync();
        }

        // ---- start and stop ----

        private async Task ToggleSyncAsync()
        {
            if (_engine.Syncing)
            {
                StopSync();
                return;
            }
            if (_engine.Rebuilding)
            {
                // From the tray: the Players and Activity folders are about to be rewritten.
                ShowFromTray();
                await Dialogs.ShowAsync(this, "PlayerDB Sync", null, SyncEngine.RebuildRunning);
                return;
            }

            var input = CurrentInput();
            if (AddonFolders.Check(input) is { } problem)
            {
                await ShowErrorAsync(problem.Message, BoxFor(problem.Field));
                return;
            }
            txtUrl.Text = AppSettings.NormalizeBaseUrl(txtUrl.Text ?? "");
            input = CurrentInput();

            if (!await ConfirmServerAsync(input.Url))
            {
                return;
            }

            var (_, firstRuns) = _engine.Start(input, chkRaid.IsChecked == true, chkDemo.IsChecked == true);
            SetInputsEnabled(false);
            btnStart.Content = "Stop";
            btnStart.Classes.Remove("primary");
            ShowPage(pageRunning);
            ShowScheduleRows(true);
            _scheduleTimer.Start();
            await firstRuns;
        }

        // The dev server address the user said was right, so a stop and start doesn't ask again.
        private string? _confirmedDevServer;
        // While the question is open: starting from the tray meanwhile does nothing.
        private bool _askingServer;

        /// <summary>Asks before syncing to the dev server (<see cref="AppSettings.IsDevServer"/>); true to go ahead.</summary>
        private async Task<bool> ConfirmServerAsync(string url)
        {
            if (!AppSettings.IsDevServer(url) || string.Equals(url, _confirmedDevServer, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (_askingServer)
            {
                return false;
            }
            // From the tray or when the app starts: the question needs the window.
            ShowFromTray();
            string? answer;
            _askingServer = true;
            try
            {
                answer = await Dialogs.AskAsync(this, "PlayerDB Sync", AppSettings.DevServerWarning, $"The server address is {url}", "Start", "Cancel");
            }
            finally
            {
                _askingServer = false;
            }
            if (answer != "Start")
            {
                return false;
            }
            _confirmedDevServer = url;
            return true;
        }

        private void StopSync()
        {
            _scheduleTimer.Stop();
            _engine.Stop();
            SetInputsEnabled(true);
            btnStart.Content = "Start";
            btnStart.Classes.Add("primary");
            ShowScheduleRows(false);
        }

        private TextBox BoxFor(InputField field) => field switch
        {
            InputField.AddonFolder => txtFolder,
            InputField.RaidFolder => txtRaidFolder,
            InputField.StatsFolder => txtStatsFolder,
            InputField.ChatFolder => txtChatFolder,
            InputField.Url => txtUrl,
            InputField.UserId => txtUserId,
            _ => txtApiKey,
        };

        private void SetInputsEnabled(bool enabled)
        {
            foreach (var box in new[] { txtFolder, txtRaidFolder, txtStatsFolder, txtChatFolder, txtUrl, txtUserId, txtApiKey })
            {
                box.IsReadOnly = !enabled;
            }
            btnBrowse.IsEnabled = enabled;
            btnBrowseRaid.IsEnabled = enabled;
            btnBrowseStats.IsEnabled = enabled;
            btnBrowseChat.IsEnabled = enabled;
            btnClear.IsEnabled = enabled;
            btnRebuild.IsEnabled = enabled;
        }

        private async Task ShowErrorAsync(string message, TextBox focus)
        {
            // The box to fix may be on another page.
            ShowPage(pageConfig);
            await Dialogs.ShowAsync(this, "PlayerDB Sync", null, message);
            focus.Focus();
        }

        // ---- schedule ----

        /// <summary>Does whatever is due, and moves each row's bar on.</summary>
        private void ScheduleTick()
        {
            _engine.Tick();
            var now = DateTime.Now;
            foreach (var ev in _engine.Scheduled.Where(ev => ev.Enabled))
            {
                if (_rows.TryGetValue(ev, out var row))
                {
                    row.Bar.IsIndeterminate = ev.Running;
                    row.Bar.Value = ev.Fraction(now);
                    row.Bar.Classes.Set("failing", ev.Failing);
                    var status = ev.StatusAt(now);
                    if (row.Status.Text != status)
                    {
                        row.Status.Text = status;
                    }
                }
            }
        }

        /// <summary>
        ///  Shown under the event's bar (red while failing, when clicking the tile says why); dropped once the sync has
        ///  stopped and the tiles have gone.
        /// </summary>
        private void ShowStatus(TimedEvent ev)
        {
            if (_rows.TryGetValue(ev, out var row))
            {
                row.Status.Text = ev.StatusAt(DateTime.Now);
                row.Status.Foreground = (Avalonia.Media.IBrush?)Application.Current!.FindResource(ev.Failing ? "PdbBad" : "PdbMuted");
                row.Bar.Classes.Set("failing", ev.Failing);
                foreach (var cell in row.Cells)
                {
                    cell.Cursor = ev.Failing ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
                }
            }
        }

        /// <summary>A failing row, clicked: why it's failing.</summary>
        private async Task ShowFailureAsync(TimedEvent ev)
        {
            if (ev.Failing)
            {
                await Dialogs.ShowAsync(this, "PlayerDB Sync", $"{ev.Label} is failing", ev.FailureDetails());
            }
        }

        // Tiles side by side in the schedule card.
        private const int ScheduleColumns = 4;

        /// <summary>
        ///  While syncing, a tile for each event done this sync, <see cref="ScheduleColumns"/> to a line: its name, its
        ///  bar and its status, one above the other. While stopped, none, just a note saying so.
        /// </summary>
        private void ShowScheduleRows(bool syncing)
        {
            gridSchedule.Children.Clear();
            gridSchedule.RowDefinitions.Clear();
            _rows.Clear();

            var events = syncing ? _engine.Scheduled.Where(ev => ev.Enabled).ToList() : [];
            int lines = (events.Count + ScheduleColumns - 1) / ScheduleColumns;
            for (int line = 0; line < lines; line++)
            {
                gridSchedule.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            }
            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                int line = i / ScheduleColumns;
                var label = new TextBlock { Text = ev.Label, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
                var bar = new ProgressBar { Minimum = 0, Maximum = 1, Value = 1, Margin = new Thickness(0, 4) };
                var status = new TextBlock { TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
                status.Classes.Add("muted");
                // A background, so the whole tile takes the click rather than only its letters; room on its right and
                // below it before the next tile.
                var tile = new StackPanel
                {
                    Children = { label, bar, status },
                    Background = Avalonia.Media.Brushes.Transparent,
                    Margin = new Thickness(0, 0, 16, line == lines - 1 ? 0 : 14),
                };
                Grid.SetRow(tile, line);
                Grid.SetColumn(tile, i % ScheduleColumns);
                gridSchedule.Children.Add(tile);
                tile.PointerReleased += async (_, e) =>
                {
                    if (e.InitialPressMouseButton == MouseButton.Left)
                    {
                        await ShowFailureAsync(ev);
                    }
                };
                _rows[ev] = (bar, status, [tile]);
                // What the event already said while its tile wasn't there (its first run starts at once).
                ShowStatus(ev);
            }

            lblNotSyncing.IsVisible = !syncing;
            lblStatus.Text = syncing ? "● Syncing" : "Stopped";
            lblStatus.Foreground = (Avalonia.Media.IBrush?)Application.Current!.FindResource(syncing ? "PdbGood" : "PdbMuted");
            if (_tray != null)
            {
                _tray.ToolTipText = syncing ? "PlayerDB Sync – syncing" : "PlayerDB Sync – stopped";
            }
        }

        private void ShowPage(Control page)
        {
            foreach (var (tab, p) in _pages)
            {
                tab.Classes.Set("active", p == page);
                p.IsVisible = p == page;
            }
        }

        // ---- folders and versions ----

        private async Task BrowseAddonFolderAsync(TextBox box, Addon addon, string fallback)
        {
            var current = box.Text ?? "";
            var start = await StorageProvider.TryGetFolderFromPathAsync(Directory.Exists(current) ? current : fallback);
            var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = $"Select the {addon.Name} addon folder (the one containing {AppSettings.AddonMarkerFile})",
                AllowMultiple = false,
                SuggestedStartLocation = start,
            });
            if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { } selected)
            {
                return;
            }

            var path = AddonFolders.FromPicked(selected, addon);
            box.Text = path;
            if (!AddonFolders.IsAddonFolder(path, addon))
            {
                await ShowErrorAsync(AddonFolders.NotAddonMessage(path, addon), box);
            }
        }

        /// <summary>Shows each addon's version under its folder box: the addon_version in its newest data file, or GuildChat's own.</summary>
        private async Task RefreshVersionsAsync()
        {
            int lookup = ++_versionLookup;
            var players = (txtFolder.Text ?? "").Trim();
            var raid = (txtRaidFolder.Text ?? "").Trim();
            var stats = (txtStatsFolder.Text ?? "").Trim();
            var chat = (txtChatFolder.Text ?? "").Trim();
            var (playersVersion, raidVersion, statsVersion, chatVersion) = await Task.Run(() => (
                AddonVersion.Newest(players, AddonFolders.PlayerDb.DataFolders),
                AddonVersion.Newest(raid, AddonFolders.RaidsDb.DataFolders),
                AddonVersion.Newest(stats, AddonFolders.RaidStats.DataFolders),
                // Its data files have no version in them.
                AddonFolders.IsAddonFolder(chat, AddonFolders.GuildChat) ? AddonVersion.Installed(chat) : null));
            if (lookup == _versionLookup)
            {
                lblPlayerVersion.Text = playersVersion ?? "";
                lblRaidVersion.Text = raidVersion ?? "";
                lblStatsVersion.Text = statsVersion ?? "";
                lblChatVersion.Text = chatVersion ?? "";
            }
        }

        // ---- settings ----

        private void SaveSettings()
        {
            _engine.Apply(CurrentInput(), chkRaid.IsChecked == true, chkDemo.IsChecked == true);
            _engine.SaveSettings();
        }

        private void RaidScreenshotsChanged()
        {
            var on = chkRaid.IsChecked == true;
            _engine.RaidScreenshots = on;
            if (_settings.RaidScreenshots == on)
            {
                return;
            }
            SaveSettings();
            if (on)
            {
                _engine.NoteRaidScreenshotsSwitchedOn();
            }
        }

        private void DemoOcrSizeChanged()
        {
            if (cboDemoSize.SelectedItem is not ScreenSize size || size == _engine.DemoOcrSize)
            {
                return;
            }
            _engine.DemoOcrSize = size;
            SaveSettings();
            Log($"Demo OCR: screenshots are now taken at {size}; set the game to that size");
        }

        private void DemoOcrChanged()
        {
            var on = chkDemo.IsChecked == true;
            _engine.DemoOcrScreenshots = on;
            if (_settings.DemoOcrScreenshots == on)
            {
                return;
            }
            SaveSettings();
            if (on)
            {
                _engine.NoteDemoOcrSwitchedOn();
            }
        }

        /// <summary>
        ///  Moves the addons' *.dat files to the Trash, so files saved by an addon version the server doesn't take stop
        ///  failing every sync. Their sync records go too.
        /// </summary>
        private async Task ClearDataAsync()
        {
            var folders = _engine.PlanClear(CurrentInput());
            int total = folders.Sum(f => f.Files.Length);
            if (total == 0)
            {
                await Dialogs.ShowAsync(this, "PlayerDB Sync", null, "There are no addon data files to clear.");
                return;
            }

            // The addons would save their old data straight back if they're still running in the game.
            var bin = OperatingSystem.IsWindows() ? "Recycle Bin" : "Trash";
            var answer = await Dialogs.AskAsync(this, "Clear addon data",
                "Please make sure you have disabled the addons and reloaded if you are ingame first",
                $"{Words.Count(total, "addon data file")} will be moved to the {bin}:\n\n"
                + string.Join("\n", folders.Where(f => f.Files.Length > 0).Select(f => $"{f.Path}: {f.Files.Length}"))
                + "\n\nThe addons start collecting again from scratch.",
                "Clean", "Nevermind");
            if (answer != "Clean")
            {
                return;
            }

            SaveSettings();
            var result = _engine.Clear(folders);
            await RefreshVersionsAsync();
            await Dialogs.ShowAsync(this, "Clear addon data", "Please re-enable your addons",
                result.Summary + "." + (result.Failed.Count > 0 ? $"\n\n{result.Failed.Count} couldn't be cleared; the log says why." : ""));
        }

        /// <summary>
        ///  Downloads every player the server knows and writes them as the PlayerDB addon's Players and Activity folders, their
        ///  files now moved to the Trash first. Only while stopped: the button is off while syncing, and Start is meanwhile.
        /// </summary>
        private async Task RebuildPlayersAsync()
        {
            if (_engine.Syncing || _engine.Rebuilding)
            {
                return;
            }
            if (SyncEngine.CheckRebuild(CurrentInput()) is { } problem)
            {
                await ShowErrorAsync(problem.Message, BoxFor(problem.Field));
                return;
            }
            txtUrl.Text = AppSettings.NormalizeBaseUrl(txtUrl.Text ?? "");

            RebuildPlan? plan;
            string? error;
            btnStart.IsEnabled = false;
            SetInputsEnabled(false);
            try
            {
                (plan, error) = await _engine.PlanRebuildAsync(CurrentInput());
            }
            finally
            {
                btnStart.IsEnabled = true;
                SetInputsEnabled(true);
            }
            if (plan == null)
            {
                await Dialogs.ShowAsync(this, PlayerRebuild.Caption, null, $"Couldn't get the players from the server: {error}");
                return;
            }

            var answer = await Dialogs.AskAsync(this, PlayerRebuild.Caption, PlayerRebuild.Warning, PlayerRebuild.Describe(plan), "Rebuild", "Nevermind");
            if (answer != "Rebuild")
            {
                return;
            }

            SaveSettings();
            var result = _engine.Rebuild(plan);
            await RefreshVersionsAsync();
            await Dialogs.ShowAsync(this, PlayerRebuild.Caption, "Please re-enable the PlayerDB addon",
                result.Summary + "." + (result.Failed.Count > 0 ? $"\n\n{result.Failed.Count} couldn't be written or cleared; the log says why." : ""));
        }

        // ---- info and updates ----

        /// <summary>The Info page: the version, what is synced where and how often, and the folders the app keeps things in.</summary>
        private void ShowInfo()
        {
            lblVersion.Text = AppInfo.Shown(AppInfo.Version);

            AddInfoRow(gridUploads, InfoCell("From", muted: true, bold: true), InfoCell("Sent to", muted: true, bold: true), InfoCell("Every", muted: true, bold: true));
            foreach (var job in _engine.Jobs)
            {
                AddInfoRow(gridUploads, InfoCell($"{job.Addon.Name} {job.DataFolderName} folder"), InfoCell(job.EndpointPath, mono: true), InfoCell(job.Every));
            }
            AddInfoRow(gridUploads, InfoCell("Raid screenshots"), InfoCell(RaidImageUploader.EndpointPath, mono: true), InfoCell(Schedule.Every(Schedule.UploadInterval)));
            AddInfoRow(gridUploads, InfoCell("Demo OCR screenshots"), InfoCell(DemoOcrUploader.EndpointPath, mono: true), InfoCell(Schedule.Every(Schedule.UploadInterval)));
            AddInfoRow(gridUploads, InfoCell("Raid item ignore list (downloaded)"), InfoCell(RaidIgnoreList.EndpointPath, mono: true), InfoCell(Schedule.Every(Schedule.IgnoreListInterval)));

            foreach (var (name, folder) in new[]
            {
                ("Settings", AppSettings.SettingsFolder),
                ("Raid screenshots", RaidScreenshot.OutputFolder),
                ("Demo OCR screenshots", DemoOcr.OutputFolder),
            })
            {
                var link = new Button { Content = Platform.WithoutUserName(folder), HorizontalAlignment = HorizontalAlignment.Left };
                link.Classes.Add("link");
                link.Click += (_, _) => OpenFolder(folder);
                AddInfoRow(gridFiles, InfoCell(name, muted: true), link);
            }
        }

        private static TextBlock InfoCell(string text, bool muted = false, bool bold = false, bool mono = false)
        {
            var cell = new TextBlock { Text = text, Margin = new Thickness(0, 3), TextWrapping = Avalonia.Media.TextWrapping.Wrap };
            if (muted)
            {
                cell.Classes.Add("muted");
            }
            if (bold)
            {
                cell.FontWeight = Avalonia.Media.FontWeight.SemiBold;
            }
            if (mono)
            {
                cell.Classes.Add("mono");
            }
            return cell;
        }

        private static void AddInfoRow(Grid grid, params Control[] cells)
        {
            int row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (int column = 0; column < cells.Length; column++)
            {
                Grid.SetRow(cells[column], row);
                Grid.SetColumn(cells[column], column);
                grid.Children.Add(cells[column]);
            }
        }

        private void OpenSite()
        {
            // Only ever a web address: the box could hold anything, and opening it would run it.
            var url = AppSettings.NormalizeBaseUrl(txtUrl.Text ?? "");
            OpenUrl(AddonFolders.IsWebAddress(url) ? url : AppSettings.DefaultUrl);
        }

        private void OpenUpdate() => OpenUrl(_updateTag == null
            ? $"{AppInfo.RepositoryUrl}/releases/latest"
            : $"{AppInfo.RepositoryUrl}/releases/tag/{Uri.EscapeDataString(_updateTag)}");

        /// <summary>Shows btnUpdate, and the orb by Start/Stop, when GitHub's latest release is newer than this one (never for a dev build).</summary>
        private async Task CheckForUpdateAsync()
        {
            var tag = await UpdateCheck.NewerReleaseAsync(AppInfo.Version);
            if (tag == null || tag == _updateTag)
            {
                return;
            }
            _updateTag = tag;
            btnUpdate.Content = $"Update to {AppInfo.Shown(tag)}";
            btnUpdate.IsVisible = true;
            ToolTip.SetTip(btnUpdateOrb, $"{AppInfo.Shown(tag)} is out: click to download it");
            btnUpdateOrb.IsVisible = true;
            Log($"{AppInfo.Shown(tag)} is out (this is {AppInfo.Shown(AppInfo.Version)}): Info > {btnUpdate.Content} to download it");
        }

        private void OpenUrl(string url)
        {
            try
            {
                Platform.Open(url);
            }
            catch (Exception ex)
            {
                Log($"Couldn't open {url}: {ex.Message}");
            }
        }

        /// <summary>Opens <paramref name="folder"/> in the file manager, creating it if nothing has been saved there yet.</summary>
        private void OpenFolder(string folder)
        {
            try
            {
                Directory.CreateDirectory(folder);
                Platform.Open(folder);
            }
            catch (Exception ex)
            {
                Log($"Couldn't open {folder}: {ex.Message}");
            }
        }

        // ---- log ----

        private void Log(string message)
        {
            if (_log.Count >= MaxLogLines)
            {
                _log.RemoveRange(0, _log.Count - MaxLogLines / 2);
            }
            _log.Add($"[{DateTime.Now:HH:mm:ss}] {message}");
            txtLog.Text = string.Join('\n', _log);
            txtLog.CaretIndex = txtLog.Text.Length;
        }

        // ---- tray ----

        /// <summary>
        ///  An icon in the tray (where the desktop has one): click it to bring the window back, or use its menu to show the
        ///  window, start or stop syncing, or exit.
        /// </summary>
        private void CreateTray()
        {
            var show = new NativeMenuItem("Show");
            show.Click += (_, _) => ShowFromTray();
            _trayStartStop = new NativeMenuItem("Start syncing");
            _trayStartStop.Click += async (_, _) =>
            {
                // Starting with something to fix shows why, on the window.
                if (!_engine.Syncing && AddonFolders.Check(CurrentInput()) != null)
                {
                    ShowFromTray();
                }
                await ToggleSyncAsync();
            };
            var exit = new NativeMenuItem("Exit");
            exit.Click += (_, _) => Close();

            var menu = new NativeMenu { show, _trayStartStop, new NativeMenuItemSeparator(), exit };
            menu.Opening += (_, _) => _trayStartStop.Header = _engine.Syncing ? "Stop syncing" : "Start syncing";

            _tray = new TrayIcon { Icon = Icon, ToolTipText = "PlayerDB Sync – stopped", Menu = menu };
            _tray.Clicked += (_, _) => ShowFromTray();
            TrayIcon.SetIcons(Application.Current!, [_tray]);
        }

        /// <summary>The window back from the tray: shown, restored if it was minimised, and in front.</summary>
        private void ShowFromTray()
        {
            Show();
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
            Activate();
        }

        private void OnClosing()
        {
            _scheduleTimer.Stop();
            _engine.Dispose();
            SaveSettings();
            // Gone at once, rather than lingering in the tray.
            _tray?.Dispose();
        }
    }
}
