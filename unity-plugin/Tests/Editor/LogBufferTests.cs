using System;
using System.Linq;
using NUnit.Framework;
using UnityEngine;

namespace Kensei.UnityMcp.Tests
{
    public class LogBufferTests
    {
        static readonly DateTime Now = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);

        static LogBuffer Filled(int count, int capacity = LogBuffer.DefaultCapacity)
        {
            var buffer = new LogBuffer(capacity);
            for (var i = 1; i <= count; i++) buffer.Add(LogType.Log, $"message {i}", null, Now);
            return buffer;
        }

        [Test]
        public void EvictsOldestBeyondCapacityButKeepsSeqGrowing()
        {
            var buffer = Filled(5, capacity: 3);
            Assert.That(buffer.Count, Is.EqualTo(3));
            Assert.That(buffer.LastSeq, Is.EqualTo(5));
            var all = buffer.Query(LogLevel.Log, null, null, 100);
            Assert.That(all.Entries.Select(e => e.Seq), Is.EqualTo(new long[] { 3, 4, 5 }));
        }

        [Test]
        public void FiltersByMinimumLevel()
        {
            var buffer = new LogBuffer();
            buffer.Add(LogType.Log, "log", null, Now);
            buffer.Add(LogType.Warning, "warning", null, Now);
            buffer.Add(LogType.Error, "error", "stack", Now);
            buffer.Add(LogType.Exception, "exception", "stack", Now);
            buffer.Add(LogType.Assert, "assert", "stack", Now);

            Assert.That(buffer.Query(LogLevel.Log, null, null, 100).Entries.Count, Is.EqualTo(5));
            Assert.That(buffer.Query(LogLevel.Warning, null, null, 100).Entries.Select(e => e.Message),
                Is.EqualTo(new[] { "warning", "error", "exception", "assert" }));
            Assert.That(buffer.Query(LogLevel.Error, null, null, 100).Entries.Select(e => e.Message),
                Is.EqualTo(new[] { "error", "exception", "assert" }));
        }

        [Test]
        public void FilterIsCaseInsensitiveSubstring()
        {
            var buffer = new LogBuffer();
            buffer.Add(LogType.Log, "Player spawned", null, Now);
            buffer.Add(LogType.Log, "enemy spawned", null, Now);
            buffer.Add(LogType.Log, "PLAYER died", null, Now);
            Assert.That(buffer.Query(LogLevel.Log, null, "player", 100).Entries.Select(e => e.Seq), Is.EqualTo(new long[] { 1, 3 }));
        }

        [Test]
        public void WithoutSinceReturnsTheNewestUpToLimit()
        {
            var result = Filled(10).Query(LogLevel.Log, null, null, 3);
            Assert.That(result.Entries.Select(e => e.Seq), Is.EqualTo(new long[] { 8, 9, 10 }));
            Assert.That(result.Matched, Is.EqualTo(10));
            Assert.That(result.Cursor, Is.EqualTo(10));
        }

        [Test]
        public void WithSincePagesForwardFromTheOldest()
        {
            var buffer = Filled(10);
            var page = buffer.Query(LogLevel.Log, 4, null, 3);
            Assert.That(page.Entries.Select(e => e.Seq), Is.EqualTo(new long[] { 5, 6, 7 }));
            Assert.That(page.Cursor, Is.EqualTo(7));

            var rest = buffer.Query(LogLevel.Log, page.Cursor, null, 100);
            Assert.That(rest.Entries.Select(e => e.Seq), Is.EqualTo(new long[] { 8, 9, 10 }));
            Assert.That(rest.Cursor, Is.EqualTo(10));
        }

        [Test]
        public void ReportsEvictedEntriesAfterSince()
        {
            var buffer = Filled(10, capacity: 5);
            Assert.That(buffer.Query(LogLevel.Log, 2, null, 100).Evicted, Is.True);
            Assert.That(buffer.Query(LogLevel.Log, 5, null, 100).Evicted, Is.False);
        }

        [Test]
        public void KeepsFirstStackLinesOnlyForErrors()
        {
            var buffer = new LogBuffer();
            var stack = string.Join("\n", Enumerable.Range(1, 20).Select(i => $"frame {i}"));
            buffer.Add(LogType.Log, "info", stack, Now);
            buffer.Add(LogType.Exception, "boom", stack, Now);
            var entries = buffer.Query(LogLevel.Log, null, null, 100).Entries;
            Assert.That(entries[0].Stack, Is.Null);
            Assert.That(entries[1].Stack.Split('\n').Length, Is.EqualTo(LogBuffer.StackLines));
            Assert.That(entries[1].Stack.Split('\n')[0], Is.EqualTo("frame 1"));
        }

        [Test]
        public void ClearKeepsSeqNumbering()
        {
            var buffer = Filled(3);
            buffer.Clear();
            buffer.Add(LogType.Log, "after", null, Now);
            var entries = buffer.Query(LogLevel.Log, null, null, 100).Entries;
            Assert.That(entries.Single().Seq, Is.EqualTo(4));
        }

        [Test]
        public void PersistsTheLastEntriesAndRestoresThem()
        {
            var source = Filled(700);
            source.Add(LogType.Error, "2026-10-01T12:00:00Z looks like a date", "at Foo()", Now);
            var persisted = Json.TryParseArray(Json.Serialize(source.Persist()));
            Assert.That(persisted.Count, Is.EqualTo(LogBuffer.PersistCount));

            var restored = new LogBuffer();
            restored.Restore(persisted, source.LastSeq);
            Assert.That(restored.Count, Is.EqualTo(LogBuffer.PersistCount));
            Assert.That(restored.LastSeq, Is.EqualTo(701));

            var last = restored.Query(LogLevel.Error, null, null, 1).Entries.Single();
            Assert.That(last.Message, Is.EqualTo("2026-10-01T12:00:00Z looks like a date"));
            Assert.That(last.Stack, Is.EqualTo("at Foo()"));
            Assert.That(last.Type, Is.EqualTo(LogType.Error));
            Assert.That(last.TimeUtc, Is.EqualTo(Now));

            restored.Add(LogType.Log, "next", null, Now);
            Assert.That(restored.LastSeq, Is.EqualTo(702));
        }

        [Test]
        public void FormatStatesTheCursor()
        {
            var text = LogBuffer.Format(Filled(2).Query(LogLevel.Log, null, null, 100));
            StringAssert.Contains("last seq: 2", text);
            StringAssert.Contains("#1 ", text);
            StringAssert.Contains("Log: message 2", text);
        }
    }
}
