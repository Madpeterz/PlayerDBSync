using System.Text.Json;
using System.Text.Json.Serialization;

namespace PlayerDBSync
{
    /// <summary>
    ///  User settings persisted to settings.json in the app's folder (%AppData%\PlayerDBSync on Windows, ~/.config/PlayerDBSync
    ///  on Linux). The API key is protected as <see cref="SecretProtector"/> says.
    /// </summary>
    internal sealed class AppSettings
    {
        // The addon folders are recognised by the marker file and their data folder.
        public const string AddonMarkerFile = "main.lua";
        public const string PlayersFolder = "Players";
        public const string ActivityFolder = "Activity";
        public const string HousesFolder = "Houses";
        public const string ForSaleFolder = "ForSale";
        public const string RegradesFolder = "Regrades";
        public const string InventoryFolder = "Inventory";
        public const string RaidsFolder = "Raids";
        public const string InstancesFolder = "Instances";
        public const string DemosFolder = "Demos";
        public const string ChatDataFolder = ".data";
        public const string DefaultUrl = "https://playerdb.blackatom.win";

        // Earlier builds stored the full players endpoint (or a wrong "/api/player" default); trimmed back to the base URL.
        private static readonly string[] OldEndpointSuffixes = { "/api/players", "/api/player" };

        /// <summary>Names a folder to keep the settings in instead of the usual one, e.g. to try the app without touching the real ones.</summary>
        public const string SettingsFolderVariable = "PLAYERDBSYNC_SETTINGS_DIR";

        public static readonly string SettingsFolder =
            Environment.GetEnvironmentVariable(SettingsFolderVariable) is { Length: > 0 } custom
                ? custom
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PlayerDBSync");
        private static readonly string SettingsPath = Path.Combine(SettingsFolder, "settings.json");

        /// <summary>
        ///  The PlayerDB addon folder, with its Players, Activity, Houses, ForSale, Regrades and Inventory (earlier builds stored its Players
        ///  subfolder; upgraded on load). The separate HomeDB and RegradeDB folders of older builds are no longer read.
        /// </summary>
        public string Folder { get; set; } = Platform.DefaultAddonFolder;
        public string RaidFolder { get; set; } = "";

        /// <summary>
        ///  The raidstats addon folder, with its Players; "" to skip it. Null until it's first saved: the one beside the
        ///  other addons is offered then (<see cref="AddonFolders.FindBeside"/>).
        /// </summary>
        public string? StatsFolder { get; set; }

        /// <summary>The GuildChat addon folder, with its .data; "" and null as for <see cref="StatsFolder"/>.</summary>
        public string? ChatFolder { get; set; }
        public string Url { get; set; } = DefaultUrl;
        public string UserId { get; set; } = "";
        public string ProtectedApiKey { get; set; } = "";

        /// <summary>Capture the game window when the RaidsDB addon writes Raids\request.sht.</summary>
        public bool RaidScreenshots { get; set; }

        /// <summary>Capture the game window when the PlayerDB addon sets Demos\request.dat, and upload it for Demo OCR.</summary>
        public bool DemoOcrScreenshots { get; set; }

        /// <summary>The game's screen size Demo OCR screenshots are taken at, one of <see cref="DemoOcr.Sizes"/> (e.g. "2560x1440").</summary>
        public string DemoOcrSize { get; set; } = DemoOcr.DefaultSize.ToString();

        /// <summary>Linux only: the screen to take screenshots of; null is the whole desktop. (Windows captures the game's window.)</summary>
        public CaptureArea? CaptureArea { get; set; }

        /// <summary>
        ///  What was last uploaded for each file, keyed by file name.
        ///  Only valid for the folder/url/user it was recorded against (see <see cref="SyncTarget"/>).
        /// </summary>
        public Dictionary<string, SyncRecord> SyncedFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string SyncTarget { get; set; } = "";

        /// <summary>As <see cref="SyncedFiles"/>/<see cref="SyncTarget"/>, for the PlayerDB Activity folder (PlayerDB 4.0.0+).</summary>
        public Dictionary<string, SyncRecord> ActivitySyncedFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string ActivitySyncTarget { get; set; } = "";

        /// <summary>As <see cref="SyncedFiles"/>/<see cref="SyncTarget"/>, for the PlayerDB Houses folder.</summary>
        public Dictionary<string, SyncRecord> HouseSyncedFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string HouseSyncTarget { get; set; } = "";

        /// <summary>As <see cref="SyncedFiles"/>/<see cref="SyncTarget"/>, for the PlayerDB ForSale folder.</summary>
        public Dictionary<string, SyncRecord> ForSaleSyncedFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string ForSaleSyncTarget { get; set; } = "";

        /// <summary>As <see cref="SyncedFiles"/>/<see cref="SyncTarget"/>, for the PlayerDB Regrades folder.</summary>
        public Dictionary<string, SyncRecord> RegradeSyncedFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string RegradeSyncTarget { get; set; } = "";

        /// <summary>As <see cref="SyncedFiles"/>/<see cref="SyncTarget"/>, for the PlayerDB Inventory folder.</summary>
        public Dictionary<string, SyncRecord> InventorySyncedFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string InventorySyncTarget { get; set; } = "";

        /// <summary>As <see cref="SyncedFiles"/>/<see cref="SyncTarget"/>, for the RaidsDB Raids folder.</summary>
        public Dictionary<string, SyncRecord> RaidSyncedFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string RaidSyncTarget { get; set; } = "";

        /// <summary>As <see cref="SyncedFiles"/>/<see cref="SyncTarget"/>, for the RaidsDB Instances folder.</summary>
        public Dictionary<string, SyncRecord> InstanceSyncedFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string InstanceSyncTarget { get; set; } = "";

        /// <summary>As <see cref="SyncedFiles"/>/<see cref="SyncTarget"/>, for the raidstats Players folder.</summary>
        public Dictionary<string, SyncRecord> StatsSyncedFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string StatsSyncTarget { get; set; } = "";

        /// <summary>As <see cref="SyncedFiles"/>/<see cref="SyncTarget"/>, for the GuildChat .data folder.</summary>
        public Dictionary<string, SyncRecord> ChatSyncedFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string ChatSyncTarget { get; set; } = "";

        /// <summary>Legacy (hash-only) form of <see cref="SyncedFiles"/>; read for migration, never written.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? UploadedHashes { get; set; }

        public string GetApiKey()
        {
            return SecretProtector.Unprotect(ProtectedApiKey);
        }

        public void SetApiKey(string apiKey)
        {
            ProtectedApiKey = string.IsNullOrEmpty(apiKey) ? "" : SecretProtector.Protect(apiKey);
        }

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath));
                    if (settings != null)
                    {
                        settings.SyncedFiles = new(settings.SyncedFiles, StringComparer.OrdinalIgnoreCase);
                        settings.ActivitySyncedFiles = new(settings.ActivitySyncedFiles, StringComparer.OrdinalIgnoreCase);
                        settings.HouseSyncedFiles = new(settings.HouseSyncedFiles, StringComparer.OrdinalIgnoreCase);
                        settings.ForSaleSyncedFiles = new(settings.ForSaleSyncedFiles, StringComparer.OrdinalIgnoreCase);
                        settings.RegradeSyncedFiles = new(settings.RegradeSyncedFiles, StringComparer.OrdinalIgnoreCase);
                        settings.InventorySyncedFiles = new(settings.InventorySyncedFiles, StringComparer.OrdinalIgnoreCase);
                        settings.RaidSyncedFiles = new(settings.RaidSyncedFiles, StringComparer.OrdinalIgnoreCase);
                        settings.InstanceSyncedFiles = new(settings.InstanceSyncedFiles, StringComparer.OrdinalIgnoreCase);
                        settings.StatsSyncedFiles = new(settings.StatsSyncedFiles, StringComparer.OrdinalIgnoreCase);
                        settings.ChatSyncedFiles = new(settings.ChatSyncedFiles, StringComparer.OrdinalIgnoreCase);
                        if (settings.UploadedHashes != null)
                        {
                            // Size/time unknown, so the first scan re-hashes these once but won't re-upload them.
                            foreach (var (name, hash) in settings.UploadedHashes)
                            {
                                settings.SyncedFiles.TryAdd(name, new SyncRecord { Hash = hash, Size = -1 });
                            }
                            settings.UploadedHashes = null;
                        }
                        settings.Url = NormalizeBaseUrl(settings.Url);
                        var folder = settings.Folder.TrimEnd('\\', '/');
                        if (string.Equals(Path.GetFileName(folder), PlayersFolder, StringComparison.OrdinalIgnoreCase))
                        {
                            settings.Folder = Path.GetDirectoryName(folder) ?? folder;
                        }
                        return settings;
                    }
                }
            }
            catch (Exception)
            {
                // Corrupt or unreadable settings: fall back to defaults.
            }
            return new AppSettings();
        }

        /// <summary>Strips a trailing slash or an old players endpoint path, leaving the server's base URL.</summary>
        /// <summary>
        ///  The development server's host: syncing to it is asked about first. Only this host: the real server,
        ///  <see cref="DefaultUrl"/>, is under it.
        /// </summary>
        public const string DevServerHost = "blackatom.win";

        public const string DevServerWarning = "This is the dev server, are you sure this is correct?";

        /// <summary>Whether <paramref name="url"/> (with or without its https://) is on <see cref="DevServerHost"/> itself.</summary>
        public static bool IsDevServer(string url)
        {
            url = url.Trim();
            if (!url.Contains("://", StringComparison.Ordinal))
            {
                url = "https://" + url;
            }
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return false;
            }
            return uri.IdnHost.TrimEnd('.').Equals(DevServerHost, StringComparison.OrdinalIgnoreCase);
        }

        public static string NormalizeBaseUrl(string url)
        {
            url = url.Trim().TrimEnd('/');
            foreach (var suffix in OldEndpointSuffixes)
            {
                if (url.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return url[..^suffix.Length].TrimEnd('/');
                }
            }
            return url;
        }

        public void Save()
        {
            FileHelper.CreatePrivateDirectory(SettingsFolder);
            FileHelper.WriteAtomicPrivate(SettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    /// <summary>The last successful upload of one file.</summary>
    internal sealed class SyncRecord
    {
        /// <summary>SHA-256 (lowercase hex) of the uploaded contents.</summary>
        public string Hash { get; set; } = "";

        /// <summary>Size and modified time of the file as last seen with this hash; -1 when unknown.</summary>
        public long Size { get; set; } = -1;
        public DateTime LastWriteUtc { get; set; }

        /// <summary>When the upload succeeded; null for records migrated from older versions.</summary>
        public DateTime? SyncedAtUtc { get; set; }
    }
}
