namespace PlayerDBSync
{
    /// <summary>The settings as typed in, before they're checked.</summary>
    internal sealed record SyncInput(string AddonFolder, string RaidFolder, string Url, string UserId, string ApiKey, string StatsFolder = "", string ChatFolder = "")
    {
        /// <summary>The folder typed in for <paramref name="addon"/>; "" if none.</summary>
        public string FolderOf(Addon addon) =>
            (addon == AddonFolders.RaidsDb ? RaidFolder : addon == AddonFolders.RaidStats ? StatsFolder : addon == AddonFolders.GuildChat ? ChatFolder : AddonFolder).Trim();
    }

    /// <summary>
    ///  An addon whose data is synced: the folders it keeps data in (each is synced if it's there) and, where main.lua and
    ///  those could be another addon's, a file only it has.
    /// </summary>
    internal sealed record Addon(string Name, string[] DataFolders, string? OwnFile = null);

    /// <summary>The box a problem is in.</summary>
    internal enum InputField { AddonFolder, RaidFolder, StatsFolder, ChatFolder, Url, UserId, ApiKey }

    internal sealed record InputProblem(string Message, InputField Field);

    /// <summary>Recognising the addons' folders, and checking the settings that name them.</summary>
    internal static class AddonFolders
    {
        // The PlayerDB addon keeps players, their activity (from 4.0.0), houses, houses for sale, regrades (once RegradeDB) and inventory side by side.
        public static readonly Addon PlayerDb = new("PlayerDB",
            [AppSettings.PlayersFolder, AppSettings.ActivityFolder, AppSettings.HousesFolder, AppSettings.ForSaleFolder, AppSettings.RegradesFolder, AppSettings.InventoryFolder]);

        // RaidsDB keeps raids and (from 1.4.0) instances side by side.
        public static readonly Addon RaidsDb = new("RaidsDB", [AppSettings.RaidsFolder, AppSettings.InstancesFolder]);

        // raidstats logs raid members' stats in a Players folder, as PlayerDB does its players; statlog.lua tells them apart.
        public static readonly Addon RaidStats = new("raidstats", [AppSettings.PlayersFolder], OwnFile: "statlog.lua");

        // GuildChat keeps the last guild chat messages, and the guild they're from, in .data; guild.txt names the guild to record.
        public static readonly Addon GuildChat = new("GuildChat", [AppSettings.ChatDataFolder], OwnFile: "guild.txt");

        private static readonly Addon[] All = [PlayerDb, RaidsDb, RaidStats, GuildChat];

        /// <summary>
        ///  True if <paramref name="path"/> has the addon marker file, at least one of <paramref name="addon"/>'s data folders
        ///  and its own file (if it has one), and isn't another addon's folder.
        /// </summary>
        public static bool IsAddonFolder(string path, Addon addon) =>
            File.Exists(Path.Combine(path, AppSettings.AddonMarkerFile))
            && addon.DataFolders.Any(d => Directory.Exists(Path.Combine(path, d)))
            && (addon.OwnFile == null || File.Exists(Path.Combine(path, addon.OwnFile)))
            && OtherAddon(path, addon) == null;

        /// <summary>The addon other than <paramref name="addon"/> whose own file is in <paramref name="path"/>, if any.</summary>
        private static Addon? OtherAddon(string path, Addon addon) =>
            All.FirstOrDefault(a => a != addon && a.OwnFile != null && File.Exists(Path.Combine(path, a.OwnFile)));

        /// <summary>
        ///  <paramref name="addon"/>'s folder beside one of <paramref name="addonFolders"/> (the game keeps every addon in one
        ///  folder), to fill in while none was ever set; "" if there is none.
        /// </summary>
        public static string FindBeside(Addon addon, params string[] addonFolders)
        {
            foreach (var folder in addonFolders)
            {
                var parent = Path.GetDirectoryName(folder.Trim().TrimEnd('\\', '/'));
                if (string.IsNullOrEmpty(parent))
                {
                    continue;
                }
                var path = Path.Combine(parent, addon.Name);
                if (IsAddonFolder(path, addon))
                {
                    return path;
                }
            }
            return "";
        }

        /// <summary>The data folder to sync, or "" (skipped) when no addon folder is set or it hasn't that folder yet.</summary>
        public static string DataFolder(string addonFolder, string dataFolder) =>
            addonFolder.Length > 0 && Directory.Exists(Path.Combine(addonFolder, dataFolder)) ? Path.Combine(addonFolder, dataFolder) : "";

        public static string NotAddonMessage(string path, Addon addon) => OtherAddon(path, addon) is { } other
            ? $"This is the {other.Name} addon folder:\n{path}\n\nPick the {addon.Name} one here."
            : $"This doesn't look like the {addon.Name} addon folder:\n{path}\n\nIt should contain {AppSettings.AddonMarkerFile}{(addon.OwnFile == null ? "" : $", {addon.OwnFile}")} and " +
            (addon.DataFolders.Length == 1 ? $"a {addon.DataFolders[0]} folder." : $"a {string.Join(", ", addon.DataFolders[..^1])} or {addon.DataFolders[^1]} folder.");

        /// <summary>
        ///  The addon folder for a <paramref name="picked"/> one. Picking the data folder itself is an easy slip; the
        ///  addon folder above it is used then.
        /// </summary>
        public static string FromPicked(string picked, Addon addon)
        {
            var parent = Path.GetDirectoryName(picked);
            return !IsAddonFolder(picked, addon)
                && addon.DataFolders.Contains(Path.GetFileName(picked), StringComparer.OrdinalIgnoreCase)
                && parent != null && IsAddonFolder(parent, addon)
                ? parent
                : picked;
        }

        /// <summary>The first thing wrong with the settings, and the box to fix it in; null if there's nothing.</summary>
        public static InputProblem? Check(SyncInput input)
        {
            // Any folder may be left empty to skip that sync, but not all of them.
            if (All.All(addon => input.FolderOf(addon).Length == 0))
            {
                return new("Select a PlayerDB, RaidsDB, raidstats or GuildChat addon folder to sync.", InputField.AddonFolder);
            }
            foreach (var (addon, field) in new[] { (PlayerDb, InputField.AddonFolder), (RaidsDb, InputField.RaidFolder), (RaidStats, InputField.StatsFolder), (GuildChat, InputField.ChatFolder) })
            {
                var folder = input.FolderOf(addon);
                if (folder.Length > 0 && !IsAddonFolder(folder, addon))
                {
                    return new(NotAddonMessage(folder, addon), field);
                }
            }

            if (!IsWebAddress(AppSettings.NormalizeBaseUrl(input.Url)))
            {
                return new("Enter a valid http(s) server URL.", InputField.Url);
            }

            if (!long.TryParse(input.UserId.Trim(), out var userId) || userId <= 0)
            {
                return new("User ID must be a positive number.", InputField.UserId);
            }

            if (string.IsNullOrEmpty(input.ApiKey))
            {
                return new("Enter your API key.", InputField.ApiKey);
            }
            return null;
        }

        /// <summary>True for an http or https address; the only kind that's ever opened, as the box could hold anything.</summary>
        public static bool IsWebAddress(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
    }
}
