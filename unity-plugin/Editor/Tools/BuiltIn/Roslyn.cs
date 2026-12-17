using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal sealed class CompilerDiagnostic
    {
        /// <summary>0-based, in the compiled text.</summary>
        public int Line;
        public int Column;
        public string Id;
        public string Message;
    }

    internal sealed class CompileOutput
    {
        /// <summary>The assembly image, or null if there were errors.</summary>
        public byte[] Image;
        public List<CompilerDiagnostic> Errors = new List<CompilerDiagnostic>();
    }

    /// <summary>
    /// Roslyn through reflection only, so the plugin never compiles against it: the Microsoft.CodeAnalysis.CSharp
    /// already loaded in the domain (any version from 3.8), otherwise the package's own copy in <c>Roslyn~/</c>
    /// (4.8.0, loaded on first use). Compile is thread-safe; <see cref="Get"/> is main-thread only.
    /// </summary>
    internal sealed class Roslyn
    {
        static readonly Version MinVersion = new Version(3, 8);
        const string CSharpName = "Microsoft.CodeAnalysis.CSharp";
        const string CommonName = "Microsoft.CodeAnalysis";

        static Roslyn _instance;
        static string _resolveDir;

        readonly object _parseOptions;
        readonly MethodInfo _withPreprocessorSymbols;
        readonly object _compilationOptions;
        readonly MethodInfo _parseText;
        readonly MethodInfo _createReference;
        readonly MethodInfo _createCompilation;
        readonly Type _syntaxTreeType;
        readonly Type _referenceType;
        readonly Dictionary<string, (DateTime, object)> _references = new Dictionary<string, (DateTime, object)>();

        Roslyn(Assembly csharp, Assembly common, string origin)
        {
            Version = csharp.GetName().Version;
            Origin = origin;
            _syntaxTreeType = RequireType(common, "Microsoft.CodeAnalysis.SyntaxTree");
            _referenceType = RequireType(common, "Microsoft.CodeAnalysis.MetadataReference");
            var outputKind = RequireType(common, "Microsoft.CodeAnalysis.OutputKind");
            var languageVersion = RequireType(csharp, "Microsoft.CodeAnalysis.CSharp.LanguageVersion");
            var parseOptionsType = RequireType(csharp, "Microsoft.CodeAnalysis.CSharp.CSharpParseOptions");
            var compilationOptionsType = RequireType(csharp, "Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions");

            var parseCtor = parseOptionsType.GetConstructors()
                .Where(c => c.GetParameters().FirstOrDefault()?.ParameterType == languageVersion)
                .OrderBy(c => c.GetParameters().Length).First();
            _parseOptions = parseCtor.Invoke(Fill(parseCtor.GetParameters(), Enum.Parse(languageVersion, "Latest")));
            _withPreprocessorSymbols = parseOptionsType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .First(m => m.Name == "WithPreprocessorSymbols" && m.GetParameters().Length == 1
                            && m.GetParameters()[0].ParameterType == typeof(IEnumerable<string>));

            var optionsCtor = compilationOptionsType.GetConstructors()
                .Where(c => c.GetParameters().FirstOrDefault()?.ParameterType == outputKind)
                .OrderByDescending(c => c.GetParameters().Length).First();
            _compilationOptions = optionsCtor.Invoke(Fill(optionsCtor.GetParameters(), Enum.Parse(outputKind, "DynamicallyLinkedLibrary")));

            _parseText = RequireType(csharp, "Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree").GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.Name == "ParseText")
                .Where(m =>
                {
                    var ps = m.GetParameters();
                    return ps.Length >= 2 && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == parseOptionsType;
                })
                .OrderBy(m => m.GetParameters().Length).First();
            _createReference = _referenceType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.Name == "CreateFromFile" && m.GetParameters()[0].ParameterType == typeof(string))
                .OrderBy(m => m.GetParameters().Length).First();
            _createCompilation = RequireType(csharp, "Microsoft.CodeAnalysis.CSharp.CSharpCompilation").GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.Name == "Create" && m.GetParameters().Length == 4)
                .First();
        }

        public Version Version { get; }

        /// <summary>Where this Roslyn came from: "domain" or the Roslyn~ path.</summary>
        public string Origin { get; }

        public string Description => $"Roslyn {Version.ToString(3)} ({(Origin == "domain" ? "already loaded in the domain" : "Roslyn~")})";

        /// <summary>Main thread.</summary>
        /// <exception cref="ToolException">No usable Roslyn.</exception>
        public static Roslyn Get()
        {
            if (_instance != null) return _instance;

            var csharp = Loaded(CSharpName);
            var origin = "domain";
            if (csharp == null)
            {
                var dir = OwnCopyDirectory();
                var csharpFile = Path.Combine(dir, CSharpName + ".dll");
                if (!File.Exists(csharpFile))
                    throw new ToolException(
                        $"run_csharp needs Roslyn: none is loaded in the domain and {csharpFile} does not exist " +
                        "(restore it with unity-plugin/Roslyn~/fetch.sh)");
                InstallResolver(dir);
                Assembly.LoadFrom(Path.Combine(dir, CommonName + ".dll"));
                csharp = Assembly.LoadFrom(csharpFile);
                origin = dir;
            }

            var version = csharp.GetName().Version;
            if (version < MinVersion)
                throw new ToolException(
                    $"run_csharp needs Roslyn {MinVersion} or newer, but {CSharpName} {version} is already loaded in the " +
                    $"domain (from {SafeLocation(csharp)}) and a second copy cannot be loaded next to it");

            var common = Loaded(CommonName) ?? Assembly.Load(csharp.GetReferencedAssemblies().First(a => a.Name == CommonName));
            try
            {
                return _instance = new Roslyn(csharp, common, origin);
            }
            catch (Exception e) when (!(e is ToolException))
            {
                throw new ToolException($"Roslyn {version} from {SafeLocation(csharp)} has an unexpected API: {e.Message}");
            }
        }

        /// <summary>Thread-safe.</summary>
        /// <param name="defines">Preprocessor symbols (UNITY_EDITOR…): without them '#if' and [Conditional] calls such as Debug.Assert drop code.</param>
        public CompileOutput Compile(string assemblyName, string source, IEnumerable<string> defines, IEnumerable<string> referencePaths)
        {
            var parseOptions = _withPreprocessorSymbols.Invoke(_parseOptions, new object[] { defines });
            var tree = Call(_parseText, null, source, parseOptions);
            var trees = Array.CreateInstance(_syntaxTreeType, 1);
            trees.SetValue(tree, 0);

            var references = new List<object>();
            lock (_references)
            {
                foreach (var path in referencePaths)
                {
                    var reference = Reference(path);
                    if (reference != null) references.Add(reference);
                }
            }
            var referenceArray = Array.CreateInstance(_referenceType, references.Count);
            for (var i = 0; i < references.Count; i++) referenceArray.SetValue(references[i], i);

            var compilation = _createCompilation.Invoke(null, new[] { assemblyName, trees, referenceArray, _compilationOptions });
            var emit = compilation.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.Name == "Emit" && m.GetParameters().FirstOrDefault()?.ParameterType == typeof(Stream))
                .OrderBy(m => m.GetParameters().Length).First();

            using var pe = new MemoryStream();
            var result = Call(emit, compilation, pe);
            var output = new CompileOutput();
            var success = (bool)result.GetType().GetProperty("Success").GetValue(result);
            foreach (var diagnostic in (IEnumerable)result.GetType().GetProperty("Diagnostics").GetValue(result))
            {
                if (Prop(diagnostic, "Severity").ToString() != "Error") continue;
                var span = Prop(diagnostic, "Location").GetType().GetMethod("GetLineSpan", Type.EmptyTypes)
                    .Invoke(Prop(diagnostic, "Location"), null);
                var start = Prop(span, "StartLinePosition");
                output.Errors.Add(new CompilerDiagnostic
                {
                    Line = (int)Prop(start, "Line"),
                    Column = (int)Prop(start, "Character"),
                    Id = (string)Prop(diagnostic, "Id"),
                    Message = (string)diagnostic.GetType().GetMethod("GetMessage", new[] { typeof(IFormatProvider) })
                        .Invoke(diagnostic, new object[] { CultureInfo.InvariantCulture }),
                });
            }
            if (success) output.Image = pe.ToArray();
            else if (output.Errors.Count == 0) output.Errors.Add(new CompilerDiagnostic { Id = "?", Message = "emit failed without errors" });
            return output;
        }

        object Reference(string path)
        {
            DateTime stamp;
            try { stamp = File.GetLastWriteTimeUtc(path); }
            catch (Exception) { return null; }
            if (_references.TryGetValue(path, out var cached) && cached.Item1 == stamp) return cached.Item2;
            object reference;
            try { reference = Call(_createReference, null, path); }
            catch (Exception) { reference = null; } // unreadable or not an assembly: compile without it
            _references[path] = (stamp, reference);
            return reference;
        }

        static string OwnCopyDirectory()
        {
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(Roslyn).Assembly);
            if (package == null || string.IsNullOrEmpty(package.resolvedPath))
                throw new ToolException("run_csharp: cannot locate the com.kensei.unitymcp package folder to load its Roslyn~ copy");
            return Path.Combine(package.resolvedPath, "Roslyn~");
        }

        /// <summary>
        /// Roslyn's own dependencies come from the same folder, unless the domain already has a version at least as
        /// new. The handler sees every failed load in the domain, so it answers only Roslyn~'s own requests (or
        /// anonymous ones) for an assembly it has in a version that satisfies the request.
        /// </summary>
        static void InstallResolver(string dir)
        {
            if (_resolveDir != null) return;
            _resolveDir = Path.GetFullPath(dir);
            AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
            {
                try
                {
                    var requester = args.RequestingAssembly;
                    if (requester != null && !IsInResolveDir(requester)) return null;
                    var requested = new AssemblyName(args.Name);
                    var file = Path.Combine(_resolveDir, requested.Name + ".dll");
                    if (!File.Exists(file)) return null;
                    var own = AssemblyName.GetAssemblyName(file);
                    if (!Satisfies(own, requested)) return null;
                    return Loaded(requested.Name, requested.Version) ?? Assembly.LoadFrom(file);
                }
                catch (Exception)
                {
                    return null; // never break someone else's load with our error
                }
            };
        }

        static bool IsInResolveDir(Assembly assembly)
        {
            var location = SafeLocation(assembly);
            return location.StartsWith(_resolveDir + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }

        static bool Satisfies(AssemblyName candidate, AssemblyName requested)
        {
            if (requested.Version != null && candidate.Version < requested.Version) return false;
            var token = requested.GetPublicKeyToken();
            return token == null || token.Length == 0 || token.SequenceEqual(candidate.GetPublicKeyToken() ?? Array.Empty<byte>());
        }

        static Assembly Loaded(string name, Version minVersion = null) =>
            AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a =>
            {
                var n = a.GetName();
                return n.Name == name && (minVersion == null || n.Version >= minVersion);
            });

        static string SafeLocation(Assembly assembly)
        {
            try { return string.IsNullOrEmpty(assembly.Location) ? "memory" : assembly.Location; }
            catch (Exception) { return "?"; }
        }

        static Type RequireType(Assembly assembly, string name) =>
            assembly.GetType(name) ?? throw new MissingMemberException($"{name} not found in {assembly.GetName().Name}");

        static object Prop(object target, string property) => target.GetType().GetProperty(property).GetValue(target);

        static object Call(MethodInfo method, object target, params object[] leading) =>
            method.Invoke(target, Fill(method.GetParameters(), leading));

        /// <summary>The leading arguments, then each remaining parameter's default.</summary>
        static object[] Fill(ParameterInfo[] parameters, params object[] leading)
        {
            var args = new object[parameters.Length];
            for (var i = 0; i < parameters.Length; i++)
            {
                if (i < leading.Length) args[i] = leading[i];
                else if (parameters[i].HasDefaultValue && parameters[i].DefaultValue != null)
                {
                    var value = parameters[i].DefaultValue;
                    // Some runtimes report an enum default as its underlying integer.
                    args[i] = parameters[i].ParameterType.IsEnum && !(value is Enum) ? Enum.ToObject(parameters[i].ParameterType, value) : value;
                }
                else args[i] = parameters[i].ParameterType.IsValueType ? Activator.CreateInstance(parameters[i].ParameterType) : null;
            }
            return args;
        }
    }
}
