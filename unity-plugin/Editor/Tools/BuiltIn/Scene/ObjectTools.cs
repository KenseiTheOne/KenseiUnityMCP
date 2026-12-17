using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Component = UnityEngine.Component;
using Object = UnityEngine.Object;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>get_object / modify_object: serialized properties of scene objects, components and assets.</summary>
    internal static class ObjectTools
    {
        public const string TargetDescription =
            "Instance id as printed after '#' (may be negative; number or digit string), asset path (\"Assets/…\" or " +
            "\"Packages/…\"; a prefab path means its root), or hierarchy path from a root, \"Root/Child\" (a bare name matches " +
            "root objects only; Prefab Mode is searched first, then the loaded scenes; \"SceneName:Root/Child\" narrows to a " +
            "scene). Objects whose names a path cannot spell (with '/', edge spaces; shown quoted in listings) need the id.";

        /// <summary>At most this many entries in one modify_object call.</summary>
        const int MaxChanges = 1000;

        const int MaxOutputChars = 60_000;
        const int MaxValues = 5000;
        const int MaxChildrenListed = 20;

        static readonly string[] GameObjectFields = { "m_Name", "m_IsActive", "m_TagString", "m_Layer", "m_StaticEditorFlags" };

        static readonly HashSet<string> Hidden = new HashSet<string>(StringComparer.Ordinal)
        {
            "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset", "m_GameObject",
            "m_EditorHideFlags", "m_EditorClassIdentifier", "m_Children", "m_Father",
        };

        // ------------------------------------------------------------------ get_object

        [UnityTool("get_object",
            "Read a scene object, component or asset: a header (path, id, active, tag, layer, prefab link, children) and, " +
            "per component, its visible serialized properties as 'propertyPath: value' (compact JSON; object references " +
            "as {\"ref\": path or id, \"type\"}). Works for ScriptableObjects, materials and prefab assets too. Property " +
            "paths are what modify_object takes; arrays print as name[i].",
            ReadOnly = true)]
        static string GetObject(
            [Description(TargetDescription), JsonTypes("string", "integer")]
            JToken target,
            [Description("GameObjects only: just these components, \"Transform\", \"Namespace.Type\", \"Collider\" (every one of that type " +
                         "or base type), \"BoxCollider#1\" (second of that type), \"GameObject\" (name/active/tag/layer/static fields). Default: all.")]
            string[] components = null,
            [Description("How deep nested serialized structs/arrays inside a property are expanded (not the hierarchy).")]
            int depth = 2,
            [Description("Array elements shown per array; longer arrays are cut with a marker.")]
            int maxArray = 20)
        {
            if (depth < 0 || depth > 10) throw new InvalidParamsException("depth must be between 0 and 10");
            if (maxArray < 1 || maxArray > 1000) throw new InvalidParamsException("maxArray must be between 1 and 1000");

            var obj = Targets.Resolve(target);
            var budget = new PropertyValues.ReadBudget(depth, maxArray, MaxValues);
            var sb = new StringBuilder();
            var go = obj as GameObject ?? (obj as Component)?.gameObject;
            if (go == null)
            {
                sb.AppendLine(AssetHeader(obj));
                if (components != null && components.Length > 0) sb.AppendLine($"(components ignored: {obj.GetType().Name} is not a GameObject)");
                AppendProperties(sb, obj, budget);
                return Finish(sb);
            }

            AppendGameObjectHeader(sb, go);
            List<(string label, Object target)> sections;
            if (components != null && components.Length > 0)
                sections = components.SelectMany(spec => Targets.FindComponents(go, spec)).Distinct().Select(c => Section(go, c)).ToList();
            else if (obj is Component only)
                sections = new List<(string, Object)> { Section(go, only) };
            else
                sections = Targets.ComponentLabels(go).Select(l => (l.label, (Object)l.component)).ToList();

            foreach (var (label, section) in sections)
            {
                if (sb.Length > MaxOutputChars)
                {
                    sb.AppendLine($"… output limit reached; ask for fewer components");
                    break;
                }
                if (section == null)
                {
                    sb.AppendLine($"[{label}] (missing script)");
                    continue;
                }
                if (section is GameObject gameObject)
                {
                    sb.AppendLine("[GameObject]");
                    using var so = new SerializedObject(gameObject);
                    foreach (var name in GameObjectFields)
                    {
                        var p = so.FindProperty(name);
                        if (p != null) sb.Append(name).Append(": ").AppendLine(Json.Serialize(PropertyValues.Read(p, budget)));
                    }
                    continue;
                }
                var enabled = section is Behaviour b && !b.enabled ? " (disabled)" : "";
                sb.AppendLine($"[{label}] #{section.GetInstanceID()}{enabled}");
                AppendProperties(sb, section, budget);
            }
            return Finish(sb);
        }

        static (string, Object) Section(GameObject go, Object component)
        {
            if (component is GameObject) return ("GameObject", component);
            var label = Targets.ComponentLabels(go).FirstOrDefault(l => l.component == component).label ?? component.GetType().Name;
            return (label, component);
        }

        static string Finish(StringBuilder sb)
        {
            var text = sb.ToString().TrimEnd();
            return text.Length > MaxOutputChars + 2000 ? text.Substring(0, MaxOutputChars) + "\n… output cut" : text;
        }

        static string AssetHeader(Object obj)
        {
            var path = AssetDatabase.GetAssetPath(obj);
            var where = string.IsNullOrEmpty(path) ? "(not an asset)" : path;
            return $"{obj.GetType().Name} \"{obj.name}\" #{obj.GetInstanceID()} — {where}";
        }

        static void AppendGameObjectHeader(StringBuilder sb, GameObject go)
        {
            sb.AppendLine($"GameObject \"{go.name}\" #{go.GetInstanceID()}");
            if (EditorUtility.IsPersistent(go)) sb.AppendLine($"asset: {AssetDatabase.GetAssetPath(go)} → {Targets.PathOf(go.transform)}");
            else
            {
                var stage = PrefabStageUtility.GetPrefabStage(go);
                sb.AppendLine(stage != null
                    ? $"path: {Targets.DisplayPath(go)} (in Prefab Mode of {stage.assetPath})"
                    : $"path: {Targets.DisplayPath(go)}" + (go.scene.IsValid() ? $" (scene {Targets.SceneLabel(go.scene)}{(string.IsNullOrEmpty(go.scene.path) ? "" : ", " + go.scene.path)})" : ""));
            }
            // Objects of an asset are never active in a hierarchy; the note only means something in a scene.
            var activeNote = go.activeSelf && !go.activeInHierarchy && !EditorUtility.IsPersistent(go) ? " (inactive in hierarchy: a parent is inactive)" : "";
            var layerName = LayerMask.LayerToName(go.layer);
            sb.AppendLine($"active: {Lower(go.activeSelf)}{activeNote}, tag: {go.tag}, layer: {go.layer}{(string.IsNullOrEmpty(layerName) ? "" : $" ({layerName})")}, " +
                          $"static: {(GameObjectUtility.GetStaticEditorFlags(go) == 0 ? "none" : GameObjectUtility.GetStaticEditorFlags(go).ToString().Replace(", ", "|"))}");
            var prefab = PrefabLink(go);
            if (prefab != null) sb.AppendLine($"prefab: {prefab}");
            var t = go.transform;
            if (t.childCount > 0)
            {
                var names = Enumerable.Range(0, Math.Min(t.childCount, MaxChildrenListed))
                    .Select(i => $"{t.GetChild(i).name} #{t.GetChild(i).gameObject.GetInstanceID()}").ToList();
                if (t.childCount > MaxChildrenListed) names.Add($"… {t.childCount - MaxChildrenListed} more");
                sb.AppendLine($"children ({t.childCount}): {string.Join(", ", names)}");
            }
        }

        static string Lower(bool value) => value ? "true" : "false";

        /// <summary>How <paramref name="go"/> relates to a prefab, or null for a plain object.</summary>
        internal static string PrefabLink(GameObject go)
        {
            if (EditorUtility.IsPersistent(go))
            {
                var type = PrefabUtility.GetPrefabAssetType(go);
                return go.transform.parent == null ? $"asset root ({type})" : $"inside a prefab asset ({type})";
            }
            if (!PrefabUtility.IsPartOfPrefabInstance(go)) return null;
            var path = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go);
            if (PrefabUtility.IsPrefabAssetMissing(go)) return "instance of a missing prefab asset";
            if (PrefabUtility.IsAnyPrefabInstanceRoot(go))
            {
                var overrides = PrefabUtility.HasPrefabInstanceAnyOverrides(go, false) ? ", has overrides" : "";
                return $"instance of {path}{overrides}";
            }
            return PrefabUtility.IsAddedGameObjectOverride(go) ? $"added to an instance of {path}" : $"part of an instance of {path}";
        }

        static void AppendProperties(StringBuilder sb, Object target, PropertyValues.ReadBudget budget)
        {
            using var so = new SerializedObject(target);
            var it = so.GetIterator();
            var enter = true;
            while (it.NextVisible(enter))
            {
                enter = false;
                if (Hidden.Contains(it.name)) continue;
                if (budget.ValuesLeft <= 0 || sb.Length > MaxOutputChars)
                {
                    sb.AppendLine("… more properties not shown (output limit); use 'components' or a smaller depth/maxArray");
                    return;
                }
                sb.Append(PropertyValues.ToFriendlyPath(it.propertyPath)).Append(": ").AppendLine(Json.Serialize(PropertyValues.Read(it, budget)));
            }
        }

        // ------------------------------------------------------------------ modify_object

        [UnityTool("modify_object",
            "Change serialized properties (private [SerializeField] ones too) through SerializedObject, as the Inspector " +
            "does: one Undo step for the whole call, the scene/asset is marked modified (not saved: use save_scene, " +
            "save_prefab or save_assets). Every change is validated before anything is written; one bad change → error, " +
            "nothing changed. Values: numbers, strings, booleans; enums by name or number, [Flags] as \"A|B\"; " +
            "vectors/rects as {x,y,z}/{x,y,width,height} (missing members keep their value); colors as {r,g,b,a} in 0…1 " +
            "(above 1 only for HDR), \"#RRGGBB[AA]\" or a name; rotations as {euler:{x,y,z}} in degrees, or a quaternion " +
            "with all of x,y,z,w; object references as a target (path or id), {\"ref\": target} or null (same scene or " +
            "assets only); arrays as a JSON array (sets the size) or {\"size\": n}, single elements by path \"items[2]\"; " +
            "structs as an object of fields. Values get_object did not show ('… N more', '{…}', '… (N chars)') are " +
            "refused. Replies with the new values.")]
        static ToolResult ModifyObject(
            [Description(TargetDescription), JsonTypes("string", "integer")]
            JToken target,
            [Description("Changes: [{\"component\"?: \"Transform\" (or \"Type#1\", \"GameObject\"; omit for an asset or when only one component has the property), \"property\": \"m_LocalPosition\" (or \"items[2].x\"; \"localPosition\" finds m_LocalPosition), \"value\": …}]."),
             JsonSchema("{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"component\":{\"type\":\"string\"}," +
                        "\"property\":{\"type\":\"string\"},\"value\":{}},\"required\":[\"property\",\"value\"],\"additionalProperties\":false}}")]
            JObject[] changes)
        {
            if (changes == null || changes.Length == 0) throw new InvalidParamsException("changes must contain at least one change");
            if (changes.Length > MaxChanges) throw new InvalidParamsException($"at most {MaxChanges} changes per call");
            using var suggestions = Targets.LimitSuggestions(3);
            var obj = Targets.Resolve(target);
            var go = obj as GameObject;

            var objects = new Dictionary<Object, SerializedObject>();
            var touched = new List<(Object owner, string label, string path)>();
            var errors = new List<string>();
            try
            {
                for (var i = 0; i < changes.Length; i++)
                {
                    var change = changes[i];
                    try
                    {
                        var unknown = change.Properties().Select(p => p.Name).Where(n => n != "component" && n != "property" && n != "value").ToList();
                        if (unknown.Count > 0) throw new ToolException($"unknown key(s) {string.Join(", ", unknown)}; expected component, property, value");
                        var property = change["property"]?.Type == JTokenType.String ? (string)change["property"] : null;
                        if (string.IsNullOrWhiteSpace(property)) throw new ToolException("'property' (a string) is required");
                        if (!change.TryGetValue("value", out var value)) throw new ToolException("'value' is required (null clears a reference)");
                        var componentSpec = change["component"];
                        if (componentSpec != null && componentSpec.Type != JTokenType.String && componentSpec.Type != JTokenType.Null)
                            throw new ToolException("'component' must be a string");

                        var (owner, so, prop) = Locate(obj, go, (string)componentSpec, property, objects);
                        value = Prepare(owner, prop, value);
                        PropertyValues.Write(prop, value);
                        touched.Add((owner, LabelOf(owner), prop.propertyPath));
                    }
                    catch (Exception e) when (e is ToolException || e is InvalidParamsException)
                    {
                        errors.Add($"changes[{i}]: {e.Message}");
                    }
                }

                if (errors.Count > 0)
                    return ToolResult.Error($"Nothing was changed ({errors.Count} of {changes.Length} change(s) invalid):\n" + string.Join("\n", errors));

                using (new EditScope("modify_object"))
                {
                    foreach (var so in objects.Values)
                    {
                        so.ApplyModifiedProperties();
                        EditScope.MarkDirty(so.targetObject);
                    }
                }
            }
            finally
            {
                foreach (var so in objects.Values) so.Dispose();
            }

            var sb = new StringBuilder($"Modified {Targets.Describe(obj)}:");
            var budget = new PropertyValues.ReadBudget(2, 20, MaxValues);
            foreach (var group in touched.GroupBy(t => t.owner))
            {
                using var fresh = new SerializedObject(group.Key);
                foreach (var (_, label, path) in group.Distinct())
                {
                    var p = fresh.FindProperty(path);
                    sb.Append('\n').Append(label).Append('.').Append(PropertyValues.ToFriendlyPath(path)).Append(": ")
                        .Append(p == null ? "?" : Json.Serialize(PropertyValues.Read(p, budget)));
                }
            }
            if (EditorUtility.IsPersistent(obj))
            {
                var path = AssetDatabase.GetAssetPath(obj);
                sb.Append(PrefabUtility.IsPartOfPrefabAsset(obj)
                    ? $"\nThe prefab asset is modified but not saved: save_assets target=\"{path}\" (or edit it with open_prefab … save_prefab)."
                    : $"\nThe asset is modified but not saved: save_assets target=\"{path}\".");
            }
            sb.Append(Targets.StageNote(obj)).Append(EditScope.PlayModeNote(obj));
            return ToolResult.Text(sb.ToString());
        }

        static string LabelOf(Object owner)
        {
            switch (owner)
            {
                case GameObject _: return "GameObject";
                case Component c: return Targets.ComponentLabels(c.gameObject).FirstOrDefault(l => l.component == c).label ?? c.GetType().Name;
                default: return owner.GetType().Name;
            }
        }

        /// <summary>Which object holds <paramref name="property"/>: the named component, the target itself, or the one component that has it.</summary>
        static (Object owner, SerializedObject so, SerializedProperty prop) Locate(
            Object obj, GameObject go, string componentSpec, string property, Dictionary<Object, SerializedObject> objects)
        {
            SerializedObject For(Object o)
            {
                if (!objects.TryGetValue(o, out var so)) objects[o] = so = new SerializedObject(o);
                return so;
            }

            if (componentSpec != null)
            {
                var host = go ?? (obj as Component)?.gameObject;
                if (host == null) throw new ToolException($"{Targets.Describe(obj)} is not a GameObject; omit 'component'");
                var owner = Targets.FindComponent(host, componentSpec);
                return (owner, For(owner), FindOrFail(For(owner), owner, property));
            }
            if (go == null) return (obj, For(obj), FindOrFail(For(obj), obj, property));

            var own = PropertyValues.Find(For(go), property);
            if (own != null && GameObjectFields.Contains(own.propertyPath.Split('.')[0])) return (go, For(go), own);
            var holders = go.GetComponents<Component>().Where(c => c != null)
                .Select(c => (c, prop: PropertyValues.Find(For(c), property)))
                .Where(h => h.prop != null && !Hidden.Contains(h.prop.propertyPath.Split('.')[0]))
                .ToList();
            if (holders.Count == 1) return (holders[0].c, For(holders[0].c), holders[0].prop);
            if (holders.Count > 1)
                throw new ToolException($"'{property}' exists on several components ({string.Join(", ", holders.Select(h => LabelOf(h.c)))}); pass 'component'");
            // The first segment exists on exactly one component but the rest does not (an index past the end, a missing field).
            var partial = go.GetComponents<Component>().Where(c => c != null)
                .Select(c => (c, why: PropertyValues.ExplainMissing(For(c), property))).Where(h => h.why != null).ToList();
            if (partial.Count == 1) throw new ToolException($"{LabelOf(partial[0].c)}: {partial[0].why}");
            throw new ToolException($"no component of {Targets.Describe(go)} has '{property}' (GameObject fields: {string.Join(", ", GameObjectFields)}; " +
                                    $"components: {string.Join(", ", Targets.ComponentLabels(go).Select(l => l.label))}); pass 'component' and see get_object");
        }

        static SerializedProperty FindOrFail(SerializedObject so, Object owner, string property)
        {
            var prop = PropertyValues.Find(so, property);
            var top = prop?.propertyPath.Split('.')[0];
            if (owner is GameObject)
            {
                if (prop != null && GameObjectFields.Contains(top)) return prop;
                throw new ToolException($"GameObject has no '{property}' that modify_object changes; its fields: {string.Join(", ", GameObjectFields)}");
            }
            if (prop != null && Hidden.Contains(top))
                throw new ToolException($"{LabelOf(owner)}.{top} is Unity's own bookkeeping and is not changed by modify_object");
            if (prop != null) return prop;
            var why = PropertyValues.ExplainMissing(so, property);
            if (why != null) throw new ToolException($"{LabelOf(owner)}: {why}");
            throw new ToolException($"{LabelOf(owner)} has no property '{property}'. Properties: {string.Join(", ", PropertyValues.ChildNames(so, null).Where(n => !Hidden.Contains(n)))}");
        }

        /// <summary>GameObject fields that take friendlier input than their raw serialized form, validated up front.</summary>
        static JToken Prepare(Object owner, SerializedProperty prop, JToken value)
        {
            if (!(owner is GameObject)) return value;
            switch (prop.propertyPath)
            {
                case "m_TagString":
                    if (value?.Type == JTokenType.String && !UnityEditorInternal.InternalEditorUtility.tags.Contains((string)value))
                        throw new ToolException($"m_TagString: tag '{value}' is not defined; tags: {string.Join(", ", UnityEditorInternal.InternalEditorUtility.tags)}");
                    return value;
                case "m_Layer":
                    if (value?.Type == JTokenType.String && !int.TryParse((string)value, out _))
                    {
                        var layer = LayerMask.NameToLayer((string)value);
                        if (layer < 0) throw new ToolException($"m_Layer: unknown layer '{value}'; layers: {string.Join(", ", PropertyValues.LayerNames())}");
                        return layer;
                    }
                    if (value?.Type == JTokenType.Integer && ((long)value < 0 || (long)value > 31)) throw new ToolException("m_Layer: a layer is 0…31");
                    return value;
                default:
                    return value;
            }
        }
    }
}
