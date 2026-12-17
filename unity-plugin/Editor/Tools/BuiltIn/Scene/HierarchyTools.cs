using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Component = UnityEngine.Component;
using Object = UnityEngine.Object;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal enum PrimitiveKind
    {
        Cube,
        Sphere,
        Capsule,
        Cylinder,
        Plane,
        Quad,
    }

    /// <summary>Reading and restructuring the hierarchy: get_hierarchy, find_objects, create/instantiate/destroy, parenting, components.</summary>
    internal static class HierarchyTools
    {
        const string ParentDescription = "Parent object (same addressing as target).";

        public const string PositionSchema =
            "{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"additionalProperties\":false}";

        const string SceneDescription = "Loaded scene for a root object: name as in get_hierarchy headers (\"Untitled\" for a never-saved one) or path; not with 'parent'.";

        // ------------------------------------------------------------------ get_hierarchy

        [UnityTool("get_hierarchy",
            "The scene hierarchy as compact indented text: name #instanceId [components, Transform omitted] (inactive) " +
            "(prefab: Assets/…). Without 'root': every loaded scene (header: name, path, modified) and Prefab Mode if open. " +
            "Cut-offs by depth or limit are marked '… N more'. Use the ids or paths with the other tools; a name shown " +
            "in quotes cannot be spelled in a path (use the id).",
            ReadOnly = true)]
        static string GetHierarchy(
            [Description("Show only this object's subtree (instance id, hierarchy path or prefab asset path)."), JsonTypes("string", "integer")]
            JToken root = null,
            [Description("Tree levels to show, counting the roots as level 1.")]
            int depth = 3,
            [Description("Include inactive objects (and their children).")]
            bool includeInactive = true,
            [Description("Append each object's component list [Comp1, Comp2] (no filter; to find objects with a component use find_objects).")]
            bool showComponents = true,
            [Description("Maximum number of objects listed.")]
            int limit = 300)
        {
            if (depth < 1 || depth > 100) throw new InvalidParamsException("depth must be between 1 and 100");
            if (limit < 1 || limit > 5000) throw new InvalidParamsException("limit must be between 1 and 5000");

            var writer = new TreeWriter(depth, includeInactive, showComponents, limit);
            if (root != null)
            {
                var go = Targets.ResolveGameObject(root, "root", allowAsset: true);
                writer.Line(EditorUtility.IsPersistent(go)
                    ? $"Prefab asset {AssetDatabase.GetAssetPath(go)}"
                    : $"Subtree of {Targets.DisplayPath(go)}");
                writer.Write(new[] { go.transform });
            }
            else
            {
                var stage = PrefabStageUtility.GetCurrentPrefabStage();
                if (stage != null)
                {
                    writer.Line($"Prefab Mode: {stage.assetPath}{(PrefabTools.IsDirty(stage) ? " (modified)" : "")}");
                    writer.Write(new[] { stage.prefabContentsRoot.transform });
                }
                var active = SceneManager.GetActiveScene();
                for (var i = 0; i < SceneManager.sceneCount; i++)
                {
                    var scene = SceneManager.GetSceneAt(i);
                    writer.Line(SceneHeader(scene, scene == active));
                    if (scene.isLoaded) writer.Write(scene.GetRootGameObjects().Select(g => g.transform));
                }
            }
            return writer.Finish();
        }

        internal static string SceneHeader(Scene scene, bool active)
        {
            var notes = new List<string>();
            notes.Add(string.IsNullOrEmpty(scene.path) ? "never saved" : scene.path);
            if (!scene.isLoaded) notes.Add("not loaded");
            if (scene.isDirty) notes.Add("modified");
            if (active) notes.Add("active");
            return $"Scene {Targets.SceneLabel(scene)} ({string.Join(", ", notes)})";
        }

        sealed class TreeWriter
        {
            readonly int _depth;
            readonly bool _includeInactive;
            readonly bool _components;
            readonly int _limit;
            readonly StringBuilder _sb = new StringBuilder();
            int _listed;
            int _omitted;
            int _visited;

            public TreeWriter(int depth, bool includeInactive, bool components, int limit)
            {
                _depth = depth;
                _includeInactive = includeInactive;
                _components = components;
                _limit = limit;
            }

            public void Line(string text) => _sb.AppendLine(text);

            public void Write(IEnumerable<Transform> roots)
            {
                foreach (var t in roots) Visit(t, 1);
            }

            void Visit(Transform t, int level)
            {
                if (t == null || (!_includeInactive && !t.gameObject.activeSelf)) return;
                // Past the limit only count what is left (bounded), so the marker can say how much was cut.
                if (_listed >= _limit)
                {
                    if (++_visited > Targets.MaxVisited) return;
                    _omitted++;
                    if (level < _depth) for (var i = 0; i < t.childCount; i++) Visit(t.GetChild(i), level + 1);
                    return;
                }
                _listed++;
                _sb.Append(' ', (level - 1) * 2).AppendLine(Describe(t.gameObject, _components, Targets.ShownName(t)));
                if (t.childCount == 0) return;
                if (level >= _depth)
                {
                    _sb.Append(' ', level * 2).AppendLine($"… {t.childCount} more (children; raise depth or pass root)");
                    return;
                }
                for (var i = 0; i < t.childCount; i++) Visit(t.GetChild(i), level + 1);
            }

            public string Finish()
            {
                if (_omitted > 0)
                    _sb.AppendLine(_visited > Targets.MaxVisited
                        ? $"… more than {_omitted} more (limit {_limit} reached; pass root or lower depth)"
                        : $"… {_omitted} more (limit {_limit} reached; pass root or lower depth)");
                return _sb.ToString().TrimEnd();
            }
        }

        /// <summary>"Name #id [Comp1, Comp2] (inactive) (prefab: Assets/…)".</summary>
        internal static string Describe(GameObject go, bool components, string name = null)
        {
            var sb = new StringBuilder(name ?? go.name).Append(" #").Append(go.GetInstanceID());
            if (components)
            {
                var list = ComponentNames(go);
                if (list.Length > 0) sb.Append(" [").Append(list).Append(']');
            }
            if (!go.activeSelf) sb.Append(" (inactive)");
            if (!EditorUtility.IsPersistent(go) && PrefabUtility.IsAnyPrefabInstanceRoot(go))
            {
                var path = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go);
                sb.Append(" (prefab: ").Append(string.IsNullOrEmpty(path) ? "missing" : path).Append(')');
            }
            return sb.ToString();
        }

        internal static string ComponentNames(GameObject go) => string.Join(", ", go.GetComponents<Component>()
            .Where(c => !(c is Transform) || c is RectTransform)
            .Select(c => c == null ? "MissingScript" : c.GetType().Name));

        // ------------------------------------------------------------------ find_objects

        [UnityTool("find_objects",
            "Find objects in the loaded scenes (and Prefab Mode) by name, component, tag and/or layer (all given filters " +
            "must match; at least one is required). Lists 'path #id [components]'.",
            ReadOnly = true)]
        static string FindObjects(
            [Description("Name: a case-insensitive substring, or a glob with * and ? matching the whole name.")]
            string name = null,
            [Description("Component type (short or full name; a base type such as Collider or MonoBehaviour matches subclasses).")]
            string component = null,
            [Description("Tag (must be defined).")]
            string tag = null,
            [Description("Layer name or number."), JsonTypes("string", "integer")]
            JToken layer = null,
            [Description("Include inactive objects.")]
            bool includeInactive = true,
            [Description("Maximum number of results listed.")]
            int limit = 50)
        {
            if (limit < 1 || limit > 5000) throw new InvalidParamsException("limit must be between 1 and 5000");
            if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(component) && string.IsNullOrEmpty(tag) && layer == null)
                throw new InvalidParamsException("pass at least one filter: name, component, tag or layer");

            var nameMatch = NameMatcher(name);
            var type = string.IsNullOrEmpty(component) ? null : Targets.FindComponentType(component);
            if (!string.IsNullOrEmpty(tag) && !UnityEditorInternal.InternalEditorUtility.tags.Contains(tag))
                throw new ToolException($"Tag '{tag}' is not defined; tags: {string.Join(", ", UnityEditorInternal.InternalEditorUtility.tags)}");
            var layerIndex = layer == null ? (int?)null : ParseLayer(layer);

            var lines = new List<string>();
            var found = 0;
            var visited = 0;
            var capped = false;
            foreach (var container in Targets.Containers())
            {
                foreach (var t in Targets.Traverse(container.Roots(), includeInactive))
                {
                    if (++visited > Targets.MaxVisited)
                    {
                        capped = true;
                        break;
                    }
                    var go = t.gameObject;
                    if (nameMatch != null && !nameMatch(go.name)) continue;
                    if (layerIndex != null && go.layer != layerIndex) continue;
                    if (!string.IsNullOrEmpty(tag) && !go.CompareTag(tag)) continue;
                    if (type != null && go.GetComponent(type) == null) continue;
                    if (found++ < limit) lines.Add(Describe(go, true, Targets.ShownPath(go)));
                }
                if (capped) break;
            }

            if (found == 0) return "No matching objects" + (capped ? $" among the first {Targets.MaxVisited} searched" : "");
            var sb = new StringBuilder($"{found} found{(capped ? $" (search stopped after {Targets.MaxVisited} objects)" : "")}:\n");
            sb.Append(string.Join("\n", lines));
            if (found > limit) sb.Append($"\n… {found - limit} more (raise limit or narrow the filters)");
            return sb.ToString();
        }

        internal static Func<string, bool> NameMatcher(string pattern)
        {
            if (string.IsNullOrEmpty(pattern)) return null;
            if (pattern.IndexOf('*') < 0 && pattern.IndexOf('?') < 0)
                return n => n.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0;
            var regex = new Regex("^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
            return n => regex.IsMatch(n);
        }

        static int ParseLayer(JToken layer)
        {
            if (layer.Type == JTokenType.Integer)
            {
                var n = (long)layer;
                if (n < 0 || n > 31) throw new InvalidParamsException("layer must be 0…31");
                return (int)n;
            }
            if (layer.Type == JTokenType.String)
            {
                var text = ((string)layer).Trim();
                if (int.TryParse(text, out var number) && number >= 0 && number <= 31) return number;
                var index = LayerMask.NameToLayer(text);
                if (index >= 0) return index;
                throw new ToolException($"Unknown layer '{text}'; layers: {string.Join(", ", PropertyValues.LayerNames())}");
            }
            throw new InvalidParamsException("layer must be a layer name or number");
        }

        // ------------------------------------------------------------------ create / instantiate / destroy

        [UnityTool("create_object",
            "Create a GameObject (empty or a primitive), optionally with components, under a parent or in a scene " +
            "(default: the active scene, or the prefab root in Prefab Mode). One Undo step. Returns its path and id.")]
        static ToolResult CreateObject(
            [Description("Name of the new object.")]
            string name,
            [Description(ParentDescription), JsonTypes("string", "integer")]
            JToken parent = null,
            [Description("Create a primitive with its mesh and collider.")]
            PrimitiveKind? primitive = null,
            [Description("Component types to add to the new object (short or full names).")]
            string[] components = null,
            [Description("World position {x,y,z}."), JsonSchema(PositionSchema)]
            JObject position = null,
            [Description(SceneDescription)]
            string scene = null)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new InvalidParamsException("name must not be empty");
            if (parent != null && !string.IsNullOrEmpty(scene)) throw new InvalidParamsException("pass either 'parent' or 'scene'");
            var parentGo = parent == null ? null : Targets.ResolveGameObject(parent, "parent");
            var targetScene = string.IsNullOrEmpty(scene) ? (Scene?)null : Targets.FindLoadedScene(scene);
            var types = (components ?? new string[0]).Select(ValidComponentType).ToList();
            var worldPosition = position == null ? (Vector3?)null : ToVector3(position, "position");
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (parentGo == null && targetScene == null && stage != null) parentGo = stage.prefabContentsRoot;

            using var scope = new EditScope("create_object");
            var go = primitive.HasValue ? GameObject.CreatePrimitive(ToPrimitiveType(primitive.Value)) : new GameObject();
            go.name = name;
            if (parentGo != null) go.transform.SetParent(parentGo.transform, false);
            else if (targetScene != null && targetScene.Value != go.scene) SceneManager.MoveGameObjectToScene(go, targetScene.Value);
            if (worldPosition != null) go.transform.position = worldPosition.Value;

            // Components go on before the object is registered with Undo, so a failure leaves nothing behind.
            foreach (var type in types)
            {
                if (go.AddComponent(type) != null) continue;
                var problems = scope.LoggedProblems();
                Object.DestroyImmediate(go);
                throw new ToolException($"Could not add {type.Name}; nothing was created" + (problems.Length > 0 ? $": {problems}" : ""));
            }
            Undo.RegisterCreatedObjectUndo(go, "MCP: create_object");
            EditScope.MarkDirty(go);
            return ToolResult.Text($"Created {Describe(go, true, Targets.ShownPath(go))}{Targets.StageNote(go)}{EditScope.PlayModeNote()}");
        }

        static PrimitiveType ToPrimitiveType(PrimitiveKind kind) => (PrimitiveType)Enum.Parse(typeof(PrimitiveType), kind.ToString());

        static Vector3 ToVector3(JObject value, string what)
        {
            var result = Vector3.zero;
            foreach (var member in value.Properties())
            {
                if (member.Value.Type != JTokenType.Integer && member.Value.Type != JTokenType.Float)
                    throw new InvalidParamsException($"{what}.{member.Name} must be a number");
                switch (member.Name)
                {
                    case "x": result.x = (float)member.Value; break;
                    case "y": result.y = (float)member.Value; break;
                    case "z": result.z = (float)member.Value; break;
                    default: throw new InvalidParamsException($"{what}: unknown member '{member.Name}'; expected x, y, z");
                }
            }
            return result;
        }

        [UnityTool("instantiate_prefab",
            "Instantiate a prefab asset as a linked prefab instance (PrefabUtility.InstantiatePrefab) under a parent, in " +
            "a scene, or in the active scene (in Prefab Mode: under the prefab root). One Undo step.")]
        static ToolResult InstantiatePrefab(
            [Description("Prefab asset: path (\"Assets/Prefabs/Enemy.prefab\") or instance id."), JsonTypes("string", "integer")]
            JToken asset,
            [Description(ParentDescription), JsonTypes("string", "integer")]
            JToken parent = null,
            [Description("World position {x,y,z}; default: as saved in the prefab."), JsonSchema(PositionSchema)]
            JObject position = null,
            [Description(SceneDescription)]
            string scene = null)
        {
            if (asset == null) throw new InvalidParamsException("asset must not be empty");
            if (parent != null && !string.IsNullOrEmpty(scene)) throw new InvalidParamsException("pass either 'parent' or 'scene'");
            var resolved = Targets.Resolve(asset, "asset");
            var prefab = resolved as GameObject;
            if (prefab == null || !EditorUtility.IsPersistent(prefab) || !PrefabUtility.IsPartOfPrefabAsset(prefab))
                throw new ToolException($"{Targets.Describe(resolved)} is not a prefab or model asset");
            if (prefab.transform.parent != null)
                throw new ToolException($"{Targets.Describe(prefab)} is an object inside a prefab asset; pass the prefab itself ({AssetDatabase.GetAssetPath(prefab)})");
            var assetPath = AssetDatabase.GetAssetPath(prefab);
            var parentGo = parent == null ? null : Targets.ResolveGameObject(parent, "parent");
            var targetScene = string.IsNullOrEmpty(scene) ? (Scene?)null : Targets.FindLoadedScene(scene);
            var worldPosition = position == null ? (Vector3?)null : ToVector3(position, "position");
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (parentGo == null && targetScene == null && stage != null) parentGo = stage.prefabContentsRoot;
            RefuseSelfNesting(assetPath, parentGo);

            using var scope = new EditScope("instantiate_prefab");
            var instance = (parentGo != null
                ? PrefabUtility.InstantiatePrefab(prefab, parentGo.transform)
                : PrefabUtility.InstantiatePrefab(prefab, targetScene ?? SceneManager.GetActiveScene())) as GameObject;
            if (instance == null)
            {
                var problems = scope.LoggedProblems();
                throw new ToolException($"Unity did not instantiate {assetPath}" + (problems.Length > 0 ? $": {problems}" : ""));
            }
            if (worldPosition != null) instance.transform.position = worldPosition.Value;
            Undo.RegisterCreatedObjectUndo(instance, "MCP: instantiate_prefab");
            EditScope.MarkDirty(instance);
            return ToolResult.Text($"Instantiated {Describe(instance, true, Targets.ShownPath(instance))}{Targets.StageNote(instance)}{EditScope.PlayModeNote()}");
        }

        /// <summary>
        /// A prefab cannot contain itself: refused when the parent is in Prefab Mode and the prefab being placed is the
        /// open one, or nests it or derives from it (Unity would refuse to save the result, on every auto-save).
        /// </summary>
        static void RefuseSelfNesting(string prefabPath, GameObject parentGo)
        {
            var stage = parentGo == null ? null : PrefabStageUtility.GetPrefabStage(parentGo);
            if (stage == null) return;
            if (prefabPath == stage.assetPath || AssetDatabase.GetDependencies(prefabPath, true).Contains(stage.assetPath))
                throw new ToolException($"{prefabPath} {(prefabPath == stage.assetPath ? "is" : "contains or derives from")} the prefab open in " +
                                        $"Prefab Mode ({stage.assetPath}); a prefab cannot contain itself");
        }

        [UnityTool("destroy_object",
            "Delete a GameObject (with its children) from a scene or Prefab Mode; one Undo step. Assets are not deleted " +
            "this way; components are removed with remove_component.")]
        static ToolResult DestroyObject(
            [Description(ObjectTools.TargetDescription), JsonTypes("string", "integer")]
            JToken target)
        {
            var obj = Targets.Resolve(target);
            if (EditorUtility.IsPersistent(obj))
                throw new ToolException($"{Targets.Describe(obj)} is an asset (or part of one); destroy_object only deletes scene objects. " +
                                        "Delete assets with run_csharp (AssetDatabase.DeleteAsset); edit a prefab's contents via open_prefab");
            if (obj is Component) throw new ToolException($"{Targets.Describe(obj)} is a component; use remove_component");
            var go = obj as GameObject ?? throw new ToolException($"{Targets.Describe(obj)} is not a GameObject");
            RequireRestructurable(go, "delete");
            var stage = PrefabStageUtility.GetPrefabStage(go);
            if (stage != null && go == stage.prefabContentsRoot) throw new ToolException("The prefab root cannot be deleted in Prefab Mode");

            var described = $"{Targets.ShownPath(go)} #{go.GetInstanceID()}";
            var stageNote = Targets.StageNote(go);
            var descendants = go.GetComponentsInChildren<Transform>(true).Length - 1;
            using var scope = new EditScope("destroy_object");
            Undo.DestroyObjectImmediate(go);
            if (go != null)
            {
                var problems = scope.LoggedProblems();
                throw new ToolException($"Unity did not delete {described}" + (problems.Length > 0 ? $": {problems}" : ""));
            }
            return ToolResult.Text($"Deleted {described}{(descendants > 0 ? $" and {descendants} descendant(s)" : "")}{stageNote}{EditScope.PlayModeNote()}");
        }

        /// <summary>Objects inside a prefab instance (other than its root or added objects) cannot be deleted or moved there.</summary>
        static void RequireRestructurable(GameObject go, string action)
        {
            if (PrefabUtility.IsPartOfPrefabInstance(go) && !PrefabUtility.IsOutermostPrefabInstanceRoot(go) && !PrefabUtility.IsAddedGameObjectOverride(go))
                throw new ToolException($"Cannot {action} {Targets.DisplayPath(go)}: it is part of the prefab instance " +
                                        $"{Targets.DisplayPath(PrefabUtility.GetOutermostPrefabInstanceRoot(go))}; " +
                                        $"change the prefab ({PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go)}) with open_prefab, or unpack the instance");
        }

        // ------------------------------------------------------------------ set_parent

        [UnityTool("set_parent",
            "Move an object under another parent, or to the scene root with parent=null. One Undo step.")]
        static ToolResult SetParent(
            [Description(ObjectTools.TargetDescription), JsonTypes("string", "integer")]
            JToken target,
            [Description("New parent (same addressing), or null for the scene root."), JsonTypes("string", "integer", "null")]
            JToken parent,
            [Description("Keep the world position/rotation/scale (true) or the local ones (false).")]
            bool worldPositionStays = true)
        {
            var go = Targets.ResolveGameObject(target);
            var newParent = parent == null ? null : Targets.ResolveGameObject(parent, "parent");
            var stage = PrefabStageUtility.GetPrefabStage(go);
            if (stage != null && go == stage.prefabContentsRoot) throw new ToolException("The prefab root cannot be re-parented in Prefab Mode");
            if (newParent == null && stage != null) throw new ToolException("In Prefab Mode every object stays under the prefab root; pass a parent");
            if (newParent != null)
            {
                if (newParent == go || newParent.transform.IsChildOf(go.transform))
                    throw new ToolException($"{Targets.DisplayPath(newParent)} is {(newParent == go ? "the object itself" : "inside the object")}; that would make a cycle");
                if ((PrefabStageUtility.GetPrefabStage(newParent) != null) != (stage != null))
                    throw new ToolException("Objects cannot be moved between Prefab Mode and a scene");
            }
            if (go.transform.parent == newParent?.transform) return ToolResult.Text($"{Targets.DisplayPath(go)} #{go.GetInstanceID()} already has that parent");
            RequireRestructurable(go, "move");

            using var scope = new EditScope("set_parent");
            Undo.SetTransformParent(go.transform, newParent?.transform, worldPositionStays, "MCP: set_parent");
            if (go.transform.parent != newParent?.transform)
            {
                var problems = scope.LoggedProblems();
                throw new ToolException("Unity did not change the parent" + (problems.Length > 0 ? $": {problems}" : ""));
            }
            EditScope.MarkDirty(go);
            return ToolResult.Text($"Moved to {Targets.ShownPath(go)} #{go.GetInstanceID()}{Targets.StageNote(go)}{EditScope.PlayModeNote()}");
        }

        // ------------------------------------------------------------------ components

        [UnityTool("add_component",
            "Add a component to a GameObject (Undo.AddComponent; components it requires are added too). Fails with " +
            "Unity's reason when the type cannot be added (abstract, [DisallowMultipleComponent], conflicts).")]
        static ToolResult AddComponent(
            [Description(ObjectTools.TargetDescription), JsonTypes("string", "integer")]
            JToken target,
            [Description("Component type, short or full name, e.g. \"Rigidbody\" or \"MyGame.Health\".")]
            string component)
        {
            var go = Targets.ResolveGameObject(target);
            var type = ValidComponentType(component);
            if (Attribute.IsDefined(type, typeof(DisallowMultipleComponent), true) && go.GetComponent(type) != null)
                throw new ToolException($"{Targets.DisplayPath(go)} already has a {type.Name} ([DisallowMultipleComponent])");

            using var scope = new EditScope("add_component");
            var added = Undo.AddComponent(go, type);
            if (added == null)
            {
                var problems = scope.LoggedProblems();
                throw new ToolException($"Unity did not add {type.Name} to {Targets.DisplayPath(go)}" + (problems.Length > 0 ? $": {problems}" : ""));
            }
            EditScope.MarkDirty(go);
            var label = Targets.ComponentLabels(go).FirstOrDefault(l => l.component == added).label;
            return ToolResult.Text($"Added {label} #{added.GetInstanceID()} to {Targets.DisplayPath(go)} #{go.GetInstanceID()}; components now: " +
                                   $"{string.Join(", ", Targets.ComponentLabels(go).Select(l => l.label))}{Targets.StageNote(go)}{EditScope.PlayModeNote()}");
        }

        static Type ValidComponentType(string name)
        {
            var type = Targets.FindComponentType(name);
            if (type.IsAbstract || type.IsInterface || type.ContainsGenericParameters) throw new ToolException($"{type.FullName} is abstract and cannot be added");
            if (type == typeof(Transform)) throw new ToolException("Every GameObject already has a Transform");
            return type;
        }

        [UnityTool("remove_component",
            "Remove a component from a GameObject (Undo.DestroyObjectImmediate). Refused, with the reason, when other " +
            "components require it ([RequireComponent]) or it is the Transform.")]
        static ToolResult RemoveComponent(
            [Description(ObjectTools.TargetDescription), JsonTypes("string", "integer")]
            JToken target,
            [Description("Component: \"Type\", \"Namespace.Type\" or \"Type#1\" (second of that type); a base type such as \"Collider\" only when one component matches it (or with '#n').")]
            string component)
        {
            var go = Targets.ResolveGameObject(target);
            var found = Targets.FindComponent(go, component);
            if (!(found is Component c) || c is Transform)
                throw new ToolException($"{(found is GameObject ? "GameObject" : found.GetType().Name)} cannot be removed (every GameObject keeps its Transform); use destroy_object for the object");
            var dependents = Dependents(go, c);
            if (dependents.Count > 0)
                throw new ToolException($"Cannot remove {c.GetType().Name}: {string.Join(", ", dependents)} require(s) it ([RequireComponent]); remove those first");

            var label = Targets.ComponentLabels(go).FirstOrDefault(l => l.component == c).label;
            using var scope = new EditScope("remove_component");
            Undo.DestroyObjectImmediate(c);
            if (c != null)
            {
                var problems = scope.LoggedProblems();
                throw new ToolException($"Unity did not remove {label}" + (problems.Length > 0 ? $": {problems}" : ""));
            }
            EditScope.MarkDirty(go);
            return ToolResult.Text($"Removed {label} from {Targets.DisplayPath(go)} #{go.GetInstanceID()}; components now: " +
                                   $"{string.Join(", ", Targets.ComponentLabels(go).Select(l => l.label))}{Targets.StageNote(go)}{EditScope.PlayModeNote()}");
        }

        /// <summary>Components of <paramref name="go"/> with a [RequireComponent] that only <paramref name="removed"/> satisfies.</summary>
        internal static List<string> Dependents(GameObject go, Component removed)
        {
            var others = go.GetComponents<Component>().Where(o => o != null && o != removed).ToList();
            var result = new List<string>();
            foreach (var other in others)
            {
                foreach (RequireComponent requirement in other.GetType().GetCustomAttributes(typeof(RequireComponent), true))
                {
                    foreach (var required in new[] { requirement.m_Type0, requirement.m_Type1, requirement.m_Type2 })
                    {
                        if (required == null || !required.IsInstanceOfType(removed)) continue;
                        if (others.Any(o => o != other && required.IsInstanceOfType(o))) continue;
                        result.Add(other.GetType().Name);
                    }
                }
            }
            return result.Distinct().ToList();
        }
    }
}
