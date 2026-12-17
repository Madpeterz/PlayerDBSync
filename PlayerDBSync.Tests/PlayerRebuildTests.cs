namespace PlayerDBSync.Tests
{
    public sealed class PlayerRebuildTests : IDisposable
    {
        private readonly FakePlayerDbServer _server = new();
        private readonly TempFolder _playerDb = new();
        private readonly List<string> _log = [];
        private SyncEngine? _engine;

        private static readonly object[] Players =
        [
            new
            {
                name = "Madpeter", guild = "Test Guild", faction = "Crescent Throne", side = "West", @class = "Ebonsong",
                gear_score = 1405, level = 55, heir_level = 3, first_seen = 1797000000, info_seen = 1797030000,
            },
            new { name = "Mae", level = 10, info_seen = 1797000001 },
            new { name = "Ab \"Quote\"", level = 1, heir_level = 0 },
            new { name = "Élise", level = 1 },
        ];

        private static readonly object[] Activity =
        [
            new { name = "Madpeter", last_seen = 1797032192, source = "website" },
            new { name = "Mae", last_seen = 1797000001, source = "website" },
            new { name = "Ab \"Quote\"", last_seen = 1797000002, source = "website" },
            new { name = "Élise", last_seen = 1797000003, source = "website" },
            // no time: left out
            new { name = "Nobody", source = "website" },
        ];

        public PlayerRebuildTests()
        {
            _playerDb.Write("main.lua", "local PlayerDB = {\n\tname = \"PlayerDB\",\n\tversion = \"4.0.0\",\n}\n");
            Directory.CreateDirectory(PlayersFolder);
            _server.Respond = r => r.Path == PlayerRebuild.EndpointPath ? AsTheSiteAnswers(r) : null;
        }

        /// <summary>PlayerRebuildController's answer for the kind asked for.</summary>
        private static Reply AsTheSiteAnswers(ReceivedRequest request) =>
            request.Field("kind").GetString() == "activity"
                ? Reply.Json(new { addon_version = "3.9.0", kind = "activity", activity = Activity })
                : Reply.Json(new { addon_version = "3.9.0", kind = "info", players = Players });

        public void Dispose()
        {
            _engine?.Stop();
            _engine?.Dispose();
            _server.Dispose();
            _playerDb.Dispose();
        }

        private string PlayersFolder => Path.Combine(_playerDb.Path, "Players");

        private string ActivityFolder => Path.Combine(_playerDb.Path, "Activity");

        private string Read(string name) => File.ReadAllText(Path.Combine(PlayersFolder, name));

        private string ReadActivity(string name) => File.ReadAllText(Path.Combine(ActivityFolder, name));

        private SyncInput Input() =>
            new(_playerDb.Path, "", _server.BaseUrl + "/", FakePlayerDbServer.UserId.ToString(), FakePlayerDbServer.ApiKey);

        private SyncEngine Engine()
        {
            _engine = new SyncEngine(new AppSettings(), new FakeCapture(100, 100));
            _engine.Logged += _log.Add;
            return _engine;
        }

        [Theory]
        [InlineData("Madpeter", "ma.dat")]
        [InlineData("ZED", "ze.dat")]
        [InlineData("a1b", "a1.dat")]
        [InlineData("A", "_other.dat")]
        [InlineData("Élise", "_other.dat")]
        [InlineData("x-ray", "_other.dat")]
        public void FilesPlayersByTheirFirstTwoLettersAsTheAddonDoes(string name, string file)
        {
            Assert.Equal(file, PlayerRebuild.FileFor(name));
        }

        [Fact]
        public async Task DownloadsThePlayersAndTheirActivityApartSignedWithNothingButTheCredentials()
        {
            var (players, activity, version, error) = await PlayerRebuild.DownloadAsync(_server.Url(PlayerRebuild.EndpointPath),
                FakePlayerDbServer.Credentials, TestContext.Current.CancellationToken);

            Assert.Null(error);
            Assert.Equal("3.9.0", version);
            Assert.Equal(["Madpeter", "Mae", "Ab \"Quote\"", "Élise"], players!.Select(p => p.Name));
            Assert.Equal(1405, players![0].GearScore);
            Assert.Equal(["Madpeter", "Mae", "Ab \"Quote\"", "Élise"], activity!.Select(a => a.Name));
            Assert.Equal(1797032192, activity![0].LastSeen);
            Assert.Equal("website", activity[0].Source);

            // asked once for each kind, which isn't signed
            Assert.Equal(["info", "activity"], _server.Requests.Select(r => r.Field("kind").GetString()));
            Assert.All(_server.Requests, request =>
            {
                Assert.Null(request.Rejection);
                Assert.Equal(["kind", "secret", "unixtime", "userid"], request.Body.EnumerateObject().Select(p => p.Name).Order());
            });
        }

        [Fact]
        public async Task AReplyWithoutItsListOrTurnedAwayIsAnError()
        {
            var ct = TestContext.Current.CancellationToken;
            async Task<string?> Error() => (await PlayerRebuild.DownloadAsync(_server.Url(PlayerRebuild.EndpointPath), FakePlayerDbServer.Credentials, ct)).Error;

            _server.Respond = _ => Reply.Json(new { kind = "info" });
            Assert.Equal("the server's reply had no players list", await Error());

            _server.Respond = r => r.Field("kind").GetString() == "info" ? AsTheSiteAnswers(r) : Reply.Json(new { kind = "activity" });
            Assert.Equal("the server's reply had no activity list", await Error());

            _server.Respond = null;
            _server.ExpectedApiKey = "a different key";
            Assert.StartsWith("418", await Error());
        }

        [Fact]
        public async Task ASiteThatDoesntSplitThemIsTold()
        {
            // a site from before PlayerDB 4.0.0 doesn't read kind: info and last_seen in one list
            _server.Respond = _ => Reply.Json(new { addon_version = "3.3.0", players = Players });

            var (players, _, _, error) = await PlayerRebuild.DownloadAsync(_server.Url(PlayerRebuild.EndpointPath),
                FakePlayerDbServer.Credentials, TestContext.Current.CancellationToken);

            Assert.Null(players);
            Assert.Equal("the server doesn't send players and their activity apart yet (it needs updating for PlayerDB 4.0.0)", error);
            Assert.Single(_server.Requests);
        }

        [Fact]
        public void WritesTheAddonsLuaTablesEveryValueAString()
        {
            var files = PlayerRebuild.PlayerFiles(
            [
                new() { Name = "Madpeter", Guild = "Test Guild", GearScore = 1405, Level = 55, HeirLevel = 3, FirstSeen = 10, InfoSeen = 20 },
                new() { Name = "Mae", Level = 10, InfoSeen = 40 },
                new() { Name = "Say \"hi\"", Level = 1 },
            ], "3.3.0");

            Assert.Equal(["_count.dat", "_files.dat", "ma.dat", "sa.dat"], files.Keys);
            Assert.Equal(
                "{\r\n" +
                "    {\r\n" +
                "        name = \"Madpeter\",\r\n" +
                "        guild = \"Test Guild\",\r\n" +
                "        gear_score = \"1405\",\r\n" +
                "        level = \"55\",\r\n" +
                "        heir_level = \"3\",\r\n" +
                "        first_seen = \"10\",\r\n" +
                "        info_seen = \"20\",\r\n" +
                "        addon_version = \"3.3.0\",\r\n" +
                "    },\r\n" +
                "    {\r\n" +
                "        name = \"Mae\",\r\n" +
                "        level = \"10\",\r\n" +
                "        heir_level = \"0\",\r\n" +
                "        info_seen = \"40\",\r\n" +
                "        addon_version = \"3.3.0\",\r\n" +
                "    },\r\n" +
                "}\r\n",
                files["ma.dat"]);
            Assert.Contains("name = \"Say \\\"hi\\\"\",", files["sa.dat"]);
            Assert.Equal("{\r\n    \"PlayerDB/Players/ma.dat\",\r\n    \"PlayerDB/Players/sa.dat\",\r\n}\r\n", files["_files.dat"]);
            Assert.Equal("{\r\n    players = \"3\",\r\n    addon_version = \"3.3.0\",\r\n}\r\n", files["_count.dat"]);
        }

        [Fact]
        public void WritesTheActivityAsTheAddonsActivityEntries()
        {
            var files = PlayerRebuild.ActivityFiles(
            [
                new() { Name = "Mae", LastSeen = 40, Source = "website" },
                new() { Name = "Madpeter", LastSeen = 30, Source = "website" },
                new() { Name = "Élise", LastSeen = 50, Source = "website" },
            ], "4.0.0");

            // no _count.dat: the addon keeps none for its Activity folder
            Assert.Equal(["_files.dat", "_other.dat", "ma.dat"], files.Keys);
            Assert.Equal(
                "{\r\n" +
                "    {\r\n" +
                "        name = \"Madpeter\",\r\n" +
                "        last_seen = \"30\",\r\n" +
                "        source = \"website\",\r\n" +
                "        addon_version = \"4.0.0\",\r\n" +
                "    },\r\n" +
                "    {\r\n" +
                "        name = \"Mae\",\r\n" +
                "        last_seen = \"40\",\r\n" +
                "        source = \"website\",\r\n" +
                "        addon_version = \"4.0.0\",\r\n" +
                "    },\r\n" +
                "}\r\n",
                files["ma.dat"]);
            Assert.Equal("{\r\n    \"PlayerDB/Activity/_other.dat\",\r\n    \"PlayerDB/Activity/ma.dat\",\r\n}\r\n", files["_files.dat"]);
        }

        [Fact]
        public async Task RebuildsThePlayersAndActivityFoldersAndCountsThemAsUploaded()
        {
            var engine = Engine();

            var (plan, error) = await engine.PlanRebuildAsync(Input(), TestContext.Current.CancellationToken);
            Assert.Null(error);
            Assert.Empty(plan!.OldFiles);
            Assert.Equal(0, plan.Unsynced);
            // stamped as the installed addon stamps its entries
            Assert.Equal("4.0.0", plan.AddonVersion);

            var result = engine.Rebuild(plan);

            Assert.Empty(result.Failed);
            Assert.Equal(4, result.Players);
            Assert.Equal(9, result.Written);
            Assert.Equal(["_count.dat", "_files.dat", "_other.dat", "ab.dat", "ma.dat"], Directory.EnumerateFiles(PlayersFolder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            Assert.Contains("name = \"Madpeter\",", Read("ma.dat"));
            Assert.DoesNotContain("last_seen", Read("ma.dat"));
            Assert.Contains("name = \"Élise\",", Read("_other.dat"));
            Assert.Contains("players = \"4\",", Read("_count.dat"));
            Assert.Equal(["_other.dat", "ab.dat", "ma.dat"], engine.Settings.SyncedFiles.Keys.Order(StringComparer.Ordinal));

            Assert.Equal(["_files.dat", "_other.dat", "ab.dat", "ma.dat"], Directory.EnumerateFiles(ActivityFolder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            Assert.Contains("last_seen = \"1797032192\",", ReadActivity("ma.dat"));
            Assert.Contains("addon_version = \"4.0.0\",", ReadActivity("ma.dat"));
            Assert.DoesNotContain("Nobody", string.Concat(Directory.EnumerateFiles(ActivityFolder).Select(File.ReadAllText)));
            Assert.Equal(["_other.dat", "ab.dat", "ma.dat"], engine.Settings.ActivitySyncedFiles.Keys.Order(StringComparer.Ordinal));

            // the server has them already: starting to sync uploads none of them
            var (_, firstRuns) = engine.Start(Input(), false, false);
            await firstRuns;
            Assert.DoesNotContain(_server.Requests, r => r.Path is "/api/players" or "/api/activity");
        }

        [Fact]
        public async Task WarnsOfFilesNotUploadedYetAndReplacesThem()
        {
            File.WriteAllText(Path.Combine(PlayersFolder, "zz.dat"), "{ { name = \"Zz\", }, }");
            File.WriteAllText(Path.Combine(PlayersFolder, "_count.dat"), "{ players = \"1\", }");
            Directory.CreateDirectory(ActivityFolder);
            File.WriteAllText(Path.Combine(ActivityFolder, "zz.dat"), "{ { name = \"Zz\", last_seen = \"1\", source = \"chat\", }, }");
            var engine = Engine();

            var (plan, _) = await engine.PlanRebuildAsync(Input(), TestContext.Current.CancellationToken);

            Assert.Equal(["_count.dat", "zz.dat", "zz.dat"], plan!.OldFiles.Select(Path.GetFileName).Order());
            Assert.Equal(2, plan.Unsynced);
            Assert.Contains("The 3 files in those folders now will be moved", PlayerRebuild.Describe(plan));
            Assert.Contains("2 files there have changes that haven't been uploaded yet", PlayerRebuild.Describe(plan));

            // The Trash or Recycle Bin is the user's own; only the failure path is exercised for real.
            foreach (var file in plan.OldFiles)
            {
                File.Delete(file);
            }
            var result = engine.Rebuild(plan);

            Assert.Equal(3, result.Failed.Count);
            Assert.False(File.Exists(Path.Combine(PlayersFolder, "zz.dat")));
            Assert.False(File.Exists(Path.Combine(ActivityFolder, "zz.dat")));
            Assert.Contains("players = \"4\",", Read("_count.dat"));
            Assert.Contains("name = \"Madpeter\",", ReadActivity("ma.dat"));
        }

        [Fact]
        public async Task OnlyWhileNotSyncing()
        {
            var engine = Engine();
            var ct = TestContext.Current.CancellationToken;
            var (plan, _) = await engine.PlanRebuildAsync(Input(), ct);
            var (_, firstRuns) = engine.Start(Input(), false, false);
            await firstRuns;
            int requests = _server.Requests.Count;

            Assert.Equal((null, "Stop syncing first."), await engine.PlanRebuildAsync(Input(), ct));
            Assert.Equal(requests, _server.Requests.Count);
            Assert.Equal(0, engine.Rebuild(plan!).Written);
            Assert.False(File.Exists(Path.Combine(PlayersFolder, "ma.dat")));
            Assert.False(Directory.Exists(ActivityFolder));
        }

        [Fact]
        public async Task NeedsThePlayerDbFolder()
        {
            var (plan, error) = await Engine().PlanRebuildAsync(Input() with { AddonFolder = "" }, TestContext.Current.CancellationToken);

            Assert.Null(plan);
            Assert.Equal("Select the PlayerDB addon folder to rebuild its Players and Activity folders.", error);
            Assert.Empty(_server.Requests);
        }
    }
}
