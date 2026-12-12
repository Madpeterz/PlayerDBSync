using System.Globalization;
using System.Text;

namespace PlayerDBSync
{
    /// <summary>Text for the Lua table files the addons read with api.File:Read.</summary>
    internal static class LuaText
    {
        /// <summary><paramref name="value"/> as a double-quoted Lua string.</summary>
        public static string Quote(string value)
        {
            var sb = new StringBuilder("\"");
            foreach (var c in value)
            {
                switch (c)
                {
                    case '\\': sb.Append(@"\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\n': sb.Append(@"\n"); break;
                    case '\r': sb.Append(@"\r"); break;
                    default:
                        if (c < ' ' || c == '\x7f')
                        {
                            // Three digits, so a following digit can't be read as part of the escape.
                            sb.Append('\\').Append(((int)c).ToString("D3", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            return sb.Append('"').ToString();
        }
    }
}
