using System;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Kensei.UnityMcp.Transport
{
    internal enum HandshakeVerdict
    {
        Accept,
        /// <summary>Close silently: not our protocol (HTTP, garbage, wrong message).</summary>
        Close,
        /// <summary>Send a hello error, then close: our client with a bad token or protocol.</summary>
        Reject,
    }

    internal readonly struct HandshakeResult
    {
        public HandshakeResult(HandshakeVerdict verdict, string error = null)
        {
            Verdict = verdict;
            Error = error;
        }

        public HandshakeVerdict Verdict { get; }
        public string Error { get; }
    }

    /// <summary>
    /// Pre-auth checks. A browser page can open a loopback socket and write an HTTP request into it
    /// (cross-protocol write), so anything that is not an exact hello with the right token is dropped.
    /// </summary>
    internal static class Handshake
    {
        public const int PreAuthMaxLineBytes = 64 * 1024;
        public const int PostAuthMaxLineBytes = 32 * 1024 * 1024;
        public const int TimeoutMs = 3000;
        public const int MaxUnauthenticated = 4;

        static readonly byte[][] HttpPrefixes =
        {
            Ascii("GET "), Ascii("POST "), Ascii("PUT "), Ascii("OPTIONS"), Ascii("HEAD "),
            Ascii("DELETE "), Ascii("PATCH "), Ascii("CONNECT "), Ascii("TRACE "), Ascii("PRI "),
        };

        /// <summary>True as soon as the received bytes start with an HTTP method, before a full line arrives.</summary>
        public static bool LooksLikeHttp(ArraySegment<byte> data)
        {
            foreach (var prefix in HttpPrefixes)
            {
                if (data.Count < prefix.Length) continue;
                var match = true;
                for (var i = 0; i < prefix.Length && match; i++) match = data.Array[data.Offset + i] == prefix[i];
                if (match) return true;
            }
            return false;
        }

        public static HandshakeResult Evaluate(string firstLine, string expectedToken)
        {
            var bytes = Encoding.UTF8.GetBytes(firstLine);
            if (LooksLikeHttp(new ArraySegment<byte>(bytes))) return new HandshakeResult(HandshakeVerdict.Close);

            var hello = Json.TryParseObject(firstLine);
            if (hello == null || (string)(hello["type"] as JValue) != "hello")
                return new HandshakeResult(HandshakeVerdict.Close);

            var token = hello["token"] as JValue;
            if (token == null || token.Type != JTokenType.String || !ConstantTimeEquals((string)token, expectedToken))
                return new HandshakeResult(HandshakeVerdict.Reject, "invalid token");

            var protocol = hello["protocol"] as JValue;
            if (protocol == null || protocol.Type != JTokenType.Integer || (long)protocol != PluginInfo.Protocol)
                return new HandshakeResult(HandshakeVerdict.Reject,
                    $"unsupported protocol {protocol?.ToString() ?? "(missing)"}; plugin speaks {PluginInfo.Protocol}");

            return new HandshakeResult(HandshakeVerdict.Accept);
        }

        /// <summary>Compares in time that depends only on the expected value's length.</summary>
        public static bool ConstantTimeEquals(string actual, string expected)
        {
            var diff = actual.Length ^ expected.Length;
            for (var i = 0; i < expected.Length; i++)
                diff |= (i < actual.Length ? actual[i] : 0) ^ expected[i];
            return diff == 0;
        }

        static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);
    }
}
