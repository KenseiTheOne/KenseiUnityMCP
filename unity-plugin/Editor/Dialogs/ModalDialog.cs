using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Kensei.UnityMcp.Dialogs
{
    /// <summary>
    /// One modal window that holds the Editor main thread, as the operating system shows it. <see cref="Buttons"/>
    /// are the buttons <c>dialog/answer</c> can press, in the order the OS lists them: a message box has them, a
    /// modal Editor window or a file picker does not.
    /// </summary>
    internal sealed class ModalDialog
    {
        const int MaxTextLength = 2000;

        public ModalDialog(string title, string message, IEnumerable<string> buttons)
        {
            Title = Limit(title);
            Message = Limit(message);
            Buttons = (buttons ?? Enumerable.Empty<string>()).Select(Limit).ToArray();
        }

        public string Title { get; }
        public string Message { get; }
        public IReadOnlyList<string> Buttons { get; }

        /// <summary>
        /// Builds a dialog from what a window shows. An alert has no window title: its first text is the title and the
        /// rest is the message. A titled window (a modal Editor window) repeats its title as a text.
        /// </summary>
        public static ModalDialog FromWindow(string windowTitle, IEnumerable<string> texts, IEnumerable<string> buttons)
        {
            var title = (windowTitle ?? "").Trim();
            var lines = (texts ?? Enumerable.Empty<string>())
                .Select(t => (t ?? "").Trim())
                .Where(t => t.Length > 0)
                .ToList();
            if (title.Length == 0 && lines.Count > 0)
            {
                title = lines[0];
                lines.RemoveAt(0);
            }
            else
            {
                lines.RemoveAll(t => t == title);
            }
            var named = (buttons ?? Enumerable.Empty<string>()).Select(b => (b ?? "").Trim()).Where(b => b.Length > 0);
            return new ModalDialog(title, string.Join("\n", lines), named);
        }

        /// <summary>True when both show the same title, message and buttons: the same dialog, as far as can be told.</summary>
        public bool Matches(ModalDialog other) =>
            other != null && Title == other.Title && Message == other.Message && Buttons.SequenceEqual(other.Buttons);

        public JObject ToJson() => new JObject
        {
            ["title"] = Title,
            ["message"] = Message,
            ["buttons"] = new JArray(Buttons),
        };

        /// <summary>One line for messages: <c>"Title" — message [A | B]</c>.</summary>
        public string Describe()
        {
            var message = Message.Length > 0 ? " — " + Message.Replace("\r", "").Replace("\n", " ") : "";
            var buttons = Buttons.Count > 0 ? " [" + string.Join(" | ", Buttons) + "]" : " (no buttons that can be pressed)";
            return $"\"{Title}\"{message}{buttons}";
        }

        /// <summary>
        /// Finds the button to press: by label (case-insensitive, surrounding spaces ignored) or by 1-based position in
        /// <see cref="Buttons"/>. Returns its 0-based index, or -1 with <paramref name="error"/> saying why.
        /// </summary>
        public int FindButton(string label, int? index, out string error)
        {
            error = null;
            var listed = Buttons.Count > 0 ? string.Join(" | ", Buttons) : "none";
            if (Buttons.Count == 0)
            {
                error = $"the dialog \"{Title}\" has no buttons that can be pressed (a modal Editor window or a file picker): ask the user to close it";
                return -1;
            }
            if ((label == null) == (index == null))
            {
                error = "give either 'button' (a label) or 'index' (1-based), not both and not neither";
                return -1;
            }
            if (index != null)
            {
                if (index >= 1 && index <= Buttons.Count) return index.Value - 1;
                error = $"index {index} is out of range: the dialog \"{Title}\" has {Buttons.Count} button(s): {listed}";
                return -1;
            }

            var wanted = label.Trim();
            var matches = Enumerable.Range(0, Buttons.Count)
                .Where(i => string.Equals(Buttons[i], wanted, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count == 1) return matches[0];
            error = matches.Count == 0
                ? $"the dialog \"{Title}\" has no button \"{wanted}\"; its buttons: {listed}"
                : $"the dialog \"{Title}\" has {matches.Count} buttons labelled \"{wanted}\"; choose one by 'index' (1-based) in: {listed}";
            return -1;
        }

        static string Limit(string text)
        {
            text = text ?? "";
            return text.Length <= MaxTextLength ? text : text.Substring(0, MaxTextLength) + "…";
        }
    }
}
