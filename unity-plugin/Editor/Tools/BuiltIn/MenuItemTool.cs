using System.ComponentModel;
using UnityEditor;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    internal static class MenuItemTool
    {
        [UnityTool("execute_menu_item",
            "Run a Unity Editor menu item by its path, e.g. \"Assets/Refresh\" or \"GameObject/Create Empty\". " +
            "Warning: an item that opens a modal dialog or window blocks the Editor main thread until someone closes " +
            "it; avoid such items. status then reports \"blocked by a modal dialog\" with its title and buttons (a " +
            "message box can be answered with answer_dialog; a modal window or a file picker has to be closed by the " +
            "user), or \"main thread busy\" where dialogs cannot be looked at (Linux, batch mode).",
            TimeoutMs = 30000)]
        static string ExecuteMenuItem(
            [Description("Menu path as shown in the Editor menus, segments separated by '/', e.g. \"Edit/Play\".")]
            string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidParamsException("path must not be empty");
            if (!EditorApplication.ExecuteMenuItem(path))
                throw new ToolException($"Menu item \"{path}\" not found or not available in the current state");
            return $"Executed \"{path}\"";
        }
    }
}
