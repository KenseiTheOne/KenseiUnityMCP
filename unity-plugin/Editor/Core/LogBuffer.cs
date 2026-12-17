using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Kensei.UnityMcp
{
    internal enum LogLevel
    {
        Log,
        Warning,
        Error,
    }

    internal sealed class LogEntry
    {
        public long Seq;
        public DateTime TimeUtc;
        public LogType Type;
        public string Message;
        public string Stack;

        public LogLevel Level => Type switch
        {
            LogType.Log => LogLevel.Log,
            LogType.Warning => LogLevel.Warning,
            _ => LogLevel.Error, // Error, Assert, Exception
        };
    }

    internal sealed class LogQueryResult
    {
        public List<LogEntry> Entries;
        public int Matched;
        /// <summary>Pass as <c>since</c> next time to continue after what was returned.</summary>
        public long Cursor;
        public bool Evicted;
    }

    /// <summary>Thread-safe ring buffer fed by Application.logMessageReceivedThreaded. Seq numbers never repeat
    /// within an Editor session (they survive domain reloads and clears).</summary>
    internal sealed class LogBuffer
    {
        public const int DefaultCapacity = 2000;
        public const int PersistCount = 500;
        public const int StackLines = 8;
        public const int MaxMessageChars = 16 * 1024;

        readonly object _lock = new object();
        readonly Queue<LogEntry> _entries = new Queue<LogEntry>();
        readonly int _capacity;
        long _lastSeq;

        public LogBuffer(int capacity = DefaultCapacity) => _capacity = capacity;

        public long LastSeq
        {
            get { lock (_lock) return _lastSeq; }
        }

        public int Count
        {
            get { lock (_lock) return _entries.Count; }
        }

        public void Add(LogType type, string message, string stackTrace, DateTime timeUtc)
        {
            var isError = type != LogType.Log && type != LogType.Warning;
            var entry = new LogEntry
            {
                TimeUtc = timeUtc,
                Type = type,
                Message = Truncate(message ?? ""),
                Stack = isError ? FirstLines(stackTrace, StackLines) : null,
            };
            lock (_lock)
            {
                entry.Seq = ++_lastSeq;
                _entries.Enqueue(entry);
                while (_entries.Count > _capacity) _entries.Dequeue();
            }
        }

        public void Clear()
        {
            lock (_lock) _entries.Clear();
        }

        public LogQueryResult Query(LogLevel minLevel, long? since, string filter, int limit)
        {
            LogEntry[] snapshot;
            long lastSeq;
            lock (_lock)
            {
                snapshot = _entries.ToArray();
                lastSeq = _lastSeq;
            }

            var matched = snapshot.Where(e =>
                (since == null || e.Seq > since)
                && e.Level >= minLevel
                && (string.IsNullOrEmpty(filter) || e.Message.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
            limit = Math.Max(1, limit);

            var result = new LogQueryResult { Matched = matched.Count, Cursor = lastSeq };
            if (since != null)
            {
                // Paging forward: oldest first, and continue from the last returned entry if truncated.
                result.Entries = matched.Take(limit).ToList();
                if (matched.Count > limit) result.Cursor = result.Entries[result.Entries.Count - 1].Seq;
                result.Evicted = snapshot.Length > 0 ? snapshot[0].Seq > since + 1 : lastSeq > since;
            }
            else
            {
                result.Entries = matched.Skip(Math.Max(0, matched.Count - limit)).ToList();
            }
            return result;
        }

        public static string Format(LogQueryResult result)
        {
            var sb = new StringBuilder();
            sb.Append($"{result.Entries.Count} of {result.Matched} matching entries; last seq: {result.Cursor} ");
            sb.Append($"(pass since={result.Cursor} to get only newer entries)");
            if (result.Evicted) sb.Append("\nNote: some entries after 'since' were evicted from the buffer.");
            foreach (var e in result.Entries)
            {
                sb.Append('\n');
                sb.Append($"#{e.Seq} {e.TimeUtc.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)} {e.Type}: ");
                sb.Append(e.Message.Replace("\n", "\n    "));
                if (!string.IsNullOrEmpty(e.Stack)) sb.Append("\n    ").Append(e.Stack.Replace("\n", "\n    "));
            }
            return sb.ToString();
        }

        public JArray Persist(int count = PersistCount)
        {
            LogEntry[] snapshot;
            lock (_lock) snapshot = _entries.Skip(Math.Max(0, _entries.Count - count)).ToArray();
            return new JArray(snapshot.Select(e => new JObject
            {
                ["s"] = e.Seq,
                ["t"] = e.TimeUtc.Ticks,
                ["y"] = (int)e.Type,
                ["m"] = e.Message,
                ["k"] = e.Stack,
            }));
        }

        public void Restore(JArray persisted, long lastSeq)
        {
            lock (_lock)
            {
                foreach (var item in persisted.OfType<JObject>())
                {
                    _entries.Enqueue(new LogEntry
                    {
                        Seq = (long)item["s"],
                        TimeUtc = new DateTime((long)item["t"], DateTimeKind.Utc),
                        Type = (LogType)(int)item["y"],
                        Message = (string)item["m"] ?? "",
                        Stack = (string)item["k"],
                    });
                }
                while (_entries.Count > _capacity) _entries.Dequeue();
                _lastSeq = Math.Max(lastSeq, _entries.Count > 0 ? _entries.Max(e => e.Seq) : 0);
            }
        }

        static string Truncate(string text) =>
            text.Length <= MaxMessageChars ? text : text.Substring(0, MaxMessageChars) + "… (truncated)";

        static string FirstLines(string text, int count)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).Take(count);
            var joined = string.Join("\n", lines);
            return joined.Length == 0 ? null : joined;
        }
    }
}
