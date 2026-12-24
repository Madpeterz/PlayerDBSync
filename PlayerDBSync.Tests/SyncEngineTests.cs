using SkiaSharp;

namespace PlayerDBSync.Tests
{
    /// <summary>Answers each capture with a flat picture of the size it's told to (or why it can't), and counts them.</summary>
    internal sealed class FakeCapture(int width, int height, string? error = null) : IGameCapture
    {
        public int Captures;

        public (SKBitmap? Image, string? Error) Capture()
        {
            Interlocked.Increment(ref Captures);
            if (error != null)
            {
                return (null, error);
            }
            var image = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
            image.Erase(new SKColor(40, 90, 150));
            return (image, null);
        }
    }

    /// <summary>The whole app minus its window: the engine against the fake server, with the files an addon would write.</summary>
    public sealed class SyncEngineTests : IDisposable
    {
        private readonly FakePlayerDbServer _server = new();
        private readonly TempFolder _playerDb = new();
        private readonly TempFolder _raidsDb = new();
        private readonly List<string> _log = [];
        private SyncEngine? _engine;

        public SyncEngineTests()
        {
            _playerDb.Write("main.lua", "");
            Directory.CreateDirectory(Path.Combine(_playerDb.Path, "Players"));
            File.WriteAllText(Path.Combine(_playerDb.Path, "Players", "ab.dat"), "{ addon_version = \"2.7.1\", name = \"Ab\", }");
            _raidsDb.Write("main.lua", "");
            Directory.CreateDirectory(Path.Combine(_raidsDb.Path, "Raids"));
        }

        public void Dispose()
        {
            _engine?.Stop();
            _engine?.Dispose();
            _server.Dispose();
            _playerDb.Dispose();
            _raidsDb.Dispose();
        }

        private SyncInput Input(string raidFolder = "") =>
            new(_playerDb.Path, raidFolder, _server.BaseUrl + "/", FakePlayerDbServer.UserId.ToString(), FakePlayerDbServer.ApiKey);

        private SyncEngine Engine(IGameCapture? capture = null)
        {
            _engine = new SyncEngine(new AppSettings(), capture ?? new FakeCapture(100, 100));
            _engine.Logged += _log.Add;
            return _engine;
        }

        private static async Task<bool> WaitFor(Func<bool> done, int seconds = 15)
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (!done())
            {
                if (DateTime.UtcNow > until)
                {
                    return false;
                }
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
            return true;
        }

        [Fact]
        public async Task StartsByUploadingWhatIsThere()
        {
            var engine = Engine();

            var (problem, firstRuns) = engine.Start(Input(), false, false);
            await firstRuns;

            Assert.Null(problem);
            Assert.True(engine.Syncing);
            var request = Assert.Single(_server.Requests, r => r.Path == "/api/players");
            Assert.Null(request.Rejection);
            Assert.Contains("addon_version", Assert.Single(request.Blobs.Select(System.Text.Encoding.UTF8.GetString)));
            Assert.Contains(_log, line => line.StartsWith("Players: Uploaded"));
            Assert.Contains(_log, line => line.StartsWith("Regrades: skipped"));
            // A trailing slash on the address is dealt with, and what was synced is remembered.
            Assert.Equal(_server.BaseUrl, engine.Settings.Url);
            Assert.Single(engine.Settings.SyncedFiles);
        }

        [Fact]
        public async Task UploadsPlayerDbActivityToItsOwnEndpoint()
        {
            var activity = Path.Combine(_playerDb.Path, "Activity");
            Directory.CreateDirectory(activity);
            File.WriteAllText(Path.Combine(activity, "ma.dat"),
                "{ { name = \"Madpeter\", addon_version = \"4.0.0\", source = \"chat\", last_seen = \"1797480064\", }, }");
            File.WriteAllText(Path.Combine(activity, "_files.dat"), "{ \"PlayerDB/Activity/ma.dat\", }");
            var engine = Engine();

            var (problem, firstRuns) = engine.Start(Input(), false, false);
            await firstRuns;

            Assert.Null(problem);
            var request = Assert.Single(_server.Requests, r => r.Path == "/api/activity");
            Assert.Null(request.Rejection);
            Assert.Contains("source = \"chat\"", Assert.Single(request.Blobs.Select(System.Text.Encoding.UTF8.GetString)));
            // the Players folder's file still goes to its own endpoint, and each is recorded apart
            Assert.Single(_server.Requests, r => r.Path == "/api/players");
            Assert.Equal(["ma.dat"], engine.Settings.ActivitySyncedFiles.Keys);
            Assert.Equal(["ab.dat"], engine.Settings.SyncedFiles.Keys);
            Assert.Contains(_log, line => line.StartsWith("Activity: watching "));
        }

        [Fact]
        public async Task UploadsPlayerDbHousesEvery8Seconds()
        {
            var houses = Path.Combine(_playerDb.Path, "Houses");
            Directory.CreateDirectory(houses);
            File.WriteAllText(Path.Combine(houses, "16a90000_Shuri.dat"),
                "{ addon_version = \"2.9.1\", time = 1795679488, sextent = { deg_long = 13, deg_lat = 19, sec_long = 16, min_lat = 20, longitude = \"W\", latitude = \"S\", sec_lat = 58, min_long = 50, }, ownername = \"Shuri\", buildingname = \"Farts\", }");
            File.WriteAllText(Path.Combine(houses, "_files.dat"), "{ \"PlayerDB/Houses/16a90000_Shuri.dat\", }");
            var engine = Engine();

            var (problem, firstRuns) = engine.Start(Input(), false, false);
            await firstRuns;

            Assert.Null(problem);
            var request = Assert.Single(_server.Requests, r => r.Path == "/api/houses");
            Assert.Null(request.Rejection);
            Assert.Contains("ownername = \"Shuri\"", Assert.Single(request.Blobs.Select(System.Text.Encoding.UTF8.GetString)));
            Assert.Contains(_log, line => line.StartsWith("Houses: Uploaded"));
            Assert.Contains(_log, line => line == "Houses: watching " + houses + " (checking every 8 s)");
            Assert.Single(engine.Settings.HouseSyncedFiles);
            Assert.Single(engine.Settings.SyncedFiles);
            var job = Assert.Single(engine.Jobs, j => j.Name == "Houses");
            Assert.Equal(TimeSpan.FromSeconds(8), job.NextWait());
        }

        [Fact]
        public async Task UploadsPlayerDbHousesForSaleEvery3Minutes()
        {
            var forSale = Path.Combine(_playerDb.Path, "ForSale");
            Directory.CreateDirectory(forSale);
            File.WriteAllText(Path.Combine(forSale, "landforsale.dat"),
                "{ addon_version = \"3.0.1\", time = \"1795905152\", update = \"full\", count = 1, listings = { { kind = \"Thatched Farmhouse\", size = 24, seller = \"Deathrunner\", price_gold = 48000, sextant = { deg_lat = 13, min_lat = 30, sec_lat = 56, latitude = \"S\", deg_long = 11, min_long = 37, sec_long = 58, longitude = \"W\", }, }, }, }");
            File.WriteAllText(Path.Combine(forSale, "_files.dat"), "{ \"PlayerDB/ForSale/landforsale.dat\", }");
            File.WriteAllText(Path.Combine(forSale, "empty.keep"), "");
            // debug logs an older PlayerDB kept there: not boards
            File.WriteAllText(Path.Combine(forSale, "events.dat"), "{ { event = \"HOUSE_SALE_SUCCESS\", }, }");
            File.WriteAllText(Path.Combine(forSale, "landforsale_rawsample.dat"), "{ fields = { }, }");
            var engine = Engine();

            var (problem, firstRuns) = engine.Start(Input(), false, false);
            await firstRuns;

            Assert.Null(problem);
            var request = Assert.Single(_server.Requests, r => r.Path == "/api/forsale");
            Assert.Null(request.Rejection);
            Assert.Contains("seller = \"Deathrunner\"", Assert.Single(request.Blobs.Select(System.Text.Encoding.UTF8.GetString)));
            Assert.Contains(_log, line => line.StartsWith("For sale: Uploaded"));
            Assert.Contains(_log, line => line == "For sale: watching " + forSale + " (checking every 3 min)");
            Assert.Equal("landforsale.dat", Assert.Single(engine.Settings.ForSaleSyncedFiles).Key);
            var job = Assert.Single(engine.Jobs, j => j.Name == "For sale");
            Assert.Equal(TimeSpan.FromMinutes(3), job.NextWait());
        }

        [Fact]
        public async Task UploadsRaidStatsEvery45SecondsWithoutItsBookkeeping()
        {
            using var raidStats = new TempFolder();
            raidStats.Write("main.lua", "");
            raidStats.Write("statlog.lua", "");
            var players = Path.Combine(raidStats.Path, "Players");
            Directory.CreateDirectory(players);
            File.WriteAllText(Path.Combine(players, "as.dat"), "{ Ashren = { normalized_health = \"170593\", addon_version = \"0.6.4\", }, }");
            File.WriteAllText(Path.Combine(players, "_count.dat"), "{ players = \"1\", addon_version = \"0.6.4\", }");
            File.WriteAllText(Path.Combine(players, "_files.dat"), "{ \"raidstats/Players/as.dat\", }");
            StatusIs(() => FakePlayerDbServer.Status(true, "stats"));
            var engine = Engine();

            var (problem, firstRuns) = engine.Start(Input() with { StatsFolder = raidStats.Path }, false, false);
            await firstRuns;

            Assert.Null(problem);
            var request = Assert.Single(_server.Requests, r => r.Path == "/api/stats");
            Assert.Null(request.Rejection);
            Assert.Contains("Ashren", Assert.Single(request.Blobs.Select(System.Text.Encoding.UTF8.GetString)));
            // PlayerDB's Players folder has its own flag, which is off, and its own records.
            Assert.DoesNotContain(_server.Requests, r => r.Path == "/api/players");
            Assert.Empty(engine.Settings.SyncedFiles);
            Assert.Equal(["as.dat"], engine.Settings.StatsSyncedFiles.Keys);
            Assert.Equal(raidStats.Path, engine.Settings.StatsFolder);
            Assert.Contains(_log, line => line == "Stats: watching " + players + " (checking every 45 s)");
            Assert.Equal(TimeSpan.FromSeconds(45), engine.Jobs.Single(j => j.Name == "Stats").NextWait());
        }

        [Fact]
        public async Task SendsNoStatsWithoutTheStatsFlag()
        {
            using var raidStats = new TempFolder();
            raidStats.Write("main.lua", "");
            raidStats.Write("statlog.lua", "");
            Directory.CreateDirectory(Path.Combine(raidStats.Path, "Players"));
            File.WriteAllText(Path.Combine(raidStats.Path, "Players", "as.dat"), "{ Ashren = { normalized_health = \"170593\", }, }");
            StatusIs(() => FakePlayerDbServer.Status(true, "players"));
            var engine = Engine();

            var (_, firstRuns) = engine.Start(Input() with { StatsFolder = raidStats.Path }, false, false);
            await firstRuns;

            Assert.DoesNotContain(_server.Requests, r => r.Path == "/api/stats");
            Assert.Contains(_log, line => line.StartsWith("Stats: off, your account doesn't have the Stats API flag"));
        }

        /// <summary>A GuildChat addon folder, with its two data files.</summary>
        private static TempFolder GuildChatFolder()
        {
            var folder = new TempFolder();
            folder.Write("main.lua", "");
            folder.Write("guild.txt", "{ guild = \"Tell No Tales\", }");
            Directory.CreateDirectory(Path.Combine(folder.Path, ".data"));
            File.WriteAllText(Path.Combine(folder.Path, ".data", "logguild.dat"), "{\r\n    guild = \"Tell No Tales\",\r\n}");
            File.WriteAllText(Path.Combine(folder.Path, ".data", "chatlog.dat"), "{ { message = \"hello\", time = \"1798140801\", speaker = \"Ooai\", }, }");
            return folder;
        }

        [Fact]
        public async Task UploadsGuildChatEvery5Seconds()
        {
            using var chat = GuildChatFolder();
            StatusIs(() => FakePlayerDbServer.Status(true, "guildchat"));
            var engine = Engine();

            var (problem, firstRuns) = engine.Start(Input() with { ChatFolder = chat.Path }, false, false);
            await firstRuns;

            Assert.Null(problem);
            var request = Assert.Single(_server.Requests, r => r.Path == "/api/guildchat");
            Assert.Null(request.Rejection);
            Assert.Equal(2, request.Blobs.Count);
            Assert.Equal(["chatlog.dat", "logguild.dat"], engine.Settings.ChatSyncedFiles.Keys.Order());
            Assert.Equal(chat.Path, engine.Settings.ChatFolder);
            Assert.Equal(TimeSpan.FromSeconds(5), engine.Jobs.Single(j => j.Name == "GuildChat").NextWait());
        }

        [Fact]
        public async Task SendsNoGuildChatWithoutTheGuildChatFlag()
        {
            using var chat = GuildChatFolder();
            StatusIs(() => FakePlayerDbServer.Status(true, "players"));
            var engine = Engine();

            var (_, firstRuns) = engine.Start(Input() with { ChatFolder = chat.Path }, false, false);
            await firstRuns;

            Assert.DoesNotContain(_server.Requests, r => r.Path == "/api/guildchat");
            Assert.Contains(_log, line => line.StartsWith("GuildChat: off, your account doesn't have the GuildChat API flag"));
        }

        [Fact]
        public async Task UploadsRaidsDbInstancesToTheirOwnEndpoint()
        {
            var instances = Path.Combine(_raidsDb.Path, "Instances");
            Directory.CreateDirectory(instances);
            File.WriteAllText(Path.Combine(instances, "1792312031.dat"), "{ addon_version = \"1.4.0\", zone_name = \"Hasla\", }");
            var engine = Engine();

            var (problem, firstRuns) = engine.Start(Input(_raidsDb.Path), false, false);
            await firstRuns;

            Assert.Null(problem);
            var request = Assert.Single(_server.Requests, r => r.Path == "/api/instances");
            Assert.Null(request.Rejection);
            Assert.Contains("zone_name", Assert.Single(request.Blobs.Select(System.Text.Encoding.UTF8.GetString)));
            Assert.Contains(_log, line => line.StartsWith("Instances: Uploaded"));
            Assert.Single(engine.Settings.InstanceSyncedFiles);
            Assert.Empty(engine.Settings.RaidSyncedFiles);
        }

        [Fact]
        public async Task ARaidsDbFolderWithOnlyInstancesIsTaken()
        {
            Directory.Delete(Path.Combine(_raidsDb.Path, "Raids"));
            Directory.CreateDirectory(Path.Combine(_raidsDb.Path, "Instances"));
            var engine = Engine();

            var (problem, firstRuns) = engine.Start(Input(_raidsDb.Path), false, false);
            await firstRuns;

            Assert.Null(problem);
            Assert.Contains(_log, line => line.StartsWith("Raids: skipped"));
            Assert.Contains(_log, line => line.StartsWith("Instances: watching"));
            Assert.False(engine.RaidsEnabled);
        }

        [Fact]
        public async Task SaysWhatIsWrongAndDoesNotStart()
        {
            var engine = Engine();

            var (problem, firstRuns) = engine.Start(Input() with { UserId = "nope" }, false, false);
            await firstRuns;

            Assert.Equal(InputField.UserId, problem!.Field);
            Assert.False(engine.Syncing);
            Assert.Empty(_server.Requests);
        }

        [Fact]
        public async Task ShowsEachEventsStatusAndStopsCleanly()
        {
            var engine = Engine();
            var shown = new List<string>();
            engine.StatusChanged += ev => shown.Add($"{ev.Label}: {ev.Status}");

            var (_, firstRuns) = engine.Start(Input(), false, false);
            await firstRuns;
            engine.Stop();

            Assert.Contains(shown, s => s.StartsWith("Players: Checking for changes"));
            Assert.Contains(shown, s => s.StartsWith("Players: Last checked"));
            // Under the bar: how long ago, counting up.
            var players = engine.Jobs.Single(j => j.Name == "Players");
            Assert.Equal("Checked just now", players.StatusAt(players.LastChecked!.Value));
            Assert.Equal("Checked 12 s ago", players.StatusAt(players.LastChecked!.Value.AddSeconds(12.9)));
            Assert.Equal("Checked 3 min ago", players.StatusAt(players.LastChecked!.Value.AddMinutes(3.5)));
            Assert.Equal("Checked 1 h 5 min ago", players.StatusAt(players.LastChecked!.Value.AddMinutes(65)));
            Assert.False(engine.Syncing);
            Assert.Equal("Stopped", _log[^1]);
            Assert.All(engine.Scheduled.Where(e => e.Enabled), e => Assert.InRange(e.Fraction(DateTime.Now), 0.5, 1.0));
        }

        [Fact]
        public async Task AServerErrorFailsWithBackoff()
        {
            var engine = Engine();
            _server.Respond = _ => Reply.Text("down for maintenance", 503);

            var (_, firstRuns) = engine.Start(Input(), false, false);
            await firstRuns;

            var players = engine.Jobs.Single(j => j.Name == "Players");
            Assert.True(players.Failing);
            Assert.Equal(1, players.FailureCount);
            Assert.Contains(_log, line => line.StartsWith("Players:") && line.Contains("retrying with backoff"));
            Assert.Contains("Failing (1x)", players.Status);
            Assert.Equal("Failing – retry in 20 s", players.StatusAt(players.DueAt.AddSeconds(-20)));
            // Clicking the row says why, what it was doing and when it next tries.
            var details = players.FailureDetails();
            Assert.Contains("503", details);
            Assert.Contains("down for maintenance", details);
            Assert.Contains(players.Url, details);
            Assert.Contains("Next try at", details);
            // The next try is the usual 30 to 45 s away or more (doubling with each failure in a row).
            Assert.True(players.DueAt - players.WaitStart >= TimeSpan.FromSeconds(30));
        }

        [Fact]
        public async Task AnswersARaidScreenshotRequest()
        {
            var capture = new FakeCapture(1920, 1080);
            var engine = Engine(capture);
            var raids = Path.Combine(_raidsDb.Path, "Raids");
            File.WriteAllText(Path.Combine(raids, "request.sht"), "{\n    raid_started = \"1792312031\",\n    id = \"1792312031-2\",\n    reason = \"end\",\n    raid_seconds = \"754\",\n}\n");

            var (_, firstRuns) = engine.Start(Input(_raidsDb.Path), raidScreenshots: true, demoOcrScreenshots: false);
            await firstRuns;

            // The watcher checks every 2 s, saves the picture and removes the request. (The upload that follows is on
            // the 30 s schedule the window's timer drives, and is the uploader's own tests' business.)
            Assert.True(await WaitFor(() => !File.Exists(Path.Combine(raids, "request.sht"))), "the request was never answered:\n" + string.Join('\n', _log));
            var saved = Path.Combine(RaidScreenshot.OutputFolder, "2026-10-18_08-27-11-2-end-t754.webp");
            Assert.True(File.Exists(saved));
            using (var codec = SKCodec.Create(saved))
            {
                Assert.Equal((1920, 1080), (codec.Info.Width, codec.Info.Height));
            }
            Assert.True(capture.Captures >= 1);
            Assert.Contains(_log, line => line.Contains("2026-10-18_08-27-11-2-end-t754.webp"));
        }

        [Fact]
        public async Task NothingIsCapturedWhileTheBoxIsUnticked()
        {
            var capture = new FakeCapture(100, 100);
            var engine = Engine(capture);
            var raids = Path.Combine(_raidsDb.Path, "Raids");
            File.WriteAllText(Path.Combine(raids, "request.sht"), "{ reason = \"end\", }");

            var (_, firstRuns) = engine.Start(Input(_raidsDb.Path), raidScreenshots: false, demoOcrScreenshots: false);
            await firstRuns;
            await Task.Delay(TimeSpan.FromSeconds(4.5), TestContext.Current.CancellationToken);

            Assert.Equal(0, capture.Captures);
            Assert.True(File.Exists(Path.Combine(raids, "request.sht")));
        }

        [Fact]
        public async Task ACaptureThatFailsIsRetriedAndLoggedOnce()
        {
            var capture = new FakeCapture(100, 100, "the game window is minimised");
            var engine = Engine(capture);
            var raids = Path.Combine(_raidsDb.Path, "Raids");
            File.WriteAllText(Path.Combine(raids, "request.sht"), "{ reason = \"end\", }");

            var (_, firstRuns) = engine.Start(Input(_raidsDb.Path), raidScreenshots: true, demoOcrScreenshots: false);
            await firstRuns;
            Assert.True(await WaitFor(() => capture.Captures >= 2), "the capture wasn't retried");

            Assert.Single(_log, line => line.Contains("the game window is minimised"));
            Assert.True(File.Exists(Path.Combine(raids, "request.sht")));
        }

        [Fact]
        public async Task AnswersADemoOcrRequest()
        {
            var demos = Path.Combine(_playerDb.Path, "Demos");
            Directory.CreateDirectory(demos);
            File.WriteAllText(Path.Combine(demos, "request.dat"), "{ status = true, }");
            // Written after the request and kept fresh, as the addon does while a request is open.
            File.WriteAllText(Path.Combine(demos, "location.dat"),
                "{ location = { deg_lat = 16, min_lat = 10, sec_lat = 20, latitude = \"S\", deg_long = 9, min_long = 41, sec_long = 2, longitude = \"W\", }, }");
            var engine = Engine(new FakeCapture(DemoOcr.DefaultSize.Width, DemoOcr.DefaultSize.Height));

            var (_, firstRuns) = engine.Start(Input(), raidScreenshots: false, demoOcrScreenshots: true);
            await firstRuns;
            using var keepFresh = new Timer(_ => File.SetLastWriteTimeUtc(Path.Combine(demos, "location.dat"), DateTime.UtcNow), null, 0, 500);

            Assert.True(await WaitFor(() => File.ReadAllText(Path.Combine(demos, "request.dat")).Contains("status = false")),
                "the request was never answered:\n" + string.Join('\n', _log));
            Assert.True(await WaitFor(() => _server.Requests.Any(r => r.Path == DemoOcrUploader.EndpointPath), 30),
                "the screenshot was never uploaded:\n" + string.Join('\n', _log));
            Assert.Contains(_log, line => line.Contains("16° 10' 20\" S, 9° 41' 2\" W"));
        }

        [Fact]
        public async Task TakesDemoOcrScreenshotsAtTheSizePicked()
        {
            var demos = Path.Combine(_playerDb.Path, "Demos");
            Directory.CreateDirectory(demos);
            File.WriteAllText(Path.Combine(demos, "request.dat"), "{ status = true, }");
            File.WriteAllText(Path.Combine(demos, "location.dat"),
                "{ location = { deg_lat = 16, min_lat = 10, sec_lat = 20, latitude = \"S\", deg_long = 9, min_long = 41, sec_long = 2, longitude = \"W\", }, }");
            var capture = new FakeCapture(1920, 1080);
            var engine = Engine(capture);
            engine.DemoOcrSize = new ScreenSize(3440, 1440);
            Assert.Equal("3440x1440", engine.Settings.DemoOcrSize);

            var (_, firstRuns) = engine.Start(Input(), raidScreenshots: false, demoOcrScreenshots: true);
            await firstRuns;
            using var keepFresh = new Timer(_ => File.SetLastWriteTimeUtc(Path.Combine(demos, "location.dat"), DateTime.UtcNow), null, 0, 500);

            // A 1920x1080 game while 3440x1440 is picked: turned away, and the request kept.
            Assert.True(await WaitFor(() => capture.Captures >= 2), "the capture wasn't retried");
            Assert.Single(_log, line => line.Contains("the game window is 1920x1080, it needs to be 3440x1440"));
            Assert.Contains("status = true", File.ReadAllText(Path.Combine(demos, "request.dat")));

            // Picking 1920x1080 while syncing takes it from the next try.
            engine.DemoOcrSize = DemoOcr.SizeFrom("1920x1080");
            Assert.True(await WaitFor(() => File.ReadAllText(Path.Combine(demos, "request.dat")).Contains("status = false")),
                "the request was never answered:\n" + string.Join('\n', _log));
            Assert.True(await WaitFor(() => _server.Requests.Any(r => r.Path == DemoOcrUploader.EndpointPath), 30),
                "the screenshot was never uploaded:\n" + string.Join('\n', _log));
            var request = _server.Requests.Last(r => r.Path == DemoOcrUploader.EndpointPath);
            using var sent = SKBitmap.Decode(Assert.Single(request.Blobs));
            Assert.Equal((1920, 1080), (sent.Width, sent.Height));
        }

        [Fact]
        public async Task OnLinuxAWrongSizeBlamesTheScreenNotTheGame()
        {
            var demos = Path.Combine(_playerDb.Path, "Demos");
            Directory.CreateDirectory(demos);
            File.WriteAllText(Path.Combine(demos, "request.dat"), "{ status = true, }");
            File.WriteAllText(Path.Combine(demos, "location.dat"),
                "{ location = { deg_lat = 16, min_lat = 10, sec_lat = 20, latitude = \"S\", deg_long = 9, min_long = 41, sec_long = 2, longitude = \"W\", }, }");
            // An ultrawide screen picked under Capture, while the default 2560x1440 is the size needed.
            byte[] screen;
            using (var bitmap = new SKBitmap(3440, 1440))
            {
                bitmap.Erase(new SKColor(40, 90, 150));
                using var data = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 100);
                screen = data.ToArray();
            }
            var runner = new FakeRunner((program, _) => program == "maim" ? FakeRunner.Ok(screen) : null);
            var engine = Engine(new LinuxScreenCapture(runner, () => new CaptureArea(1920, 0, 3440, 1440), name => name == "DISPLAY" ? ":0" : null));

            var (_, firstRuns) = engine.Start(Input(), raidScreenshots: false, demoOcrScreenshots: true);
            await firstRuns;
            using var keepFresh = new Timer(_ => File.SetLastWriteTimeUtc(Path.Combine(demos, "location.dat"), DateTime.UtcNow), null, 0, 500);

            Assert.True(await WaitFor(() => _log.Any(line => line.Contains("Demo OCR requested but"))), "nothing was logged:\n" + string.Join('\n', _log));
            var line = Assert.Single(_log, line => line.Contains("Demo OCR requested but"));
            Assert.Contains("the screen picked under Capture is 3440x1440, it needs to be 2560x1440", line);
            Assert.Contains("the whole screen is captured, not the game window", line);
            Assert.Contains("status = true", File.ReadAllText(Path.Combine(demos, "request.dat")));
        }

        [Fact]
        public async Task OnLinuxTheWholeDesktopPickedSaysToPickAScreen()
        {
            var demos = Path.Combine(_playerDb.Path, "Demos");
            Directory.CreateDirectory(demos);
            File.WriteAllText(Path.Combine(demos, "request.dat"), "{ status = true, }");
            File.WriteAllText(Path.Combine(demos, "location.dat"),
                "{ location = { deg_lat = 16, min_lat = 10, sec_lat = 20, latitude = \"S\", deg_long = 9, min_long = 41, sec_long = 2, longitude = \"W\", }, }");
            // Several screens side by side, all taken at once.
            byte[] desktop;
            using (var bitmap = new SKBitmap(6000, 1440))
            {
                bitmap.Erase(new SKColor(40, 90, 150));
                using var data = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 100);
                desktop = data.ToArray();
            }
            var runner = new FakeRunner((program, _) => program == "maim" ? FakeRunner.Ok(desktop) : null);
            var engine = Engine(new LinuxScreenCapture(runner, () => null, name => name == "DISPLAY" ? ":0" : null));

            var (_, firstRuns) = engine.Start(Input(), raidScreenshots: false, demoOcrScreenshots: true);
            await firstRuns;
            using var keepFresh = new Timer(_ => File.SetLastWriteTimeUtc(Path.Combine(demos, "location.dat"), DateTime.UtcNow), null, 0, 500);

            Assert.True(await WaitFor(() => _log.Any(line => line.Contains("Demo OCR requested but"))), "nothing was logged:\n" + string.Join('\n', _log));
            var line = Assert.Single(_log, line => line.Contains("Demo OCR requested but"));
            Assert.Contains("Capture is set to the whole desktop (all screens, 6000x1440), it needs to be one screen of 2560x1440", line);
            Assert.Contains("pick the screen the game is on", line);
        }

        [Theory]
        [InlineData("2560x1440", 2560, 1440)]
        [InlineData("1920x1080", 1920, 1080)]
        [InlineData(" 3440X1440 ", 3440, 1440)]
        [InlineData("1280x720", 2560, 1440)]
        [InlineData("", 2560, 1440)]
        [InlineData(null, 2560, 1440)]
        public void ADemoOcrSizeNotOfferedIsTheDefault(string? text, int width, int height)
        {
            Assert.Equal(new ScreenSize(width, height), DemoOcr.SizeFrom(text));
            Assert.Equal(DemoOcr.DefaultSize.ToString(), new AppSettings().DemoOcrSize);
        }

        [Fact]
        public async Task ClearsTheAddonsDataAndForgetsWhatWasSynced()
        {
            var engine = Engine();
            var (_, firstRuns) = engine.Start(Input(), false, false);
            await firstRuns;
            engine.Stop();
            Assert.NotEmpty(engine.Settings.SyncedFiles);

            // the addon's file index stays, so it keeps track of what it writes after
            File.WriteAllText(Path.Combine(_playerDb.Path, "Players", "_files.dat"), "{ \"PlayerDB/Players/ab.dat\", }");
            File.WriteAllText(Path.Combine(_playerDb.Path, "Players", "_count.dat"), "{ players = \"1\", }");
            var plan = engine.PlanClear(Input());
            var folder = Assert.Single(plan);
            Assert.Equal(["_count.dat", "ab.dat"], folder.Files.Select(Path.GetFileName).Order());

            // The Trash or Recycle Bin is the user's own; only the failure path is exercised for real.
            foreach (var file in folder.Files)
            {
                File.Delete(file);
            }
            var result = engine.Clear(plan);

            Assert.Equal(0, result.Cleared);
            Assert.Equal(2, result.Failed.Count);
            Assert.Empty(engine.Settings.SyncedFiles);
        }

        /// <summary>The fake server's /api/status answers with <paramref name="status"/>; everything else as usual.</summary>
        private void StatusIs(Func<Reply> status) => _server.Respond = r => r.Path == ApiAccess.EndpointPath ? status() : null;

        [Fact]
        public async Task TurnsOffWhatTheAccountsApiFlagsDont()
        {
            StatusIs(() => FakePlayerDbServer.Status(true, "raids"));
            var engine = Engine();
            int changed = 0;
            engine.AccessChanged += () => changed++;

            var (_, firstRuns) = engine.Start(Input(_raidsDb.Path), false, false);
            await firstRuns;

            // asked for first, and nothing it doesn't allow sent
            Assert.Equal(ApiAccess.EndpointPath, _server.Requests[0].Path);
            Assert.DoesNotContain(_server.Requests, r => r.Path == "/api/players");
            Assert.Contains(_server.Requests, r => r.Path == RaidIgnoreList.EndpointPath);
            var players = engine.Jobs.Single(j => j.Name == "Players");
            Assert.True(players.Available);
            Assert.False(players.Enabled);
            Assert.True(engine.Jobs.Single(j => j.Name == "Raids").Enabled);
            Assert.Contains(_log, line => line.StartsWith("Players: off, your account doesn't have the Players API flag"));
            // only what has its folder is mentioned
            Assert.DoesNotContain(_log, line => line.StartsWith("Regrades: off"));
            Assert.Equal(1, changed);
            Assert.True(engine.Access.Known);
        }

        [Fact]
        public async Task TurnsBackOnWhenTheFlagIs()
        {
            StatusIs(() => FakePlayerDbServer.Status(true));
            var engine = Engine();
            var (_, firstRuns) = engine.Start(Input(), false, false);
            await firstRuns;
            Assert.DoesNotContain(_server.Requests, r => r.Path == "/api/players");

            StatusIs(() => FakePlayerDbServer.Status(true, "players"));
            var access = engine.Tasks.Single(t => t.Label == "API access");
            access.WaitUntil(DateTime.Now);
            engine.Tick();

            Assert.True(await WaitFor(() =>
            {
                engine.Tick();
                return _server.Requests.Any(r => r.Path == "/api/players");
            }));
            Assert.Contains(_log, line => line == "Players: on again, your account now has the Players API flag");
        }

        [Fact]
        public async Task SendsNothingWhileApiAccessIsOff()
        {
            StatusIs(() => FakePlayerDbServer.Status(false));
            var engine = Engine();

            var (_, firstRuns) = engine.Start(Input(_raidsDb.Path), false, false);
            await firstRuns;

            Assert.Equal([ApiAccess.EndpointPath], _server.Requests.Select(r => r.Path));
            Assert.Contains(_log, line => line.StartsWith("API access is off for your account"));
            Assert.DoesNotContain(_log, line => line.Contains(": off, "));
            // still asked for, to see when it's back on
            Assert.Equal(["API access"], engine.Scheduled.Where(e => e.Enabled).Select(e => e.Label));
        }

        [Fact]
        public async Task TriesEverythingWithoutTheFlags()
        {
            // A server from before /api/status: everything is allowed, and that isn't a failure.
            StatusIs(() => Reply.Text("Not Found", 404));
            var engine = Engine();

            var (_, firstRuns) = engine.Start(Input(), false, false);
            await firstRuns;

            Assert.Single(_server.Requests, r => r.Path == "/api/players");
            Assert.False(engine.Tasks.Single(t => t.Label == "API access").Failing);
            Assert.False(engine.Access.Known);

            // One that can't answer: everything is tried, and the check fails until it can.
            engine.Stop();
            StatusIs(() => Reply.Text("down for maintenance", 503));
            engine.Settings.SyncedFiles.Clear();
            (_, firstRuns) = engine.Start(Input(), false, false);
            await firstRuns;

            Assert.Equal(2, _server.Requests.Count(r => r.Path == "/api/players"));
            Assert.True(engine.Tasks.Single(t => t.Label == "API access").Failing);
            Assert.Contains(_log, line => line.StartsWith("API access: couldn't check the account's API flags: 503"));
        }

        [Fact]
        public async Task DoesNotRebuildWithoutTheRebuildFlag()
        {
            StatusIs(() => FakePlayerDbServer.Status(true, "players"));
            var engine = Engine();

            var (plan, error) = await engine.PlanRebuildAsync(Input(), TestContext.Current.CancellationToken);

            Assert.Null(plan);
            Assert.StartsWith("Your account doesn't have the Rebuild API flag", error);
            Assert.DoesNotContain(_server.Requests, r => r.Path == PlayerRebuild.EndpointPath);
        }
    }
}
