using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>find_assets, save_assets and the Editor selection.</summary>
    internal static class AssetTools
    {
        const int MaxSelectionTargets = 1000;

        [UnityTool("find_assets",
            "Search the AssetDatabase (AssetDatabase.FindAssets syntax: \"t:Material\", \"t:Prefab enemy\", \"l:Label\", " +
            "\"name\") and list 'path (Type)'.",
            ReadOnly = true)]
        static string FindAssets(
            [Description("Search filter, e.g. \"t:ScriptableObject\", \"t:Scene\", \"player t:Prefab\".")]
            string filter,
            [Description("Only in these folders (and below), e.g. [\"Assets/Prefabs\"].")]
            string[] folders = null,
            [Description("Maximum number of results listed.")]
            int limit = 100)
        {
            if (string.IsNullOrWhiteSpace(filter)) throw new InvalidParamsException("filter must not be empty");
            if (limit < 1 || limit > 5000) throw new InvalidParamsException("limit must be between 1 and 5000");
            if (folders != null)
            {
                var missing = folders.Where(f => !AssetDatabase.IsValidFolder(f?.TrimEnd('/'))).ToList();
                if (missing.Count > 0) throw new ToolException($"Not a folder: {string.Join(", ", missing)}");
            }

            var guids = folders != null && folders.Length > 0
                ? AssetDatabase.FindAssets(filter, folders.Select(f => f.TrimEnd('/')).ToArray())
                : AssetDatabase.FindAssets(filter);
            var unique = guids.Distinct().ToList();
            if (unique.Count == 0) return $"No assets match '{filter}'";
            var sb = new StringBuilder($"{unique.Count} found:");
            foreach (var guid in unique.Take(limit))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                var type = AssetDatabase.GetMainAssetTypeAtPath(path);
                sb.Append('\n').Append(path).Append(" (").Append(type == null ? "?" : type.Name).Append(')');
            }
            if (unique.Count > limit) sb.Append($"\n… {unique.Count - limit} more (raise limit or narrow the filter)");
            return sb.ToString();
        }

        [UnityTool("save_assets",
            "Save modified assets (ScriptableObjects, materials, prefab assets changed with modify_object…) to disk, no " +
            "dialogs: one asset with 'target', otherwise every modified asset (AssetDatabase.SaveAssets). Scenes are " +
            "saved with save_scene, Prefab Mode with save_prefab.")]
        static string SaveAssets(
            [Description("One asset (path or instance id); default: all modified assets."), JsonTypes("string", "integer")]
            JToken target = null)
        {
            if (target == null)
            {
                AssetDatabase.SaveAssets();
                return "Saved all modified assets";
            }
            var obj = Targets.Resolve(target);
            if (!EditorUtility.IsPersistent(obj)) throw new ToolException($"{Targets.Describe(obj)} is not an asset; scenes are saved with save_scene");
            var path = AssetDatabase.GetAssetPath(obj);
            var dirty = AssetDatabase.LoadAllAssetsAtPath(path).Where(a => a != null && EditorUtility.IsDirty(a)).ToList();
            if (dirty.Count == 0) return $"{path} has no unsaved changes";
            foreach (var asset in dirty) AssetDatabase.SaveAssetIfDirty(asset);
            return $"Saved {path}";
        }

        [UnityTool("get_selection", "What is selected in the Editor (scene objects and assets), active object first.", ReadOnly = true)]
        static string GetSelection()
        {
            var selected = Selection.objects.Where(o => o != null).ToList();
            if (selected.Count == 0) return "Nothing is selected";
            var active = Selection.activeObject;
            if (active != null && selected.Remove(active)) selected.Insert(0, active);
            var sb = new StringBuilder($"{selected.Count} selected:");
            foreach (var obj in selected.Take(200))
                sb.Append('\n').Append(Targets.Describe(obj)).Append(obj == active ? " (active)" : "");
            if (selected.Count > 200) sb.Append($"\n… {selected.Count - 200} more");
            return sb.ToString();
        }

        [UnityTool("set_selection", "Select scene objects and/or assets in the Editor (an empty list clears the selection).")]
        static string SetSelection(
            [Description("Targets: instance ids, asset paths or hierarchy paths. The first one becomes the active object."), JsonTypes("string", "integer")]
            JToken[] targets)
        {
            if (targets == null) throw new InvalidParamsException("targets must be an array");
            if (targets.Length > MaxSelectionTargets) throw new InvalidParamsException($"at most {MaxSelectionTargets} targets");
            using var suggestions = Targets.LimitSuggestions(3);
            var objects = new List<Object>();
            var errors = new List<string>();
            for (var i = 0; i < targets.Length; i++)
            {
                try { objects.Add(Targets.Resolve(targets[i] ?? JValue.CreateNull(), $"targets[{i}]")); }
                catch (ToolException e) { errors.Add($"targets[{i}]: {e.Message}"); }
                catch (InvalidParamsException e) { errors.Add(e.Message); }
            }
            if (errors.Count > 0) throw new ToolException("Selection not changed:\n" + string.Join("\n", errors));
            var distinct = objects.Distinct().ToArray();
            Selection.objects = distinct;
            if (distinct.Length > 0) Selection.activeObject = distinct[0];
            return distinct.Length == 0
                ? "Selection cleared"
                : $"Selected {distinct.Length}: {string.Join(", ", distinct.Take(20).Select(Targets.Describe))}{(distinct.Length > 20 ? ", …" : "")}";
        }
    }
}
