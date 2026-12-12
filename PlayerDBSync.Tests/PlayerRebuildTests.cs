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
                gear_score = 1405, level = 55, heir_level = 3, first_seen = 1797000000, last_seen = 1797032192, info_seen = 1797030000,
            },
            new { name = "Mae", level = 10, last_seen = 1797000001 },
            new { name = "Ab \"Quote\"", level = 1, heir_level = 0 },
            new { name = "Élise", level = 1 },
        ];

        public PlayerRebuildTests()
        {
            _playerDb.Write("main.lua", "local PlayerDB = {\n\tname = \"PlayerDB\",\n\tversion = \"3.3.0\",\n}\n");
            Directory.CreateDirectory(PlayersFolder);
            _server.Respond = r => r.Path == PlayerRebuild.EndpointPath ? Reply.Json(new { addon_version = "3.2.0", players = Players }) : null;
        }

        public void Dispose()
        {
            _engine?.Stop();
            _engine?.Dispose();
            _server.Dispose();
            _playerDb.Dispose();
        }

        private string PlayersFolder => Path.Combine(_playerDb.Path, "Players");

        private string Read(string name) => File.ReadAllText(Path.Combine(PlayersFolder, name));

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
        public async Task DownloadsThePlayersSignedWithNothingButTheCredentials()
        {
            var (players, version, error) = await PlayerRebuild.DownloadAsync(_server.Url(PlayerRebuild.EndpointPath),
                FakePlayerDbServer.Credentials, TestContext.Current.CancellationToken);

            Assert.Null(error);
            Assert.Equal("3.2.0", version);
            Assert.Equal(["Madpeter", "Mae", "Ab \"Quote\"", "Élise"], players!.Select(p => p.Name));
            Assert.Equal(1405, players![0].GearScore);
            var request = Assert.Single(_server.Requests);
            Assert.Null(request.Rejection);
            Assert.Equal(["secret", "unixtime", "userid"], request.Body.EnumerateObject().Select(p => p.Name).Order());
        }

        [Fact]
        public async Task AReplyWithoutPlayersOrTurnedAwayIsAnError()
        {
            var ct = TestContext.Current.CancellationToken;
            _server.Respond = _ => Reply.Json(new { items = Array.Empty<string>() });
            Assert.Equal("the server's reply had no players list",
                (await PlayerRebuild.DownloadAsync(_server.Url(PlayerRebuild.EndpointPath), FakePlayerDbServer.Credentials, ct)).Error);

            _server.Respond = null;
            _server.ExpectedApiKey = "a different key";
            Assert.StartsWith("418", (await PlayerRebuild.DownloadAsync(_server.Url(PlayerRebuild.EndpointPath), FakePlayerDbServer.Credentials, ct)).Error);
        }

        [Fact]
        public void WritesTheAddonsLuaTablesEveryValueAString()
        {
            var files = PlayerRebuild.Files(
            [
                new() { Name = "Madpeter", Guild = "Test Guild", GearScore = 1405, Level = 55, HeirLevel = 3, FirstSeen = 10, LastSeen = 30, InfoSeen = 20 },
                new() { Name = "Mae", Level = 10, LastSeen = 40 },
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
                "        last_seen = \"30\",\r\n" +
                "        info_seen = \"20\",\r\n" +
                "        addon_version = \"3.3.0\",\r\n" +
                "    },\r\n" +
                "    {\r\n" +
                "        name = \"Mae\",\r\n" +
                "        level = \"10\",\r\n" +
                "        heir_level = \"0\",\r\n" +
                "        last_seen = \"40\",\r\n" +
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
        public async Task RebuildsThePlayersFolderAndCountsItAsUploaded()
        {
            var engine = Engine();

            var (plan, error) = await engine.PlanRebuildAsync(Input(), TestContext.Current.CancellationToken);
            Assert.Null(error);
            Assert.Empty(plan!.OldFiles);
            Assert.Equal(0, plan.Unsynced);
            // stamped as the installed addon stamps its entries
            Assert.Equal("3.3.0", plan.AddonVersion);

            var result = engine.Rebuild(plan);

            Assert.Empty(result.Failed);
            Assert.Equal(4, result.Players);
            Assert.Equal(["_count.dat", "_files.dat", "_other.dat", "ab.dat", "ma.dat"], Directory.EnumerateFiles(PlayersFolder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            Assert.Contains("name = \"Madpeter\",", Read("ma.dat"));
            Assert.Contains("name = \"Élise\",", Read("_other.dat"));
            Assert.Contains("players = \"4\",", Read("_count.dat"));
            Assert.Equal(["_other.dat", "ab.dat", "ma.dat"], engine.Settings.SyncedFiles.Keys.Order(StringComparer.Ordinal));

            // the server has them already: starting to sync uploads none of them
            var (_, firstRuns) = engine.Start(Input(), false, false);
            await firstRuns;
            Assert.DoesNotContain(_server.Requests, r => r.Path == "/api/players");
        }

        [Fact]
        public async Task WarnsOfFilesNotUploadedYetAndReplacesThem()
        {
            File.WriteAllText(Path.Combine(PlayersFolder, "zz.dat"), "{ { name = \"Zz\", }, }");
            File.WriteAllText(Path.Combine(PlayersFolder, "_count.dat"), "{ players = \"1\", }");
            var engine = Engine();

            var (plan, _) = await engine.PlanRebuildAsync(Input(), TestContext.Current.CancellationToken);

            Assert.Equal(["_count.dat", "zz.dat"], plan!.OldFiles.Select(Path.GetFileName).Order());
            Assert.Equal(1, plan.Unsynced);
            Assert.Contains("1 file there has changes that haven't been uploaded yet", PlayerRebuild.Describe(plan));

            // The Trash or Recycle Bin is the user's own; only the failure path is exercised for real.
            foreach (var file in plan.OldFiles)
            {
                File.Delete(file);
            }
            var result = engine.Rebuild(plan);

            Assert.Equal(2, result.Failed.Count);
            Assert.False(File.Exists(Path.Combine(PlayersFolder, "zz.dat")));
            Assert.Contains("players = \"4\",", Read("_count.dat"));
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
        }

        [Fact]
        public async Task NeedsThePlayerDbFolder()
        {
            var (plan, error) = await Engine().PlanRebuildAsync(Input() with { AddonFolder = "" }, TestContext.Current.CancellationToken);

            Assert.Null(plan);
            Assert.Equal("Select the PlayerDB addon folder to rebuild its Players folder.", error);
            Assert.Empty(_server.Requests);
        }
    }
}
