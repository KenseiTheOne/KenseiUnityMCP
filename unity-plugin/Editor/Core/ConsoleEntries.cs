using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace Kensei.UnityMcp
{
    /// <summary>
    /// Reads rows of the Unity Console through the internal UnityEditor.LogEntries API (reflection; main thread only).
    /// Rows follow the Console's current filters and collapse setting, so the same settings must hold between
    /// <see cref="Count"/> and <see cref="Since"/>; hidden or collapsed messages are missed, never duplicated.
    /// Every member degrades to "nothing" if the internal API changes.
    /// </summary>
    internal static class ConsoleEntries
    {
        const int MaxRows = 500;

        // ConsoleWindow.Mode bits (Unity 6).
        const int Error = 1 << 0, Assert = 1 << 1, Fatal = 1 << 4, AssetImportError = 1 << 6, AssetImportWarning = 1 << 7,
            ScriptingError = 1 << 8, ScriptingWarning = 1 << 9, ScriptCompileError = 1 << 11, ScriptCompileWarning = 1 << 12,
            ScriptingException = 1 << 17, GraphCompileError = 1 << 20, ScriptingAssertion = 1 << 21, VisualScriptingError = 1 << 22;

        static readonly Type EntriesType = typeof(EditorApplication).Assembly.GetType("UnityEditor.LogEntries");
        static readonly Type EntryType = typeof(EditorApplication).Assembly.GetType("UnityEditor.LogEntry");
        const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        internal struct Row
        {
            public LogType Type;
            public string Message;
            public string Stack;
        }

        /// <summary>Number of Console rows, or 0 if unavailable.</summary>
        public static int Count()
        {
            try
            {
                return EntriesType?.GetMethod("GetCount", Static, null, Type.EmptyTypes, null)?.Invoke(null, null) as int? ?? 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>Rows from index <paramref name="mark"/> on; all rows if the Console was cleared below the mark.</summary>
        public static List<Row> Since(int mark)
        {
            var rows = new List<Row>();
            var start = EntriesType?.GetMethod("StartGettingEntries", Static, null, Type.EmptyTypes, null);
            var end = EntriesType?.GetMethod("EndGettingEntries", Static, null, Type.EmptyTypes, null);
            var get = EntriesType?.GetMethod("GetEntryInternal", Static, null, new[] { typeof(int), EntryType }, null);
            var messageField = EntryType?.GetField("message");
            var modeField = EntryType?.GetField("mode");
            var stackStartField = EntryType?.GetField("callstackTextStartUTF16");
            if (start == null || end == null || get == null || messageField == null || modeField == null) return rows;

            var count = Count();
            var from = count < mark ? 0 : mark;
            from = Math.Max(from, count - MaxRows);
            start.Invoke(null, null);
            try
            {
                var entry = Activator.CreateInstance(EntryType);
                for (var i = from; i < count; i++)
                {
                    if (!(get.Invoke(null, new[] { i, entry }) is bool ok) || !ok) continue;
                    var text = messageField.GetValue(entry) as string ?? "";
                    var stackStart = stackStartField?.GetValue(entry) as int? ?? 0;
                    var split = stackStart > 0 && stackStart < text.Length;
                    rows.Add(new Row
                    {
                        Type = TypeOf(modeField.GetValue(entry) as int? ?? 0),
                        Message = (split ? text.Substring(0, stackStart) : text).TrimEnd('\n', '\r'),
                        Stack = split ? text.Substring(stackStart) : null,
                    });
                }
            }
            finally
            {
                end.Invoke(null, null);
            }
            return rows;
        }

        internal static LogType TypeOf(int mode)
        {
            if ((mode & ScriptingException) != 0) return LogType.Exception;
            if ((mode & (Assert | ScriptingAssertion)) != 0) return LogType.Assert;
            if ((mode & (Error | Fatal | AssetImportError | ScriptingError | ScriptCompileError | GraphCompileError | VisualScriptingError)) != 0)
                return LogType.Error;
            if ((mode & (AssetImportWarning | ScriptingWarning | ScriptCompileWarning)) != 0) return LogType.Warning;
            return LogType.Log;
        }
    }
}
