using System.Linq;
using Kensei.UnityMcp.Tools.BuiltIn;
using NUnit.Framework;

namespace Kensei.UnityMcp.Tests
{
    public class CSharpSourceTests
    {
        static string[] Lines(CSharpSource s) => s.Text.Split('\n');

        static int LineOf(CSharpSource s, string text) => Lines(s).ToList().FindIndex(l => l.Contains(text));

        [Test]
        public void SingleExpressionIsReturned()
        {
            var s = CSharpSource.Build("1 + 2");
            Assert.That(s.IsExpression, Is.True);
            Assert.That(s.IsAsync, Is.False);
            Assert.That(s.Text, Does.Contain("public static object Run()"));
            var body = LineOf(s, "1 + 2");
            Assert.That(Lines(s)[body - 2], Is.EqualTo("return ("));
            Assert.That(Lines(s)[body + 1], Is.EqualTo(");"));
        }

        [Test]
        public void MultiLineExpressionWithLambdaBlocksIsStillAnExpression()
        {
            var s = CSharpSource.Build("new[] { 1, 2, 3 }\n  .Select(x => { var y = x * 2; return y; })\n  .Sum()");
            Assert.That(s.IsExpression, Is.True, "'return' and ';' only inside the lambda");
            s = CSharpSource.Build("Enumerable.Range(0, 3)\n  .Select(x => new { x, s = \"a;b\" })\n  .ToList()");
            Assert.That(s.IsExpression, Is.True, "';' only inside a string literal");
        }

        [TestCase("var x = 1; x++;")]
        [TestCase("Debug.Log(1);")]
        [TestCase("if (true) Debug.Log(1);")]
        [TestCase("foreach (var c in Camera.allCameras) { Debug.Log(c); }")]
        [TestCase("{ }")]
        [TestCase("throw new System.Exception(\"x\")")]
        public void StatementsGetReturnNull(string code)
        {
            var s = CSharpSource.Build(code);
            Assert.That(s.IsExpression, Is.False);
            Assert.That(Lines(s).Last(l => l.Trim().Length > 0 && l.Trim() != "}"), Is.EqualTo("return null;"));
        }

        [Test]
        public void ExplicitReturnStillGetsAFallThroughReturn()
        {
            var s = CSharpSource.Build("if (Application.isPlaying) return 1;");
            Assert.That(s.IsExpression, Is.False);
            Assert.That(s.Text, Does.Contain("return null;"));
        }

        [Test]
        public void StatementFormCompletesAMissingSemicolon()
        {
            var s = CSharpSource.Build("Debug.Log(1)", allowExpression: false);
            Assert.That(s.IsExpression, Is.False);
            var call = LineOf(s, "Debug.Log(1)");
            Assert.That(Lines(s)[call + 1], Is.EqualTo(";"));
            Assert.That(Lines(s)[call + 2], Is.EqualTo("return null;"));
        }

        [Test]
        public void LeadingUsingsMoveToTheHeader()
        {
            var code = "using System.Text;\n// a comment\nusing SB = System.Text.StringBuilder; using static System.Math;\n\nnew SB().Append(Abs(-1)).ToString()";
            var s = CSharpSource.Build(code);
            var lines = Lines(s);
            var classLine = LineOf(s, "class " + CSharpSource.ClassName);
            Assert.That(LineOf(s, "using System.Text;"), Is.LessThan(classLine));
            Assert.That(LineOf(s, "using SB = System.Text.StringBuilder;"), Is.LessThan(classLine));
            Assert.That(LineOf(s, "new SB()"), Is.GreaterThan(classLine));
            Assert.That(s.IsExpression, Is.True);
            Assert.That(lines.Take(classLine), Has.Some.EqualTo("using UnityEngine;").And.Some.EqualTo("using UnityEditor;")
                .And.Some.EqualTo("using System.Linq;").And.Some.EqualTo("using System.Collections.Generic;").And.Some.EqualTo("using System;"));
        }

        [TestCase("using (var s = new System.IO.MemoryStream()) { }")]
        [TestCase("using var s = new System.IO.MemoryStream();")]
        public void UsingStatementsStayInTheBody(string code)
        {
            var s = CSharpSource.Build(code);
            Assert.That(LineOf(s, code), Is.GreaterThan(LineOf(s, "class " + CSharpSource.ClassName)));
        }

        [Test]
        public void UnityAliasesYieldToUserAliases()
        {
            Assert.That(CSharpSource.Build("1").Text, Does.Contain("using Object = UnityEngine.Object;"));
            var s = CSharpSource.Build("using Object = System.Object;\n1");
            Assert.That(s.Text, Does.Not.Contain("using Object = UnityEngine.Object;"));
            Assert.That(s.Text, Does.Contain("using Random = UnityEngine.Random;"));
        }

        [Test]
        public void AwaitMakesItAsync()
        {
            var s = CSharpSource.Build("await System.Threading.Tasks.Task.Delay(1);\nreturn 5;");
            Assert.That(s.IsAsync, Is.True);
            Assert.That(s.Text, Does.Contain("public static async System.Threading.Tasks.Task<object> Run()"));
            Assert.That(CSharpSource.Build("\"await\"").IsAsync, Is.False, "inside a string");
            Assert.That(CSharpSource.Build("1 // await").IsAsync, Is.False, "inside a comment");
        }

        [Test]
        public void LineDirectivesAndMapKeepSnippetLineNumbers()
        {
            var code = "using System.Text;\n\nvar a = 1;\nvar b = \"x\";\nint c = b;";
            var s = CSharpSource.Build(code);
            var lines = Lines(s);
            Assert.That(lines, Has.Some.EqualTo("#line 1"));
            Assert.That(lines, Has.Some.EqualTo("#line 2"), "the body starts on snippet line 2 (after the header)");

            Assert.That(s.MapLine(LineOf(s, "using System.Text;")), Is.EqualTo(1));
            Assert.That(s.MapLine(LineOf(s, "var a = 1;")), Is.EqualTo(3));
            Assert.That(s.MapLine(LineOf(s, "int c = b;")), Is.EqualTo(5));
            Assert.That(s.IsUserLine(LineOf(s, "int c = b;")), Is.True);
            // Wrapper lines after the body belong to the snippet's last line.
            Assert.That(s.MapLine(LineOf(s, "return null;")), Is.EqualTo(5));
            Assert.That(s.IsUserLine(LineOf(s, "return null;")), Is.False);
        }

        [Test]
        public void StripKeepsLayoutAndBlanksCommentsAndLiterals()
        {
            const string code = "a(\"x;y\", 'q', @\"v\"\"w\"); // c;\n/* m\nn; */ b($\"{i};\")";
            var stripped = CSharpSource.StripCommentsAndLiterals(code);
            Assert.That(stripped.Length, Is.EqualTo(code.Length));
            Assert.That(stripped.Split('\n').Length, Is.EqualTo(3));
            Assert.That(stripped.Count(c => c == ';'), Is.EqualTo(1), stripped);
            Assert.That(stripped, Does.StartWith("a(\""));
        }

        [TestCase("$\"{string.Join(\";\", new[] { \"a\", \"b\" })}\"")]
        [TestCase("$\"{(true ? \"x;\" : \"y\"):G} {{;}}\"")]
        [TestCase("\"\"\"\nraw ; return\n\"\"\"")]
        [TestCase("$$\"\"\"{{1}} ; \"\" \"\"\"")]
        public void LiteralsWithSemicolonsInsideStayExpressions(string code)
        {
            Assert.That(CSharpSource.Build(code).IsExpression, Is.True, CSharpSource.StripCommentsAndLiterals(code));
        }

        [Test]
        public void AwaitInsideAnInterpolationHoleMakesItAsync()
        {
            Assert.That(CSharpSource.Build("$\"v={await System.Threading.Tasks.Task.FromResult(1)}\"").IsAsync, Is.True);
        }

        [Test]
        public void EmptyBodyReturnsNull()
        {
            var s = CSharpSource.Build("using System.Text;");
            Assert.That(s.IsExpression, Is.False);
            Assert.That(s.Text, Does.Contain("return null;"));
        }
    }
}
