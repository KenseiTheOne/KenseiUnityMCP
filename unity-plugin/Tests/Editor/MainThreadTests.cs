using System;
using System.Collections;
using System.Diagnostics;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace Kensei.UnityMcp.Tests
{
    public class MainThreadTests
    {
        [UnityTest]
        public IEnumerator AwaitingCallerGetsTheConditionException()
        {
            var failuresBefore = MainThread.FailedWaits;
            var calls = 0;
            // WaitUntil checks the condition once before queuing the wait, so only later checks may throw.
            var wait = MainThread.WaitUntil(() => calls++ == 0 ? false : throw new InvalidOperationException("boom"), 5000);
            using (MainThread.KeepAwake())
            {
                var clock = Stopwatch.StartNew();
                while (!wait.IsCompleted && clock.ElapsedMilliseconds < 5000) yield return null;
            }
            Assert.That(wait.IsFaulted, Is.True);
            var thrown = Assert.Throws<InvalidOperationException>(() => wait.GetAwaiter().GetResult());
            Assert.That(thrown.Message, Is.EqualTo("boom"));
            Assert.That(MainThread.FailedWaits, Is.EqualTo(failuresBefore + 1));
        }
    }
}
