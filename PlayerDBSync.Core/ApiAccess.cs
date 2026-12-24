using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace PlayerDBSync
{
    /// <summary>
    ///  The API flags the site's Users page sets for each user (the site's Member::API_SCOPES): what each upload and
    ///  download needs. <see cref="Label"/> is the flag's name there.
    /// </summary>
    internal static class ApiScope
    {
        public const string Players = "players";
        public const string Regrades = "regrades";
        public const string Raids = "raids";
        public const string Inventory = "inventory";
        public const string DemoOcr = "demoocr";
        public const string Instances = "instances";
        public const string Houses = "houses";
        public const string ForSale = "forsale";
        public const string Stats = "stats";
        public const string GuildChat = "guildchat";
        public const string Rebuild = "rebuild";

        public static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>
        {
            [Players] = "Players",
            [Regrades] = "Regrades",
            [Raids] = "Raids",
            [Inventory] = "Inventory",
            [DemoOcr] = "Demo OCR",
            [Instances] = "Instances",
            [Houses] = "Houses",
            [ForSale] = "For sale",
            [Stats] = "Stats",
            [GuildChat] = "GuildChat",
            [Rebuild] = "Rebuild",
        };

        public static string Label(string scope) => Labels.GetValueOrDefault(scope, scope);
    }

    /// <summary>
    ///  What the user may use the API for, from <see cref="EndpointPath"/>: API access itself (<see cref="Enabled"/>) and
    ///  a flag for each <see cref="ApiScope"/>. <see cref="Unknown"/> (no answer yet, or a server without the endpoint)
    ///  allows everything, so the uploads themselves say what's wrong.
    /// </summary>
    internal sealed class ApiAccess
    {
        public const string EndpointPath = "/api/status";

        public static readonly ApiAccess Unknown = new(true, null);

        private readonly IReadOnlyDictionary<string, bool>? _flags;

        public ApiAccess(bool enabled, IReadOnlyDictionary<string, bool>? flags)
        {
            Enabled = enabled;
            _flags = flags;
        }

        /// <summary>API access itself; while it's off nothing is allowed.</summary>
        public bool Enabled { get; }

        /// <summary>False for <see cref="Unknown"/>.</summary>
        public bool Known => _flags != null;

        /// <summary>Whether <paramref name="scope"/> may be used (null needs no flag). A flag the server didn't send is off.</summary>
        public bool Allows(string? scope) =>
            scope == null || _flags == null || (Enabled && _flags.TryGetValue(scope, out var on) && on);

        private sealed class Response
        {
            [JsonPropertyName("enabled")]
            public bool? Enabled { get; set; }

            [JsonPropertyName("flags")]
            public Dictionary<string, bool>? Flags { get; set; }
        }

        /// <summary>
        ///  Asks the server, or says why it couldn't. A server without the endpoint (404) gives <see cref="Unknown"/>.
        /// </summary>
        public static async Task<(ApiAccess? Access, string? Error)> DownloadAsync(string url, ApiCredentials credentials, CancellationToken ct)
        {
            try
            {
                using var response = await ApiClient.PostAsync(url, credentials, [], ct);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return (Unknown, null);
                }
                if (!response.IsSuccessStatusCode)
                {
                    return (null, await ApiClient.DescribeAsync(response, ct));
                }

                var reply = await response.Content.ReadFromJsonAsync<Response>(ct);
                if (reply?.Enabled == null || reply.Flags == null)
                {
                    return (null, "the server's reply had no enabled and flags");
                }
                return (new ApiAccess(reply.Enabled.Value, reply.Flags), null);
            }
            catch (Exception ex) when (ApiClient.FailureOf(ex, ct) is string failure)
            {
                return (null, failure);
            }
        }
    }
}
