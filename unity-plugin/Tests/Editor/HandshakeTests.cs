using System;
using System.Text;
using Kensei.UnityMcp.Transport;
using NUnit.Framework;

namespace Kensei.UnityMcp.Tests
{
    public class HandshakeTests
    {
        const string Token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        static string Hello(string token = Token, string protocol = "1") =>
            $"{{\"type\":\"hello\",\"protocol\":{protocol},\"token\":\"{token}\",\"client\":\"kensei-unity-mcp/0.3.1\"}}";

        [Test]
        public void AcceptsExactHello()
        {
            Assert.That(Handshake.Evaluate(Hello(), Token).Verdict, Is.EqualTo(HandshakeVerdict.Accept));
        }

        [Test]
        public void RejectsWrongTokenWithError()
        {
            var result = Handshake.Evaluate(Hello(token: "nope"), Token);
            Assert.That(result.Verdict, Is.EqualTo(HandshakeVerdict.Reject));
            Assert.That(result.Error, Is.EqualTo("invalid token"));
        }

        [Test]
        public void RejectsTokenThatIsAPrefixOfTheRealOne()
        {
            Assert.That(Handshake.Evaluate(Hello(token: Token.Substring(0, 63)), Token).Verdict, Is.EqualTo(HandshakeVerdict.Reject));
            Assert.That(Handshake.Evaluate(Hello(token: Token + "0"), Token).Verdict, Is.EqualTo(HandshakeVerdict.Reject));
        }

        [Test]
        public void RejectsNonStringToken()
        {
            var line = "{\"type\":\"hello\",\"protocol\":1,\"token\":12}";
            Assert.That(Handshake.Evaluate(line, Token).Verdict, Is.EqualTo(HandshakeVerdict.Reject));
        }

        [Test]
        public void RejectsOtherProtocolVersionsOnlyAfterTheTokenCheck()
        {
            var wrongProtocol = Handshake.Evaluate(Hello(protocol: "2"), Token);
            Assert.That(wrongProtocol.Verdict, Is.EqualTo(HandshakeVerdict.Reject));
            StringAssert.Contains("protocol", wrongProtocol.Error);
            Assert.That(Handshake.Evaluate(Hello(token: "bad", protocol: "2"), Token).Error, Is.EqualTo("invalid token"));
        }

        [TestCase("GET / HTTP/1.1")]
        [TestCase("POST /x HTTP/1.1")]
        [TestCase("PUT /x HTTP/1.1")]
        [TestCase("OPTIONS * HTTP/1.1")]
        [TestCase("HEAD / HTTP/1.1")]
        [TestCase("not json at all")]
        [TestCase("[1,2,3]")]
        [TestCase("{\"type\":\"request\",\"id\":\"1\",\"method\":\"ping\"}")]
        [TestCase("")]
        public void ClosesSilentlyOnAnythingElse(string line)
        {
            Assert.That(Handshake.Evaluate(line, Token).Verdict, Is.EqualTo(HandshakeVerdict.Close));
        }

        [Test]
        public void DetectsHttpBeforeTheLineIsComplete()
        {
            var bytes = Encoding.ASCII.GetBytes("POST /api HTTP/1.1\r\nHost: 127.0.0.1");
            Assert.That(Handshake.LooksLikeHttp(new ArraySegment<byte>(bytes)), Is.True);
            Assert.That(Handshake.LooksLikeHttp(new ArraySegment<byte>(Encoding.ASCII.GetBytes("PO"))), Is.False);
            Assert.That(Handshake.LooksLikeHttp(new ArraySegment<byte>(Encoding.ASCII.GetBytes("{\"type\""))), Is.False);
        }

        [Test]
        public void ConstantTimeEqualsComparesWholeStrings()
        {
            Assert.That(Handshake.ConstantTimeEquals("abc", "abc"), Is.True);
            Assert.That(Handshake.ConstantTimeEquals("abd", "abc"), Is.False);
            Assert.That(Handshake.ConstantTimeEquals("ab", "abc"), Is.False);
            Assert.That(Handshake.ConstantTimeEquals("abcd", "abc"), Is.False);
            Assert.That(Handshake.ConstantTimeEquals("", ""), Is.True);
        }
    }
}
