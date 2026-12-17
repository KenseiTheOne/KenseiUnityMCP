using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal enum TargetKind
    {
        InstanceId,
        AssetPath,
        Hierarchy,
    }

    /// <summary>A parsed <c>target</c>: an instance id, an asset path, or a hierarchy path optionally narrowed to a scene.</summary>
    internal readonly struct TargetSpec
    {
        public TargetSpec(TargetKind kind, int id = 0, string path = null, string scene = null)
        {
            Kind = kind;
            Id = id;
            Path = path;
            Scene = scene;
        }

        public TargetKind Kind { get; }
        public int Id { get; }
        public string Path { get; }

        /// <summary>The <c>SceneName:</c> prefix of a hierarchy path, or null.</summary>
        public string Scene { get; }

        public override string ToString() => Kind switch
        {
            TargetKind.InstanceId => Id.ToString(CultureInfo.InvariantCulture),
            TargetKind.AssetPath => Path,
            _ => Scene == null ? Path : $"{Scene}:{Path}",
        };
    }

    /// <summary>
    /// The one way every scene/asset tool addresses objects. Hierarchy lookups walk the
    /// transform tree segment by segment, so they touch only the matching branches; searches that have to look at every
    /// object (suggestions, find_objects) stop after <see cref="MaxVisited"/> objects.
    /// </summary>
    internal static class Targets
    {
        public const int MaxVisited = 50_000;
        const int MaxListed = 10;
        const int MaxSuggestions = 5;

        static readonly Regex IdPattern = new Regex(@"^-?\d{1,10}\z", RegexOptions.CultureInvariant);

        // ------------------------------------------------------------------ parsing

        /// <param name="isSceneName">Whether a <c>Name:</c> prefix names a loaded scene (otherwise the colon is part of the path).</param>
        /// <exception cref="InvalidParamsException">Not a string or an integer, or an empty path.</exception>
        public static TargetSpec Parse(JToken token, Func<string, bool> isSceneName, string what = "target")
        {
            if (token == null || token.Type == JTokenType.Null) throw new InvalidParamsException($"'{what}' must not be null");
            if (token.Type == JTokenType.Integer)
            {
                var value = (long)token;
                if (value < int.MinValue || value > int.MaxValue) throw new InvalidParamsException($"'{what}': {value} is not an instance id");
                return new TargetSpec(TargetKind.InstanceId, (int)value);
            }
            if (token.Type != JTokenType.String)
                throw new InvalidParamsException($"'{what}' must be an instance id (number), an asset path (Assets/…) or a hierarchy path (Root/Child)");

            var text = ((string)token).Trim();
            if (text.Length == 0) throw new InvalidParamsException($"'{what}' must not be empty");
            if (IdPattern.IsMatch(text) && int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id))
                return new TargetSpec(TargetKind.InstanceId, id);
            if (IsAssetPath(text)) return new TargetSpec(TargetKind.AssetPath, path: text.TrimEnd('/'));

            string scene = null;
            var colon = text.IndexOf(':');
            if (colon >= 0 && isSceneName != null && isSceneName(text.Substring(0, colon)))
            {
                scene = text.Substring(0, colon);
                text = text.Substring(colon + 1);
            }
            text = text.Trim('/');
            if (text.Length == 0) throw new InvalidParamsException($"'{what}': the hierarchy path is empty");
            if (text.Split('/').Any(s => s.Length == 0)) throw new InvalidParamsException($"'{what}': empty name in hierarchy path '{text}'");
            return new TargetSpec(TargetKind.Hierarchy, path: text, scene: scene);
        }

        public static bool IsAssetPath(string text) =>
            text == "Assets" || text == "Packages"
            || text.StartsWith("Assets/", StringComparison.Ordinal) || text.StartsWith("Packages/", StringComparison.Ordinal);

        // ------------------------------------------------------------------ resolution

        /// <summary>The object, component or asset <paramref name="token"/> names (for a prefab path, its root GameObject).</summary>
        /// <exception cref="ToolException">Not found or ambiguous; the message lists matches or similar paths.</exception>
        public static Object Resolve(JToken token, string what = "target")
        {
            var spec = Parse(token, IsLoadedSceneName, what);
            switch (spec.Kind)
            {
                case TargetKind.InstanceId:
                    var obj = EditorUtility.EntityIdToObject(spec.Id);
                    if (obj == null) throw new ToolException($"No object with instance id {spec.Id} (destroyed, or from an earlier Editor session)");
                    return obj;
                case TargetKind.AssetPath:
                    return LoadAsset(spec.Path);
                default:
                    return FindInHierarchy(spec);
            }
        }

        /// <summary>A GameObject: a component's owner, a prefab asset's root, or the object itself.</summary>
        public static GameObject ResolveGameObject(JToken token, string what = "target", bool allowAsset = false)
        {
            var obj = Resolve(token, what);
            var go = obj as GameObject ?? (obj as Component)?.gameObject;
            if (go == null) throw new ToolException($"'{what}' {Describe(obj)} is not a GameObject or component");
            if (!allowAsset && EditorUtility.IsPersistent(go))
                throw new ToolException($"'{what}' {Describe(go)} is part of an asset; open it with open_prefab to change its structure");
            return go;
        }

        public static Object LoadAsset(string path)
        {
            var asset = AssetDatabase.LoadMainAssetAtPath(path);
            if (asset != null) return asset;
            var message = $"No asset at '{path}'";
            var inPrefab = path.IndexOf(".prefab/", StringComparison.OrdinalIgnoreCase);
            if (inPrefab > 0)
            {
                var prefabPath = path.Substring(0, inPrefab + ".prefab".Length);
                if (AssetDatabase.LoadMainAssetAtPath(prefabPath) is GameObject prefabRoot)
                    throw new ToolException($"{message}: objects inside a prefab asset have no asset path. Read them with get_hierarchy " +
                                            $"root=\"{prefabPath}\" (ids) and get_object by id, or open_prefab \"{prefabPath}\" and address " +
                                            $"\"{prefabRoot.name}/{path.Substring(inPrefab + ".prefab/".Length)}\" to change them");
            }
            var similar = TakeSuggestion() ? SimilarAssets(path) : new List<string>();
            throw new ToolException(message + (similar.Count > 0 ? $". Similar: {string.Join(", ", similar)}" : ""));
        }

        /// <summary>Assets whose file name is close to the wanted one, those in the same folder first.</summary>
        static List<string> SimilarAssets(string path)
        {
            var name = System.IO.Path.GetFileNameWithoutExtension(path);
            if (name.Length == 0) return new List<string>();
            var folder = System.IO.Path.GetDirectoryName(path)?.Replace('\\', '/') ?? "";
            var wanted = name.ToLowerInvariant();
            var cap = Math.Max(2, wanted.Length / 3);
            var candidates = AssetDatabase.FindAssets(name).Take(500).Select(AssetDatabase.GUIDToAssetPath);
            if (AssetDatabase.IsValidFolder(folder))
                candidates = candidates.Concat(AssetDatabase.FindAssets("", new[] { folder }).Take(500).Select(AssetDatabase.GUIDToAssetPath));
            return candidates.Distinct()
                .Select(c => (path: c, score: NameScore(System.IO.Path.GetFileNameWithoutExtension(c).ToLowerInvariant(), wanted, cap)))
                .Where(c => c.score <= cap + 1)
                .OrderBy(c => c.score)
                .ThenBy(c => string.Equals(System.IO.Path.GetDirectoryName(c.path)?.Replace('\\', '/'), folder, StringComparison.Ordinal) ? 0 : 1)
                .Take(MaxSuggestions).Select(c => c.path).ToList();
        }

        /// <summary>0 for the same name, 1 when one contains the other (3+ chars), else the capped edit distance + 1.</summary>
        static int NameScore(string candidate, string wanted, int cap) =>
            candidate == wanted ? 0
            : (candidate.Contains(wanted) || wanted.Contains(candidate)) && Math.Min(candidate.Length, wanted.Length) >= 3
              && Math.Max(candidate.Length, wanted.Length) <= 2 * Math.Min(candidate.Length, wanted.Length) ? 1
            : Distance(candidate, wanted, cap) + 1;

        // ------------------------------------------------------------------ suggestion budget

        // Suggestions ("Similar: …") search every object or the whole AssetDatabase. One call that misses many
        // targets (set_selection, modify_object) computes them for the first few misses only.
        static int _suggestionsLeft = int.MaxValue;

        static bool TakeSuggestion()
        {
            if (_suggestionsLeft <= 0) return false;
            _suggestionsLeft--;
            return true;
        }

        /// <summary>Within the returned scope, at most <paramref name="count"/> failed lookups compute suggestions.</summary>
        public static IDisposable LimitSuggestions(int count)
        {
            var previous = _suggestionsLeft;
            _suggestionsLeft = Math.Min(count, previous);
            return new RestoreSuggestions(previous);
        }

        sealed class RestoreSuggestions : IDisposable
        {
            readonly int _previous;
            public RestoreSuggestions(int previous) => _previous = previous;
            public void Dispose() => _suggestionsLeft = _previous;
        }

        static Object FindInHierarchy(TargetSpec spec)
        {
            var segments = spec.Path.Split('/');
            List<Container> containers;
            if (spec.Scene != null)
            {
                containers = Containers().Where(c => c.Scene.HasValue && SceneLabel(c.Scene.Value) == spec.Scene).ToList();
            }
            else
            {
                var stage = PrefabStageUtility.GetCurrentPrefabStage();
                if (stage != null)
                {
                    var inPrefab = Walk(new[] { stage.prefabContentsRoot.transform }, segments, out _);
                    if (inPrefab.Count == 1) return inPrefab[0].gameObject;
                    if (inPrefab.Count > 1) throw Ambiguous(spec, inPrefab);
                }
                containers = Containers().Where(c => c.Scene.HasValue).ToList();
            }

            var matches = new List<Transform>();
            Transform deepest = null;
            var deepestLevel = -1;
            foreach (var container in containers)
            {
                matches.AddRange(Walk(container.Roots(), segments, out var partial));
                if (partial.level > deepestLevel) (deepest, deepestLevel) = (partial.parent, partial.level);
            }
            if (matches.Count == 1) return matches[0].gameObject;
            if (matches.Count > 1) throw Ambiguous(spec, matches);
            throw NotFound(spec, segments, deepest);
        }

        /// <summary>Transforms at <paramref name="segments"/> below <paramref name="roots"/> (the first segment names a root).</summary>
        /// <param name="partial">The deepest level reached with a match and one of the transforms there (for "children of …" hints).</param>
        static List<Transform> Walk(IEnumerable<Transform> roots, string[] segments, out (Transform parent, int level) partial)
        {
            partial = (null, -1);
            var current = roots.Where(t => t != null && t.name == segments[0]).ToList();
            for (var level = 1; level < segments.Length && current.Count > 0; level++)
            {
                partial = (current[0], level - 1);
                var next = new List<Transform>();
                foreach (var parent in current)
                    for (var i = 0; i < parent.childCount; i++)
                    {
                        var child = parent.GetChild(i);
                        if (child.name == segments[level]) next.Add(child);
                    }
                current = next;
            }
            return current;
        }

        static ToolException Ambiguous(TargetSpec spec, List<Transform> matches)
        {
            var listed = matches.Take(MaxListed).Select(t => $"{ShownPath(t.gameObject)} #{t.gameObject.GetInstanceID()}");
            var more = matches.Count > MaxListed ? $" (… {matches.Count - MaxListed} more)" : "";
            return new ToolException($"'{spec}' matches {matches.Count} objects: {string.Join(", ", listed)}{more}. " +
                                     "Pass the instance id, or a SceneName: prefix if they are in different scenes");
        }

        static ToolException NotFound(TargetSpec spec, string[] segments, Transform deepest)
        {
            var where = spec.Scene != null ? $"scene '{spec.Scene}'" : PrefabStageUtility.GetCurrentPrefabStage() != null ? "Prefab Mode or the loaded scenes" : "the loaded scenes";
            var message = $"No object '{spec.Path}' in {where}";
            if (spec.Scene == null && spec.Path.Contains(':'))
                message += $" (a 'SceneName:' prefix must name a loaded scene: {string.Join(", ", LoadedSceneLabels())})";

            if (deepest != null)
            {
                var children = Enumerable.Range(0, Math.Min(deepest.childCount, 20)).Select(i => ShownName(deepest.GetChild(i))).ToList();
                if (deepest.childCount > 20) children.Add($"… {deepest.childCount - 20} more");
                message += children.Count > 0
                    ? $". '{DisplayPath(deepest.gameObject)}' has children: {string.Join(", ", children)}"
                    : $". '{DisplayPath(deepest.gameObject)}' has no children";
            }

            var similar = TakeSuggestion() ? Similar(segments[segments.Length - 1]) : new List<string>();
            if (similar.Count > 0) message += $". Similar: {string.Join(", ", similar)}";
            if (spec.Scene != null)
                message += $". (For a root object literally named '{spec.Scene}:{spec.Path.Split('/')[0]}' write the scene prefix twice, or use its id)";
            return new ToolException(message);
        }

        /// <summary>Objects whose name is close to <paramref name="name"/> (bounded search).</summary>
        static List<string> Similar(string name)
        {
            var wanted = name.ToLowerInvariant();
            var maxDistance = Math.Max(2, wanted.Length / 3);
            var scored = new List<(int score, Transform t)>();
            var visited = 0;
            foreach (var container in Containers())
                foreach (var t in Traverse(container.Roots(), true))
                {
                    if (++visited > MaxVisited) break;
                    var score = NameScore(t.name.ToLowerInvariant(), wanted, maxDistance);
                    if (score <= maxDistance + 1) scored.Add((score, t));
                }
            return scored.OrderBy(s => s.score).Take(MaxSuggestions)
                .Select(s => $"{ShownPath(s.t.gameObject)} #{s.t.gameObject.GetInstanceID()}").ToList();
        }

        /// <summary>Levenshtein distance, or <paramref name="cap"/>+1 once it is certainly larger than <paramref name="cap"/>.</summary>
        internal static int Distance(string a, string b, int cap)
        {
            if (Math.Abs(a.Length - b.Length) > cap) return cap + 1;
            var previous = new int[b.Length + 1];
            var current = new int[b.Length + 1];
            for (var j = 0; j <= b.Length; j++) previous[j] = j;
            for (var i = 1; i <= a.Length; i++)
            {
                current[0] = i;
                var rowMin = current[0];
                for (var j = 1; j <= b.Length; j++)
                {
                    var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
                    rowMin = Math.Min(rowMin, current[j]);
                }
                if (rowMin > cap) return cap + 1;
                (previous, current) = (current, previous);
            }
            return Math.Min(previous[b.Length], cap + 1);
        }

        // ------------------------------------------------------------------ containers and paths

        /// <summary>A place objects live in: the open Prefab Mode stage (no Scene) or a loaded scene.</summary>
        internal readonly struct Container
        {
            public Container(Scene? scene, GameObject prefabRoot)
            {
                Scene = scene;
                PrefabRoot = prefabRoot;
            }

            public Scene? Scene { get; }
            public GameObject PrefabRoot { get; }

            public IEnumerable<Transform> Roots() => Scene.HasValue
                ? Scene.Value.GetRootGameObjects().Select(g => g.transform)
                : new[] { PrefabRoot.transform };
        }

        /// <summary>The Prefab Mode contents first (if open), then every loaded scene.</summary>
        public static List<Container> Containers()
        {
            var result = new List<Container>();
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && stage.prefabContentsRoot != null) result.Add(new Container(null, stage.prefabContentsRoot));
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded) result.Add(new Container(scene, null));
            }
            return result;
        }

        /// <summary>Depth-first, parents before children; <paramref name="includeInactive"/>=false skips inactive subtrees.</summary>
        public static IEnumerable<Transform> Traverse(IEnumerable<Transform> roots, bool includeInactive)
        {
            var stack = new Stack<Transform>();
            foreach (var root in roots.Reverse()) stack.Push(root);
            while (stack.Count > 0)
            {
                var t = stack.Pop();
                if (t == null || (!includeInactive && !t.gameObject.activeSelf)) continue;
                yield return t;
                for (var i = t.childCount - 1; i >= 0; i--) stack.Push(t.GetChild(i));
            }
        }

        public static bool IsLoadedSceneName(string name)
        {
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded && SceneLabel(scene) == name) return true;
            }
            return false;
        }

        /// <summary>The name used in <c>SceneName:</c> prefixes ("Untitled" for a never-saved scene).</summary>
        public static string SceneLabel(Scene scene) => string.IsNullOrEmpty(scene.name) ? "Untitled" : scene.name;

        public static string PathOf(Transform t)
        {
            var names = new List<string>();
            for (; t != null; t = t.parent) names.Add(t.name);
            names.Reverse();
            return string.Join("/", names);
        }

        /// <summary>
        /// The hierarchy path that <see cref="Resolve"/> accepts back: prefixed with the scene name when several scenes
        /// are loaded or Prefab Mode is open (Prefab Mode objects are never prefixed: they are searched first).
        /// </summary>
        public static string DisplayPath(GameObject go)
        {
            var path = PathOf(go.transform);
            if (EditorUtility.IsPersistent(go)) return path;
            if (PrefabStageUtility.GetPrefabStage(go) != null) return path;
            var loaded = 0;
            for (var i = 0; i < SceneManager.sceneCount; i++)
                if (SceneManager.GetSceneAt(i).isLoaded) loaded++;
            var needsPrefix = loaded > 1 || PrefabStageUtility.GetCurrentPrefabStage() != null;
            return needsPrefix && go.scene.IsValid() ? $"{SceneLabel(go.scene)}:{path}" : path;
        }

        /// <summary>
        /// Whether a hierarchy path can name this object: no '/', no leading/trailing spaces, not empty, and for a root
        /// nothing that parses as an instance id, an asset path or a "SceneName:" prefix.
        /// </summary>
        public static bool IsAddressableName(string name, bool root)
        {
            if (name.Length == 0 || name.IndexOf('/') >= 0 || name.Trim() != name) return false;
            if (!root) return true;
            if (IdPattern.IsMatch(name) || IsAssetPath(name)) return false;
            var colon = name.IndexOf(':');
            return colon < 0 || !IsLoadedSceneName(name.Substring(0, colon));
        }

        /// <summary>The name as hierarchy listings print it: as is, or JSON-quoted when a path cannot address it.</summary>
        public static string ShownName(Transform t) =>
            IsAddressableName(t.name, t.parent == null) ? t.name : Json.Serialize(new JValue(t.name));

        /// <summary><see cref="DisplayPath"/>, with each name a path cannot address JSON-quoted (such objects need their id).</summary>
        public static string ShownPath(GameObject go)
        {
            var path = DisplayPath(go);
            var addressable = true;
            for (var t = go.transform; t != null && addressable; t = t.parent) addressable = IsAddressableName(t.name, t.parent == null);
            if (addressable) return path;
            var names = new List<string>();
            for (var t = go.transform; t != null; t = t.parent) names.Add(ShownName(t));
            names.Reverse();
            var prefix = path.Length > PathOf(go.transform).Length ? path.Substring(0, path.Length - PathOf(go.transform).Length) : "";
            return prefix + string.Join("/", names);
        }

        /// <summary>
        /// A note for changes made while Prefab Mode is open to an object that is in a scene, not in the prefab (a
        /// hierarchy path falls back to the scenes when the prefab has no match), or "".
        /// </summary>
        public static string StageNote(Object obj)
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            var go = obj as GameObject ?? (obj as Component)?.gameObject;
            if (stage == null || go == null || EditorUtility.IsPersistent(go) || PrefabStageUtility.GetPrefabStage(go) != null) return "";
            return $"\nNote: Prefab Mode is open ({stage.assetPath}), but this object is in scene {SceneLabel(go.scene)}, not in the prefab.";
        }

        /// <summary>Short human-readable reference: "Path #id", "Path [Type] #id" or "Assets/x.mat (Material)".</summary>
        public static string Describe(Object obj)
        {
            if (obj == null) return "null";
            if (EditorUtility.IsPersistent(obj))
            {
                var path = AssetDatabase.GetAssetPath(obj);
                if (string.IsNullOrEmpty(path) || AssetDatabase.IsMainAsset(obj) && !(obj is Component))
                    return string.IsNullOrEmpty(path) ? $"{obj.name} ({obj.GetType().Name}) #{obj.GetInstanceID()}" : $"{path} ({obj.GetType().Name})";
            }
            switch (obj)
            {
                case GameObject go: return $"{DisplayPath(go)} #{go.GetInstanceID()}";
                case Component c: return $"{DisplayPath(c.gameObject)} [{c.GetType().Name}] #{c.GetInstanceID()}";
                default:
                    var assetPath = AssetDatabase.GetAssetPath(obj);
                    return string.IsNullOrEmpty(assetPath)
                        ? $"{obj.name} ({obj.GetType().Name}) #{obj.GetInstanceID()}"
                        : $"{assetPath} → {obj.name} ({obj.GetType().Name}) #{obj.GetInstanceID()}";
            }
        }

        /// <summary>
        /// A reference as get_object prints it and modify_object accepts it back: <c>{"ref": "Assets/…", "type"}</c>
        /// for a main asset, <c>{"ref": id, "path", "type"}</c> for scene objects and sub-assets.
        /// </summary>
        public static JToken RefJson(Object obj, int instanceId)
        {
            if (obj == null) return instanceId == 0 ? JValue.CreateNull() : new JObject { ["missing"] = instanceId };
            var type = obj.GetType().Name;
            if (EditorUtility.IsPersistent(obj))
            {
                var path = AssetDatabase.GetAssetPath(obj);
                if (AssetDatabase.IsMainAsset(obj) && IsAssetPath(path)) return new JObject { ["ref"] = path, ["type"] = type };
                var json = new JObject { ["ref"] = obj.GetInstanceID() };
                if (IsAssetPath(path)) json["path"] = path;
                json["name"] = obj.name;
                json["type"] = type;
                return json;
            }
            var go = obj as GameObject ?? (obj as Component)?.gameObject;
            return go != null
                ? new JObject { ["ref"] = obj.GetInstanceID(), ["path"] = DisplayPath(go), ["type"] = type }
                : new JObject { ["ref"] = obj.GetInstanceID(), ["name"] = obj.name, ["type"] = type };
        }

        // ------------------------------------------------------------------ components and types

        /// <summary>
        /// The component <paramref name="spec"/> names on <paramref name="go"/>: "Type", "Namespace.Type" or "Type#n" (the
        /// n-th of that type, from 0), matching a base type too ("Collider#1"); "GameObject" is the object itself. A
        /// base type without '#n' that several components derive from is ambiguous (an error lists them).
        /// </summary>
        public static Object FindComponent(GameObject go, string spec)
        {
            var (name, index) = ParseComponentSpec(spec);
            if (name == "GameObject") return go;
            var (matches, byBaseType) = MatchComponents(go, name);
            if (byBaseType && matches.Count > 1 && spec.Trim().LastIndexOf('#') < 0)
            {
                var labels = ComponentLabels(go).Where(l => matches.Contains(l.component)).Select(l => l.label).ToList();
                throw new ToolException($"'{name}' matches {matches.Count} components of {Describe(go)}: {string.Join(", ", labels)}; " +
                                        $"pass one of these labels (or '{name}#1' for the second)");
            }
            if (index < matches.Count) return matches[index];
            var present = string.Join(", ", ComponentLabels(go).Select(l => l.label));
            throw new ToolException(matches.Count == 0
                ? $"{Describe(go)} has no component '{name}'. Components: {present}"
                : $"{Describe(go)} has {matches.Count} '{name}' component(s); '#{index}' is out of range (counted from 0). Components: {present}");
        }

        /// <summary>
        /// For reading: every component <paramref name="spec"/> matches ("AudioSource" or "Collider" → all of them;
        /// "Type#n" → that one).
        /// </summary>
        public static List<Object> FindComponents(GameObject go, string spec)
        {
            var (name, _) = ParseComponentSpec(spec);
            if (name == "GameObject" || spec.Trim().LastIndexOf('#') >= 0) return new List<Object> { FindComponent(go, spec) };
            var (matches, _) = MatchComponents(go, name);
            if (matches.Count == 0) FindComponent(go, spec); // throws with the list of components
            return matches.Cast<Object>().ToList();
        }

        static (List<Component> matches, bool byBaseType) MatchComponents(GameObject go, string name)
        {
            var components = go.GetComponents<Component>();
            var matches = components.Where(c => c != null && TypeMatches(c.GetType(), name, false)).ToList();
            if (matches.Count == 0) matches = components.Where(c => c != null && TypeMatches(c.GetType(), name, true)).ToList();
            if (matches.Count > 0) return (matches, false);
            return (components.Where(c => c != null && BaseTypes(c.GetType()).Any(t => TypeMatches(t, name, false))).ToList(), true);
        }

        /// <exception cref="InvalidParamsException">Malformed spec.</exception>
        internal static (string name, int index) ParseComponentSpec(string spec)
        {
            spec = spec?.Trim() ?? "";
            if (spec.Length == 0) throw new InvalidParamsException("component name must not be empty");
            var hash = spec.LastIndexOf('#');
            if (hash < 0) return (spec, 0);
            if (hash == 0 || !int.TryParse(spec.Substring(hash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                throw new InvalidParamsException($"component '{spec}': expected 'TypeName' or 'TypeName#index'");
            return (spec.Substring(0, hash), index);
        }

        /// <summary>Components with their labels: "Type" for the first of a type, "Type#1", "Type#2" for the next ones.</summary>
        public static List<(string label, Component component)> ComponentLabels(GameObject go)
        {
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            var result = new List<(string, Component)>();
            foreach (var c in go.GetComponents<Component>())
            {
                var name = c == null ? "MissingScript" : c.GetType().Name;
                seen.TryGetValue(name, out var n);
                seen[name] = n + 1;
                result.Add((n == 0 ? name : $"{name}#{n}", c));
            }
            return result;
        }

        static bool TypeMatches(Type type, string name, bool ignoreCase)
        {
            var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(type.Name, name, comparison) || string.Equals(type.FullName, name, comparison);
        }

        static IEnumerable<Type> BaseTypes(Type type)
        {
            for (var t = type.BaseType; t != null && t != typeof(Component) && t != typeof(Object); t = t.BaseType) yield return t;
        }

        /// <summary>A component type by short or full name (case-insensitive if nothing matches exactly).</summary>
        /// <exception cref="ToolException">Unknown or ambiguous name.</exception>
        public static Type FindComponentType(string name) => FindType<Component>(name, "component type");

        public static Type FindType<T>(string name, string what)
        {
            name = name?.Trim() ?? "";
            if (name.Length == 0) throw new InvalidParamsException($"{what} name must not be empty");
            var all = TypeCache.GetTypesDerivedFrom<T>().Append(typeof(T)).ToList();
            var matches = all.Where(t => TypeMatches(t, name, false)).Distinct().ToList();
            if (matches.Count == 0) matches = all.Where(t => TypeMatches(t, name, true)).Distinct().ToList();
            if (matches.Count == 1) return matches[0];
            if (matches.Count > 1)
            {
                // A short name shared by several types: prefer the one from UnityEngine, as a user would mean.
                var engine = matches.Where(t => t.Namespace == "UnityEngine").ToList();
                if (engine.Count == 1) return engine[0];
                throw new ToolException($"{what} '{name}' is ambiguous: {string.Join(", ", matches.Select(t => t.FullName).Take(MaxListed))}; pass the full name");
            }
            var similar = all.Where(t => t.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0 || Distance(t.Name.ToLowerInvariant(), name.ToLowerInvariant(), 2) <= 2)
                .Select(t => t.Name).Distinct().Take(MaxSuggestions).ToList();
            throw new ToolException($"Unknown {what} '{name}'" + (similar.Count > 0 ? $". Similar: {string.Join(", ", similar)}" : ""));
        }

        /// <summary>A loaded scene by name, label ("Untitled") or path.</summary>
        public static Scene FindLoadedScene(string nameOrPath)
        {
            var wanted = nameOrPath.Trim();
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.path == wanted || SceneLabel(scene) == wanted || scene.name == wanted)
                {
                    if (!scene.isLoaded) throw new ToolException($"Scene '{wanted}' is in the hierarchy but not loaded");
                    return scene;
                }
            }
            throw new ToolException($"No loaded scene '{wanted}'. Loaded: {string.Join(", ", LoadedSceneLabels())}");
        }

        public static IEnumerable<string> LoadedSceneLabels()
        {
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                yield return string.IsNullOrEmpty(scene.path) ? SceneLabel(scene) : $"{SceneLabel(scene)} ({scene.path})";
            }
        }
    }
}
