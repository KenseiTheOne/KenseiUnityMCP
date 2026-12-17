using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// Wraps a run_csharp snippet into a compilable file: leading using directives go to the file header, the rest
    /// becomes the body of <c>static object Run()</c> (<c>async Task&lt;object&gt;</c> if it awaits). A body that is a
    /// single expression (no top-level <c>return</c> or <c>;</c>) is returned; statements get a trailing
    /// <c>return null;</c>. <c>#line</c> directives and <see cref="MapLine"/> keep the snippet's own line numbers.
    /// </summary>
    internal sealed class CSharpSource
    {
        public const string ClassName = "KenseiSnippet";
        public const string MethodName = "Run";

        static readonly string[] DefaultUsings = { "System", "System.Linq", "System.Collections.Generic", "UnityEngine", "UnityEditor" };

        // Both System and UnityEngine define these; in snippets the Unity one is nearly always meant.
        static readonly string[] UnityAliases = { "Object", "Random" };

        static readonly Regex UsingLine = new Regex(
            @"^\s*(using\s+(static\s+)?@?[A-Za-z_][\w.]*\s*(=\s*[^;]+)?;\s*)+$", RegexOptions.CultureInvariant);

        static readonly Regex UsingAlias = new Regex(@"using\s+@?([A-Za-z_]\w*)\s*=", RegexOptions.CultureInvariant);

        static readonly Regex StatementStart = new Regex(
            @"^(if|for|foreach|while|do|switch|try|using|lock|fixed|unsafe|throw|return|yield|goto|break|continue|var|const)\b|^[{;]",
            RegexOptions.CultureInvariant);

        readonly List<string> _lines = new List<string>();
        readonly List<int> _lineMap = new List<int>(); // generated line → 1-based snippet line, 0 = generated

        CSharpSource() { }

        /// <summary>The generated file.</summary>
        public string Text { get; private set; }

        /// <summary>The body was wrapped as <c>return (&lt;expr&gt;);</c>.</summary>
        public bool IsExpression { get; private set; }

        public bool IsAsync { get; private set; }

        /// <summary>Number of the snippet's lines (1-based numbers go up to this).</summary>
        public int LineCount { get; private set; }

        /// <param name="code">The snippet as sent by the model.</param>
        /// <param name="allowExpression">False forces the statement form (used when the expression form fails).</param>
        public static CSharpSource Build(string code, bool allowExpression = true)
        {
            code = (code ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
            var lines = code.Split('\n');
            var bare = StripCommentsAndLiterals(code).Split('\n');

            var header = 0;
            for (var i = 0; i < lines.Length; i++)
            {
                if (bare[i].Trim().Length == 0) continue; // blank or comment-only
                if (!UsingLine.IsMatch(bare[i])) break;
                header = i + 1;
            }

            var body = string.Join("\n", bare.Skip(header));
            var source = new CSharpSource { LineCount = lines.Length };
            source.IsAsync = Regex.IsMatch(body, @"\bawait\b");
            source.IsExpression = allowExpression && IsSingleExpression(body);

            var userAliases = new HashSet<string>(
                bare.Take(header).SelectMany(l => UsingAlias.Matches(l).Cast<Match>().Select(m => m.Groups[1].Value)));

            foreach (var ns in DefaultUsings) source.Add($"using {ns};");
            foreach (var alias in UnityAliases.Where(a => !userAliases.Contains(a))) source.Add($"using {alias} = UnityEngine.{alias};");
            source.Add("#line 1");
            for (var i = 0; i < header; i++) source.Add(lines[i], i + 1);
            source.Add($"public static class {ClassName}");
            source.Add("{");
            source.Add(source.IsAsync
                ? $"    public static async System.Threading.Tasks.Task<object> {MethodName}()"
                : $"    public static object {MethodName}()");
            source.Add("    {");
            if (source.IsExpression) source.Add("return (");
            source.Add($"#line {header + 1}");
            for (var i = header; i < lines.Length; i++) source.Add(lines[i], i + 1);
            if (source.IsExpression)
            {
                source.Add(");");
            }
            else
            {
                var end = body.TrimEnd();
                // An expression statement sent without its ';' (e.g. "Debug.Log(1)" retried as statements).
                if (end.Length > 0 && !end.EndsWith(";", StringComparison.Ordinal) && !end.EndsWith("}", StringComparison.Ordinal))
                    source.Add(";");
                // Unreachable after a final return, which is only a warning; needed when some path falls through.
                source.Add("return null;");
            }
            source.Add("    }");
            source.Add("}");
            source.Text = string.Join("\n", source._lines) + "\n";
            return source;
        }

        void Add(string line, int userLine = 0)
        {
            _lines.Add(line);
            _lineMap.Add(userLine);
        }

        /// <summary>
        /// 1-based snippet line for a 0-based line of <see cref="Text"/>; generated lines map to the nearest snippet
        /// line before them (an error in the closing wrapper belongs to the end of the snippet).
        /// </summary>
        public int MapLine(int generatedLine)
        {
            generatedLine = Math.Max(0, Math.Min(generatedLine, _lineMap.Count - 1));
            for (var i = generatedLine; i >= 0; i--)
                if (_lineMap[i] > 0) return _lineMap[i];
            for (var i = generatedLine; i < _lineMap.Count; i++)
                if (_lineMap[i] > 0) return _lineMap[i];
            return 1;
        }

        /// <summary>True if the snippet's own text is on that generated line (columns then match too).</summary>
        public bool IsUserLine(int generatedLine) =>
            generatedLine >= 0 && generatedLine < _lineMap.Count && _lineMap[generatedLine] > 0;

        static bool IsSingleExpression(string body)
        {
            var text = body.Trim();
            if (text.Length == 0 || StatementStart.IsMatch(text)) return false;
            var depth = Depths(text);
            // A 'return' or ';' inside brackets belongs to a lambda or initializer within the expression.
            if (Regex.Matches(text, @"\breturn\b").Cast<Match>().Any(m => depth[m.Index] <= 0)) return false;
            for (var i = 0; i < text.Length; i++)
                if (text[i] == ';' && depth[i] <= 0) return false;
            return true;
        }

        /// <summary>Bracket nesting depth ((), [], {}) at each position.</summary>
        static int[] Depths(string text)
        {
            var depths = new int[text.Length];
            var depth = 0;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c == ')' || c == ']' || c == '}') depth--;
                depths[i] = depth;
                if (c == '(' || c == '[' || c == '{') depth++;
            }
            return depths;
        }

        /// <summary>
        /// Blanks out comments and the contents of string/char literals (line breaks are kept, so lines and
        /// columns stay aligned with the original) so keyword and ';' checks see only code. The holes of interpolated
        /// strings stay visible: they are code (an 'await' there makes the snippet async).
        /// </summary>
        internal static string StripCommentsAndLiterals(string code)
        {
            var sb = new StringBuilder(code);
            ScanCode(code, sb, 0, false);
            return sb.ToString();
        }

        /// <returns>The end of the code: the length, or in a hole the index of its closing '}'.</returns>
        static int ScanCode(string code, StringBuilder sb, int i, bool hole)
        {
            var depth = 0;
            while (i < code.Length)
            {
                var c = code[i];
                var next = i + 1 < code.Length ? code[i + 1] : '\0';
                if (c == '/' && next == '/')
                {
                    while (i < code.Length && code[i] != '\n') Blank(sb, i++);
                }
                else if (c == '/' && next == '*')
                {
                    Blank(sb, i++);
                    Blank(sb, i++);
                    while (i < code.Length && !(code[i] == '*' && i + 1 < code.Length && code[i + 1] == '/')) Blank(sb, i++);
                    if (i < code.Length) { Blank(sb, i++); Blank(sb, i++); }
                }
                else if (c == '"' || c == '\'' || ((c == '@' || c == '$') && (next == '"' || next == '@' || next == '$')))
                {
                    i = ScanLiteral(code, sb, i);
                }
                else if (hole && c == '}' && depth == 0)
                {
                    return i;
                }
                else if (hole && c == ':' && depth == 0 && next != ':' && (i == 0 || code[i - 1] != ':'))
                {
                    // Format specifier ("{x:0.00}"): literal text up to the closing brace.
                    while (i < code.Length && code[i] != '}' && code[i] != '\n') Blank(sb, i++);
                    return i;
                }
                else
                {
                    if (c == '(' || c == '[' || c == '{') depth++;
                    else if (c == ')' || c == ']' || c == '}') depth--;
                    i++;
                }
            }
            return i;
        }

        /// <returns>The index after the literal that starts at <paramref name="i"/> (at its prefix or quote).</returns>
        static int ScanLiteral(string code, StringBuilder sb, int i)
        {
            var verbatim = false;
            var dollars = 0;
            while (i < code.Length && (code[i] == '@' || code[i] == '$'))
            {
                verbatim |= code[i] == '@';
                if (code[i] == '$') dollars++;
                i++;
            }
            if (i >= code.Length) return i;
            var quote = code[i];

            var quotes = 0;
            while (quote == '"' && i + quotes < code.Length && code[i + quotes] == '"') quotes++;
            if (quotes >= 3)
            {
                // C# 11 raw string: ends at the same number of quotes; no escapes. Its holes are blanked too.
                i += quotes;
                while (i < code.Length)
                {
                    var run = 0;
                    while (i + run < code.Length && code[i + run] == '"') run++;
                    if (run >= quotes) return i + run;
                    for (var k = 0; k < Math.Max(run, 1); k++) Blank(sb, i++);
                }
                return i;
            }

            i++;
            while (i < code.Length)
            {
                var c = code[i];
                if (!verbatim && c == '\\' && i + 1 < code.Length)
                {
                    Blank(sb, i++);
                    Blank(sb, i++);
                    continue;
                }
                if (c == quote)
                {
                    if (verbatim && i + 1 < code.Length && code[i + 1] == quote)
                    {
                        Blank(sb, i++);
                        Blank(sb, i++);
                        continue;
                    }
                    return i + 1;
                }
                if (dollars > 0 && c == '{')
                {
                    if (i + 1 < code.Length && code[i + 1] == '{')
                    {
                        Blank(sb, i++);
                        Blank(sb, i++);
                        continue;
                    }
                    i = ScanCode(code, sb, i + 1, true);
                    if (i < code.Length && code[i] == '}') i++;
                    continue;
                }
                if (c == '\n' && !verbatim) return i; // unterminated: let the compiler report it
                Blank(sb, i++);
            }
            return i;
        }

        static void Blank(StringBuilder sb, int index)
        {
            if (index < sb.Length && sb[index] != '\n') sb[index] = ' ';
        }
    }
}
