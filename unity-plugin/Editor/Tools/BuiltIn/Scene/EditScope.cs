using System;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// One Undo group per tool call, named "MCP: &lt;tool&gt;", plus the bookkeeping every scene/asset change shares:
    /// dirty marking, the Play Mode warning and the Console errors Unity reports instead of throwing.
    /// </summary>
    internal sealed class EditScope : IDisposable
    {
        public const string PlayModeWarning = "Warning: Play Mode — changes to scene objects are lost when Play Mode ends.";

        readonly int _group;
        readonly long _logsBefore;

        public EditScope(string tool)
        {
            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName("MCP: " + tool);
            _group = Undo.GetCurrentGroup();
            _logsBefore = Plugin.Logs.LastSeq;
        }

        public void Dispose() => Undo.CollapseUndoOperations(_group);

        /// <summary>
        /// What Unity logged since the scope began, e.g. why AddComponent returned null (Unity reports such refusals as
        /// plain Log messages, not errors).
        /// </summary>
        public string LoggedProblems()
        {
            var logs = Plugin.Logs.Query(LogLevel.Log, _logsBefore, null, 5);
            return string.Join("; ", logs.Entries.Select(e => e.Message.Split('\n')[0]));
        }

        /// <summary>
        /// Marks an asset as modified so that it gets saved. Scenes (and Prefab Mode) need nothing: every tool changes
        /// them through Undo, which marks them dirty, and undoing back to the saved state makes them clean again,
        /// exactly as with edits in the Editor UI (an explicit MarkSceneDirty would break that).
        /// </summary>
        public static void MarkDirty(Object obj)
        {
            if (obj != null && EditorUtility.IsPersistent(obj)) EditorUtility.SetDirty(obj);
        }

        /// <summary>The Play Mode warning (with a leading newline) when in Play Mode, otherwise "".</summary>
        public static string PlayModeNote(Object changed = null) =>
            EditorApplication.isPlaying && (changed == null || !EditorUtility.IsPersistent(changed)) ? "\n" + PlayModeWarning : "";
    }
}
