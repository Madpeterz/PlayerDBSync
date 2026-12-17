using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace PlayerDBSync
{
    /// <summary>One folder a rebuild writes: its files as they'll be written, the files there now, and the sync target its records are kept for.</summary>
    internal sealed record RebuildFolder(string Path, SortedDictionary<string, string> Files, string[] OldFiles, string Target);

    /// <summary>
    ///  What <see cref="SyncEngine.PlanRebuildAsync"/> found: the players to write to the Players folder, their activity to write to
    ///  the Activity folder, and the files both replace.
    /// </summary>
    internal sealed record RebuildPlan(int Players, RebuildFolder PlayersFolder, RebuildFolder ActivityFolder, string AddonVersion, int Unsynced)
    {
        /// <summary>The files in both folders now, to be moved to the Recycle Bin or Trash.</summary>
        public string[] OldFiles => [.. PlayersFolder.OldFiles, .. ActivityFolder.OldFiles];
    }

    /// <summary>What <see cref="SyncEngine.Rebuild"/> did.</summary>
    internal sealed record RebuildResult(int Players, int Written, int Trashed, IReadOnlyList<string> Failed, string Summary);

    /// <summary>
    ///  Every player the server knows, downloaded and written as the PlayerDB addon's Players and Activity folders (PlayerDB 4.0.0
    ///  keeps a player's info and when they were last seen apart). In each folder, one file per first two letters of the name (as
    ///  its logbook.lua playerPath and activity.lua FileName) and the addon's file index, _files.dat (datafiles.lua); Players also
    ///  has a _count.dat. Each file is a list of entries in the addon's Lua table format, every value a string:
    ///  <code>
    ///  {
    ///      {
    ///          name = "Testplayer",
    ///          guild = "Test Guild",
    ///          gear_score = "1405",
    ///          ...
    ///      },
    ///  }
    ///  </code>
    ///  An info entry (Players) has the player's details and no last_seen; an activity entry (Activity) has name, last_seen,
    ///  source and addon_version.
    /// </summary>
    internal static class PlayerRebuild
    {
        public const string EndpointPath = "/api/players/rebuild";

        public const string CountFile = "_count.dat";

        // What the server is asked for: each folder's entries (the request's kind, not part of the secret).
        private const string InfoKind = "info";
        private const string ActivityKind = "activity";

        // What the addon calls its folders in the paths it keeps in _files.dat.
        private const string AddonPlayersPath = "PlayerDB/Players/";
        private const string AddonActivityPath = "PlayerDB/Activity/";

        /// <summary>A player's info entry as the server sends it; null for a field it doesn't know.</summary>
        internal sealed class Entry
        {
            [JsonPropertyName("name")] public string? Name { get; set; }
            [JsonPropertyName("guild")] public string? Guild { get; set; }
            [JsonPropertyName("family")] public string? Family { get; set; }
            [JsonPropertyName("faction")] public string? Faction { get; set; }
            [JsonPropertyName("side")] public string? Side { get; set; }
            [JsonPropertyName("class")] public string? Class { get; set; }
            [JsonPropertyName("gear_score")] public long? GearScore { get; set; }
            [JsonPropertyName("level")] public long? Level { get; set; }
            [JsonPropertyName("heir_level")] public long? HeirLevel { get; set; }
            [JsonPropertyName("first_seen")] public long? FirstSeen { get; set; }
            [JsonPropertyName("info_seen")] public long? InfoSeen { get; set; }
        }

        /// <summary>A player's activity entry as the server sends it: when they were last seen, and what saw them ("website").</summary>
        internal sealed class ActivityEntry
        {
            [JsonPropertyName("name")] public string? Name { get; set; }
            [JsonPropertyName("last_seen")] public long? LastSeen { get; set; }
            [JsonPropertyName("source")] public string? Source { get; set; }
        }

        private sealed class Response
        {
            [JsonPropertyName("addon_version")]
            public string? AddonVersion { get; set; }

            [JsonPropertyName("kind")]
            public string? Kind { get; set; }

            [JsonPropertyName("players")]
            public List<Entry?>? Players { get; set; }

            [JsonPropertyName("activity")]
            public List<ActivityEntry?>? Activity { get; set; }
        }

        /// <summary>
        ///  The players' info entries and their activity entries (those with a name; activity with a time too), the PlayerDB
        ///  version the server wants (if it says), or the reason it couldn't: the server is asked twice, once for each.
        /// </summary>
        public static async Task<(IReadOnlyList<Entry>? Players, IReadOnlyList<ActivityEntry>? Activity, string? AddonVersion, string? Error)> DownloadAsync(
            string url, ApiCredentials credentials, CancellationToken ct)
        {
            var (info, error) = await RequestAsync(url, credentials, InfoKind, ct);
            if (info?.Players == null)
            {
                return (null, null, null, error ?? "the server's reply had no players list");
            }
            var (activity, activityError) = await RequestAsync(url, credentials, ActivityKind, ct);
            if (activity?.Activity == null)
            {
                return (null, null, null, activityError ?? "the server's reply had no activity list");
            }

            var players = info.Players.OfType<Entry>().Where(p => !string.IsNullOrEmpty(p.Name)).ToList();
            var seen = activity.Activity.OfType<ActivityEntry>().Where(a => !string.IsNullOrEmpty(a.Name) && a.LastSeen != null).ToList();
            var version = info.AddonVersion is { Length: > 0 } v ? v : activity.AddonVersion is { Length: > 0 } w ? w : null;
            return (players, seen, version, null);
        }

        /// <summary>The server's answer for one <paramref name="kind"/> of entry, or why there isn't one.</summary>
        private static async Task<(Response? Reply, string? Error)> RequestAsync(string url, ApiCredentials credentials, string kind, CancellationToken ct)
        {
            try
            {
                using var response = await ApiClient.PostAsync(url, credentials, [], ct, [("kind", kind)]);
                if (!response.IsSuccessStatusCode)
                {
                    return (null, await ApiClient.DescribeAsync(response, ct));
                }

                var reply = await response.Content.ReadFromJsonAsync<Response>(ct);
                // A site from before PlayerDB 4.0.0 doesn't know kind, and answers with info and last_seen in one list.
                if (reply != null && reply.Kind != kind)
                {
                    return (null, "the server doesn't send players and their activity apart yet (it needs updating for PlayerDB 4.0.0)");
                }
                return (reply, null);
            }
            catch (Exception ex) when (ApiClient.FailureOf(ex, ct) is string failure)
            {
                return (null, failure);
            }
        }

        /// <summary>
        ///  The file the addon keeps <paramref name="name"/> in: its first two bytes lower-cased, if both are letters or digits
        ///  (Lua's string.sub and %w work on bytes), else _other.dat. "Madpeter" is in ma.dat.
        /// </summary>
        public static string FileFor(string name)
        {
            var bytes = Encoding.UTF8.GetBytes(name);
            if (bytes.Length >= 2 && IsAsciiLetterOrDigit(bytes[0]) && IsAsciiLetterOrDigit(bytes[1]))
            {
                return $"{char.ToLowerInvariant((char)bytes[0])}{char.ToLowerInvariant((char)bytes[1])}.dat";
            }
            return "_other.dat";
        }

        private static bool IsAsciiLetterOrDigit(byte b) => b < 0x80 && char.IsAsciiLetterOrDigit((char)b);

        /// <summary>
        ///  The Players folder's files for <paramref name="players"/>, by file name: one per first two letters (players sorted by
        ///  name), then _count.dat and _files.dat. Every entry is stamped with <paramref name="addonVersion"/>.
        /// </summary>
        public static SortedDictionary<string, string> PlayerFiles(IEnumerable<Entry> players, string addonVersion)
        {
            int count = 0;
            var files = ByFile(players, p => p.Name!, AddonPlayersPath, (sb, player) =>
            {
                Field(sb, "name", player.Name);
                Field(sb, "guild", player.Guild);
                Field(sb, "family", player.Family);
                Field(sb, "faction", player.Faction);
                Field(sb, "side", player.Side);
                Field(sb, "class", player.Class);
                Field(sb, "gear_score", player.GearScore);
                Field(sb, "level", player.Level);
                // As the addon does: 0 is a real heir level (none earned yet).
                Field(sb, "heir_level", player.HeirLevel ?? 0);
                Field(sb, "first_seen", player.FirstSeen);
                Field(sb, "info_seen", player.InfoSeen);
                Field(sb, "addon_version", addonVersion);
                count++;
            });

            var countFile = new StringBuilder("{\r\n");
            Field(countFile, "players", count, indent: "    ");
            Field(countFile, "addon_version", addonVersion, indent: "    ");
            files[CountFile] = countFile.Append("}\r\n").ToString();
            return files;
        }

        /// <summary>
        ///  The Activity folder's files for <paramref name="activity"/>, by file name: one per first two letters (as the Players
        ///  folder's), then _files.dat. Every entry is stamped with <paramref name="addonVersion"/>.
        /// </summary>
        public static SortedDictionary<string, string> ActivityFiles(IEnumerable<ActivityEntry> activity, string addonVersion) =>
            ByFile(activity, a => a.Name!, AddonActivityPath, (sb, entry) =>
            {
                Field(sb, "name", entry.Name);
                Field(sb, "last_seen", entry.LastSeen);
                Field(sb, "source", entry.Source);
                Field(sb, "addon_version", addonVersion);
            });

        /// <summary>
        ///  <paramref name="entries"/> (the last one of each name) in one file per first two letters, sorted by name, each written
        ///  by <paramref name="write"/>; then _files.dat, the addon's index of them under <paramref name="addonPath"/>.
        /// </summary>
        private static SortedDictionary<string, string> ByFile<T>(IEnumerable<T> entries, Func<T, string> nameOf, string addonPath,
            Action<StringBuilder, T> write)
        {
            var byFile = entries
                .GroupBy(nameOf, StringComparer.Ordinal).Select(g => g.Last())
                .GroupBy(e => FileFor(nameOf(e)))
                .OrderBy(g => g.Key, StringComparer.Ordinal);

            var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var group in byFile)
            {
                var sb = new StringBuilder("{\r\n");
                foreach (var entry in group.OrderBy(nameOf, StringComparer.Ordinal))
                {
                    sb.Append("    {\r\n");
                    write(sb, entry);
                    sb.Append("    },\r\n");
                }
                files[group.Key] = sb.Append("}\r\n").ToString();
            }

            var index = new StringBuilder("{\r\n");
            foreach (var name in files.Keys)
            {
                index.Append("    ").Append(LuaText.Quote(addonPath + name)).Append(",\r\n");
            }
            files[DatUploader.IndexFile] = index.Append("}\r\n").ToString();
            return files;
        }

        private static void Field(StringBuilder sb, string key, long? value, string indent = "        ")
        {
            if (value != null)
            {
                Field(sb, key, value.Value.ToString(CultureInfo.InvariantCulture), indent);
            }
        }

        private static void Field(StringBuilder sb, string key, string? value, string indent = "        ")
        {
            if (!string.IsNullOrEmpty(value))
            {
                sb.Append(indent).Append(key).Append(" = ").Append(LuaText.Quote(value)).Append(",\r\n");
            }
        }

        public const string Caption = "Rebuild players";

        /// <summary>Asked before a rebuild: the addon would save over the new files if it's still running in the game.</summary>
        public const string Warning = "Please make sure you have disabled the PlayerDB addon and reloaded if you are ingame first";

        /// <summary>What a rebuild of <paramref name="plan"/> will do, to confirm.</summary>
        public static string Describe(RebuildPlan plan)
        {
            var bin = OperatingSystem.IsWindows() ? "Recycle Bin" : "Trash";
            var text = $"{Words.Count(plan.Players, "player")} from the server will be written to {plan.PlayersFolder.Path} (their details) "
                + $"and {plan.ActivityFolder.Path} (when they were last seen)."
                + (plan.OldFiles.Length > 0 ? $" The {Words.Count(plan.OldFiles.Length, "file")} in those folders now will be moved to the {bin} first." : "");
            if (plan.Unsynced > 0)
            {
                text += $"\n\n{Words.Count(plan.Unsynced, "file")} there {(plan.Unsynced == 1 ? "has" : "have")} changes that haven't been "
                    + "uploaded yet. To keep them, press Nevermind and Start syncing first.";
            }
            return text;
        }

        /// <summary>SHA-256 (lowercase hex) of the text as written, for the sync records.</summary>
        public static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
