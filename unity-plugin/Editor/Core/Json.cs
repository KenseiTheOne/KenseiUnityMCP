using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Kensei.UnityMcp
{
    internal static class Json
    {
        /// <summary>Parses a JSON object; returns null for anything else (invalid JSON, arrays, scalars).</summary>
        public static JObject TryParseObject(string text) => TryParse(text) as JObject;

        public static JArray TryParseArray(string text) => TryParse(text) as JArray;

        static JToken TryParse(string text)
        {
            try
            {
                using var reader = new JsonTextReader(new StringReader(text))
                {
                    // Keep ISO strings as strings: tool arguments and ids must round-trip verbatim.
                    DateParseHandling = DateParseHandling.None,
                    MaxDepth = 64,
                };
                return JToken.ReadFrom(reader);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public static string Serialize(JToken token) => token.ToString(Formatting.None);

        public static string Sha1Hex(string text)
        {
            using var sha = SHA1.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
            var sb = new StringBuilder(hash.Length * 2);
            foreach (var b in hash) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }
}
