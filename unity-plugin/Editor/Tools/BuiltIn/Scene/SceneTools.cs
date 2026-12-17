using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal enum OpenSceneMode
    {
        Single,
        Additive,
    }

    /// <summary>
    /// open_scene / save_scene. Never shows a dialog: whatever the Editor would ask the user about (unsaved changes,
    /// a path for an untitled scene) is refused with an explanation instead.
    /// </summary>
    internal static class SceneTools
    {
        [UnityTool("open_scene",
            "Open a scene asset. mode=single replaces the open scenes: refused (no dialog) while any open scene or " +
            "Prefab Mode has unsaved changes, unless saveDirty=true saves them first or discard=true drops them. " +
            "mode=additive adds it next to the open ones (not next to a never-saved scene). Not available in Play Mode " +
            "or while a run_tests job is going.")]
        static string OpenScene(
            [Description("Scene asset path, e.g. \"Assets/Scenes/Main.unity\".")]
            string path,
            [Description("\"single\" (default) or \"additive\".")]
            OpenSceneMode mode = OpenSceneMode.Single,
            [Description("Save modified scenes (and Prefab Mode) before replacing them. Not with discard.")]
            bool saveDirty = false,
            [Description("Drop unsaved changes of the open scenes (and Prefab Mode) instead of refusing. Not with saveDirty.")]
            bool discard = false)
        {
            path = path?.Trim() ?? "";
            if (path.Length == 0) throw new InvalidParamsException("path must not be empty");
            if (saveDirty && discard) throw new InvalidParamsException("saveDirty and discard are mutually exclusive");
            // A PlayMode run sits in its bootstrap scene before entering Play Mode; replacing it hangs the run.
            TestJobs.ThrowIfBusy();
            if (!path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)) path += ".unity";
            if (EditorApplication.isPlayingOrWillChangePlaymode) throw new ToolException("Scenes cannot be opened in Play Mode; set_play_mode stop first");
            if (AssetDatabase.LoadAssetAtPath<SceneAsset>(path) == null)
            {
                var similar = AssetDatabase.FindAssets($"t:Scene {System.IO.Path.GetFileNameWithoutExtension(path)}")
                    .Take(5).Select(AssetDatabase.GUIDToAssetPath).ToList();
                throw new ToolException($"No scene asset at '{path}'" + (similar.Count > 0 ? $". Similar: {string.Join(", ", similar)}" : ""));
            }

            var existing = SceneManager.GetSceneByPath(path);
            if (mode == OpenSceneMode.Additive)
            {
                if (existing.IsValid() && existing.isLoaded) return $"{path} is already open";
                var untitled = Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).Where(s => string.IsNullOrEmpty(s.path)).ToList();
                if (untitled.Count > 0)
                    throw new ToolException("Unity cannot add a scene next to a never-saved scene (Untitled); save it first " +
                                            "(save_scene saveAs=\"Assets/….unity\"), or open with mode=single" +
                                            (untitled.Any(s => s.isDirty) ? " (its changes: saved by neither saveDirty nor kept; discard=true drops them)" : ""));
                var added = EditorSceneManager.OpenScene(path, UnityEditor.SceneManagement.OpenSceneMode.Additive);
                return $"Opened {path} additively ({added.rootCount} root objects)";
            }

            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            var dirty = DirtyScenes();
            var stageDirty = stage != null && PrefabTools.IsDirty(stage);
            var changed = dirty.Count + (stageDirty ? 1 : 0);
            if (changed > 0)
            {
                var names = dirty.Select(s => string.IsNullOrEmpty(s.path) ? $"{Targets.SceneLabel(s)} (never saved)" : s.path).ToList();
                if (stageDirty) names.Add($"Prefab Mode {stage.assetPath}");
                var untitled = dirty.Where(s => string.IsNullOrEmpty(s.path)).ToList();
                var untitledNames = string.Join(", ", untitled.Select(Targets.SceneLabel));
                if (!saveDirty && !discard)
                {
                    var anyUntitled = Enumerable.Range(0, SceneManager.sceneCount).Any(i => string.IsNullOrEmpty(SceneManager.GetSceneAt(i).path));
                    throw new ToolException($"Unsaved changes in: {string.Join(", ", names)}. " + (untitled.Count > 0
                        ? $"{untitledNames} was never saved: save it with save_scene saveAs=\"Assets/….unity\" (then saveDirty=true saves the rest), " +
                          "or pass discard=true to drop the changes"
                        : "Pass saveDirty=true to save them first or discard=true to drop them" + (anyUntitled ? "" : ", or open the scene with mode=additive")));
                }
                if (saveDirty)
                {
                    if (untitled.Count > 0)
                        throw new ToolException($"{untitledNames} was never saved and has changes; saveDirty cannot pick a path for it: " +
                                                "save it with save_scene saveAs=\"Assets/….unity\" first, or pass discard=true instead (nothing was opened)");
                    if (stageDirty) PrefabTools.Save(stage);
                    foreach (var scene in dirty)
                        if (!EditorSceneManager.SaveScene(scene)) throw new ToolException($"Could not save {scene.path}; nothing was opened");
                }
                // discard: OpenScene(Single) replaces dirty scenes without asking; a dirty stage is marked clean first.
                else if (stageDirty)
                {
                    stage.ClearDirtiness();
                }
            }
            // Leaving a clean Prefab Mode never asks anything; with unsaved changes it would (handled above).
            if (stage != null) StageUtility.GoToMainStage();
            var opened = EditorSceneManager.OpenScene(path, UnityEditor.SceneManagement.OpenSceneMode.Single);
            var before = changed == 0 ? "" : saveDirty ? $" (saved first: {changed})" : $" (unsaved changes dropped: {changed})";
            return $"Opened {path}{before}: {opened.rootCount} root objects";
        }

        static List<Scene> DirtyScenes()
        {
            var result = new List<Scene>();
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded && scene.isDirty) result.Add(scene);
            }
            return result;
        }

        [UnityTool("save_scene",
            "Save scenes without any dialog: by default every modified loaded scene; or one scene by name/path; saveAs " +
            "writes a scene (e.g. a never-saved one) to a new path under Assets/ (an existing file only with overwrite=true). " +
            "Not available in Play Mode (saveAs: nor while a run_tests job is going). Prefab Mode is saved with save_prefab, " +
            "assets with save_assets.")]
        static string SaveScene(
            [Description("Loaded scene: name as in get_hierarchy headers (\"Untitled\" for a never-saved one) or path. Default: all modified scenes.")]
            string scene = null,
            [Description("New path, e.g. \"Assets/Scenes/New.unity\" (the folder must exist). Needs one scene: 'scene', or the only loaded one.")]
            string saveAs = null,
            [Description("With saveAs: replace a scene file that already exists there (its content is lost).")]
            bool overwrite = false)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) throw new ToolException("Scenes cannot be saved in Play Mode");
            if (!string.IsNullOrWhiteSpace(saveAs))
            {
                TestJobs.ThrowIfBusy();
                var target = !string.IsNullOrWhiteSpace(scene) ? Targets.FindLoadedScene(scene) : OnlyLoadedScene();
                var path = saveAs.Trim().Replace('\\', '/');
                if (!path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)) path += ".unity";
                if (!path.StartsWith("Assets/", StringComparison.Ordinal) || path.Contains("/../") || path.Contains("/./"))
                    throw new InvalidParamsException("saveAs must be a path under Assets/ ending in .unity");
                var folder = System.IO.Path.GetDirectoryName(path)?.Replace('\\', '/');
                if (!AssetDatabase.IsValidFolder(folder)) throw new ToolException($"Folder '{folder}' does not exist");
                var other = SceneManager.GetSceneByPath(path);
                if (other.IsValid() && other != target) throw new ToolException($"{path} is another open scene");
                var replaces = target.path != path && (AssetDatabase.LoadMainAssetAtPath(path) != null || System.IO.File.Exists(path));
                var label = Targets.SceneLabel(target);
                if (replaces && !overwrite)
                    throw new ToolException($"{path} already exists; pass overwrite=true to replace it with scene '{label}' (its current content is lost). Nothing was saved");
                if (!EditorSceneManager.SaveScene(target, path)) throw new ToolException($"Could not save to {path}");
                var renamed = Targets.SceneLabel(target) != label ? $"; scene '{label}' is now '{Targets.SceneLabel(target)}'" : "";
                return $"Saved {label} as {path}{(replaces ? " (replaced the existing file)" : "")}{renamed}";
            }

            List<Scene> scenes;
            if (!string.IsNullOrWhiteSpace(scene)) scenes = new List<Scene> { Targets.FindLoadedScene(scene) };
            else
            {
                scenes = DirtyScenes();
                if (scenes.Count == 0) return "Nothing to save: no loaded scene has unsaved changes";
            }
            var untitled = scenes.Where(s => string.IsNullOrEmpty(s.path)).ToList();
            if (untitled.Count > 0)
                throw new ToolException($"{string.Join(", ", untitled.Select(Targets.SceneLabel))} was never saved: pass saveAs=\"Assets/….unity\" " +
                                        "(no dialog is shown); nothing was saved");
            var saved = new List<string>();
            foreach (var s in scenes)
            {
                if (!EditorSceneManager.SaveScene(s))
                    throw new ToolException($"Could not save {s.path}" + (saved.Count > 0 ? $" (saved before it: {string.Join(", ", saved)})" : ""));
                saved.Add(s.path);
            }
            return $"Saved {string.Join(", ", saved)}";
        }

        static Scene OnlyLoadedScene()
        {
            var loaded = Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).Where(s => s.isLoaded).ToList();
            if (loaded.Count == 1) return loaded[0];
            throw new InvalidParamsException($"saveAs needs 'scene' when several scenes are loaded: {string.Join(", ", Targets.LoadedSceneLabels())}");
        }
    }

    /// <summary>open_prefab / save_prefab / close_prefab: Prefab Mode without the Editor's save prompts.</summary>
    internal static class PrefabTools
    {
        // PrefabStage.hasUnsavedChanges is internal (Unity 6.3); the scene's own dirty flag is the fallback.
        static readonly PropertyInfo HasUnsavedChanges = typeof(PrefabStage).GetProperty("hasUnsavedChanges",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        public static bool IsDirty(PrefabStage stage)
        {
            if (HasUnsavedChanges != null && HasUnsavedChanges.PropertyType == typeof(bool))
            {
                try { return (bool)HasUnsavedChanges.GetValue(stage); }
                catch (Exception) { /* fall back */ }
            }
            return stage.scene.isDirty;
        }

        /// <summary>Writes the stage contents to its asset with the public API (no dialogs) and marks the stage clean.</summary>
        public static void Save(PrefabStage stage)
        {
            PrefabUtility.SaveAsPrefabAsset(stage.prefabContentsRoot, stage.assetPath, out var success);
            if (!success) throw new ToolException($"Unity could not save {stage.assetPath} (see get_logs)");
            stage.ClearDirtiness();
        }

        [UnityTool("open_prefab",
            "Open a prefab asset in Prefab Mode. Its contents are then addressed by hierarchy paths starting with the " +
            "prefab root's name, and every scene tool works on them; finish with save_prefab and close_prefab. Refused " +
            "while another open prefab has unsaved changes, and busy while a run_tests job is going.")]
        static string OpenPrefab(
            [Description("Prefab asset: path (\"Assets/Prefabs/Enemy.prefab\") or instance id."), JsonTypes("string", "integer")]
            JToken asset)
        {
            if (asset == null) throw new InvalidParamsException("asset must not be empty");
            TestJobs.ThrowIfBusy();
            var resolved = Targets.Resolve(asset, "asset");
            var prefab = resolved as UnityEngine.GameObject;
            if (prefab == null || !EditorUtility.IsPersistent(prefab) || prefab.transform.parent != null)
                throw new ToolException($"{Targets.Describe(resolved)} is not a prefab asset (pass its path or the id of its root)");
            var assetPath = AssetDatabase.GetAssetPath(prefab);
            var type = PrefabUtility.GetPrefabAssetType(prefab);
            if (type != PrefabAssetType.Regular && type != PrefabAssetType.Variant)
                throw new ToolException($"'{assetPath}' is not an editable prefab ({type}); model prefabs cannot be opened in Prefab Mode");

            var current = PrefabStageUtility.GetCurrentPrefabStage();
            if (current != null)
            {
                if (current.assetPath == assetPath) return $"{assetPath} is already open in Prefab Mode; root \"{current.prefabContentsRoot.name}\" #{current.prefabContentsRoot.GetInstanceID()}";
                if (IsDirty(current)) throw new ToolException($"Prefab Mode has unsaved changes in {current.assetPath}; save_prefab or close_prefab discard=true first");
            }
            var stage = PrefabStageUtility.OpenPrefab(assetPath);
            if (stage == null || stage.prefabContentsRoot == null) throw new ToolException($"Unity did not open {assetPath} in Prefab Mode (see get_logs)");
            var root = stage.prefabContentsRoot;
            return $"Opened {assetPath} in Prefab Mode; root \"{root.name}\" #{root.GetInstanceID()} with {root.transform.childCount} children. " +
                   $"Address its objects as \"{root.name}/Child\".";
        }

        [UnityTool("save_prefab", "Save the prefab open in Prefab Mode to its asset (no dialogs).")]
        static string SavePrefab()
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage() ?? throw new ToolException("No prefab is open in Prefab Mode (open_prefab)");
            Save(stage);
            return $"Saved {stage.assetPath}";
        }

        [UnityTool("close_prefab",
            "Leave Prefab Mode and return to the scenes. Refused (no dialog) while it has unsaved changes, unless " +
            "discard=true drops them. Busy while a run_tests job is going.")]
        static string ClosePrefab([Description("Discard unsaved changes instead of refusing.")] bool discard = false)
        {
            TestJobs.ThrowIfBusy();
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage == null) return "Prefab Mode is not open";
            var path = stage.assetPath;
            var wasDirty = IsDirty(stage);
            if (wasDirty)
            {
                if (!discard) throw new ToolException($"{path} has unsaved changes in Prefab Mode; save_prefab first, or close_prefab discard=true");
                // A clean stage is left without the "save changes?" prompt.
                stage.ClearDirtiness();
            }
            StageUtility.GoToMainStage();
            if (PrefabStageUtility.GetCurrentPrefabStage() != null) throw new ToolException("Unity stayed in Prefab Mode (see get_logs)");
            var note = !discard ? ""
                : wasDirty ? "; unsaved changes discarded"
                : "; nothing to discard (no unsaved changes: with Prefab Mode auto-save on, edits were already saved to the asset)";
            return $"Closed Prefab Mode ({path}){note}";
        }
    }
}
