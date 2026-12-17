using System.Collections.Generic;
using System.Text;
using Kensei.UnityMcp.Transport;
using NUnit.Framework;

namespace Kensei.UnityMcp.Tests
{
    public class LineFramerTests
    {
        static List<string> Feed(LineFramer framer, params byte[][] chunks)
        {
            var lines = new List<string>();
            foreach (var chunk in chunks)
            {
                framer.Append(chunk, 0, chunk.Length);
                while (framer.TryReadLine(out var line)) lines.Add(line);
            }
            return lines;
        }

        static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

        [Test]
        public void SplitsSeveralLinesInOneChunk()
        {
            var lines = Feed(new LineFramer(1024), Utf8("{\"a\":1}\n{\"b\":2}\n"));
            Assert.That(lines, Is.EqualTo(new[] { "{\"a\":1}", "{\"b\":2}" }));
        }

        [Test]
        public void JoinsALineSplitAcrossChunks()
        {
            var lines = Feed(new LineFramer(1024), Utf8("{\"a\""), Utf8(":1"), Utf8("}\n{\"b"));
            Assert.That(lines, Is.EqualTo(new[] { "{\"a\":1}" }));
        }

        [Test]
        public void DropsCarriageReturnBeforeNewline()
        {
            Assert.That(Feed(new LineFramer(1024), Utf8("hello\r\n")), Is.EqualTo(new[] { "hello" }));
        }

        [Test]
        public void DecodesMultiByteCharacterSplitAcrossChunks()
        {
            var bytes = Utf8("привет\n");
            var first = new byte[3];
            var rest = new byte[bytes.Length - 3];
            System.Array.Copy(bytes, first, 3);
            System.Array.Copy(bytes, 3, rest, 0, rest.Length);
            Assert.That(Feed(new LineFramer(1024), first, rest), Is.EqualTo(new[] { "привет" }));
        }

        [Test]
        public void KeepsEmptyLines()
        {
            Assert.That(Feed(new LineFramer(1024), Utf8("\n\nx\n")), Is.EqualTo(new[] { "", "", "x" }));
        }

        [Test]
        public void ThrowsWhenPendingLineExceedsLimitWithoutNewline()
        {
            var framer = new LineFramer(8);
            framer.Append(Utf8("0123456789"), 0, 10);
            Assert.Throws<LineTooLongException>(() => framer.TryReadLine(out _));
        }

        [Test]
        public void ThrowsWhenCompleteLineExceedsLimit()
        {
            var framer = new LineFramer(8);
            framer.Append(Utf8("0123456789\n"), 0, 11);
            Assert.Throws<LineTooLongException>(() => framer.TryReadLine(out _));
        }

        [Test]
        public void RaisedLimitAppliesToFollowingLines()
        {
            var framer = new LineFramer(4);
            Assert.That(Feed(framer, Utf8("ok\n")), Is.EqualTo(new[] { "ok" }));
            framer.MaxLineBytes = 1024;
            Assert.That(Feed(framer, Utf8("a longer line\n")), Is.EqualTo(new[] { "a longer line" }));
        }

        [Test]
        public void HandlesLinesLargerThanTheInitialBuffer()
        {
            var big = new string('x', 100_000);
            Assert.That(Feed(new LineFramer(1 << 20), Utf8(big + "\n")), Is.EqualTo(new[] { big }));
        }
    }
}
