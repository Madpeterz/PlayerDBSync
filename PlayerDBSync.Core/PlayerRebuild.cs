using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace PlayerDBSync
{
    /// <summary>What <see cref="SyncEngine.PlanRebuildAsync"/> found: the players to write, and the files they replace.</summary>
    internal sealed record RebuildPlan(string PlayersFolder, IReadOnlyList<PlayerRebuild.Entry> Players, string AddonVersion,
        string[] OldFiles, int Unsynced, string Target);

    /// <summary>What <see cref="SyncEngine.Rebuild"/> did.</summary>
    internal sealed record RebuildResult(int Players, int Written, int Trashed, IReadOnlyList<string> Failed, string Summary);

    /// <summary>
    ///  Every player the server knows, downloaded and written as the PlayerDB addon's Players folder: one file per first two
    ///  letters of the name (as its logbook.lua playerPath), a _count.dat and the addon's file index, _files.dat
    ///  (datafiles.lua). Each file is a list of entries in the addon's Lua table format, every value a string:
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
    /// </summary>
    internal static class PlayerRebuild
    {
        public const string EndpointPath = "/api/players/rebuild";

        public const string CountFile = "_count.dat";

        // What the addon calls its Players folder in the paths it keeps in _files.dat.
        private const string AddonPlayersPath = "PlayerDB/Players/";

        /// <summary>A player as the server sends it; null for a field it doesn't know.</summary>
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
            [JsonPropertyName("last_seen")] public long? LastSeen { get; set; }
            [JsonPropertyName("info_seen")] public long? InfoSeen { get; set; }
        }

        private sealed class Response
        {
            [JsonPropertyName("addon_version")]
            public string? AddonVersion { get; set; }

            [JsonPropertyName("players")]
            public List<Entry?>? Players { get; set; }
        }

        /// <summary>The players (those with a name), the PlayerDB version the server wants (if it says), or the reason it couldn't.</summary>
        public static async Task<(IReadOnlyList<Entry>? Players, string? AddonVersion, string? Error)> DownloadAsync(string url,
            ApiCredentials credentials, CancellationToken ct)
        {
            try
            {
                using var response = await ApiClient.PostAsync(url, credentials, [], ct);
                if (!response.IsSuccessStatusCode)
                {
                    return (null, null, await ApiClient.DescribeAsync(response, ct));
                }

                var reply = await response.Content.ReadFromJsonAsync<Response>(ct);
                if (reply?.Players == null)
                {
                    return (null, null, "the server's reply had no players list");
                }
                var players = reply.Players.OfType<Entry>().Where(p => !string.IsNullOrEmpty(p.Name)).ToList();
                return (players, string.IsNullOrEmpty(reply.AddonVersion) ? null : reply.AddonVersion, null);
            }
            catch (Exception ex) when (ApiClient.FailureOf(ex, ct) is string failure)
            {
                return (null, null, failure);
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
        public static SortedDictionary<string, string> Files(IEnumerable<Entry> players, string addonVersion)
        {
            var byFile = players
                .GroupBy(p => p.Name!, StringComparer.Ordinal).Select(g => g.Last())
                .GroupBy(p => FileFor(p.Name!))
                .OrderBy(g => g.Key, StringComparer.Ordinal);

            var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
            int count = 0;
            foreach (var group in byFile)
            {
                var sb = new StringBuilder("{\r\n");
                foreach (var player in group.OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    sb.Append("    {\r\n");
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
                    Field(sb, "last_seen", player.LastSeen);
                    Field(sb, "info_seen", player.InfoSeen ?? player.LastSeen);
                    Field(sb, "addon_version", addonVersion);
                    sb.Append("    },\r\n");
                    count++;
                }
                files[group.Key] = sb.Append("}\r\n").ToString();
            }

            var index = new StringBuilder("{\r\n");
            foreach (var name in files.Keys)
            {
                index.Append("    ").Append(LuaText.Quote(AddonPlayersPath + name)).Append(",\r\n");
            }
            files[DatUploader.IndexFile] = index.Append("}\r\n").ToString();

            var countFile = new StringBuilder("{\r\n");
            Field(countFile, "players", count, indent: "    ");
            Field(countFile, "addon_version", addonVersion, indent: "    ");
            files[CountFile] = countFile.Append("}\r\n").ToString();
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
            var text = $"{Words.Count(plan.Players.Count, "player")} from the server will be written to {plan.PlayersFolder}"
                + (plan.OldFiles.Length > 0 ? $", and the {Words.Count(plan.OldFiles.Length, "file")} there now moved to the {bin} first." : ".");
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
