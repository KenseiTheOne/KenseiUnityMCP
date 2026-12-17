using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// TextMeshPro through reflection: TMP lives in its own assembly (Unity.TextMeshPro, part of com.unity.ugui 2.x, a
    /// separate package before that) which the plugin does not reference. Only a handful of members are needed, and a
    /// missing one just means that fact is not reported.
    /// </summary>
    internal static class TmpText
    {
        const BindingFlags Public = BindingFlags.Instance | BindingFlags.Public;

        static readonly Dictionary<(Type, string), PropertyInfo> Properties = new Dictionary<(Type, string), PropertyInfo>();
        static Type _type;
        static MethodInfo _preferredValues;
        static bool _resolved;

        /// <summary>TMPro.TMP_Text, or null when TextMeshPro is not in the project.</summary>
        internal static Type TextType
        {
            get
            {
                if (_resolved) return _type;
                _resolved = true;
                _type = Type.GetType("TMPro.TMP_Text, Unity.TextMeshPro", false);
                _preferredValues = _type?.GetMethod("GetPreferredValues", Public, null, new[] { typeof(string), typeof(float), typeof(float) }, null);
                return _type;
            }
        }

        /// <summary>The members <see cref="Problem"/> reads that this TextMeshPro version lacks (for tests and diagnostics).</summary>
        internal static List<string> MissingMembers()
        {
            var missing = new List<string>();
            if (TextType == null) return missing;
            foreach (var name in new[] { "text", "isTextTruncated", "isTextOverflowing", "enableAutoSizing", "overflowMode", "margin" })
                if (TextType.GetProperty(name, Public) == null) missing.Add(name);
            if (TextType.GetProperty("textWrappingMode", Public) == null && TextType.GetProperty("enableWordWrapping", Public) == null) missing.Add("textWrappingMode");
            if (_preferredValues == null) missing.Add("GetPreferredValues(string, float, float)");
            return missing;
        }

        public static bool Is(Component component) => TextType != null && TextType.IsInstanceOfType(component);

        /// <summary>A public string property of any component (TMP_Text.text, TMP_InputField.text), or null.</summary>
        public static string StringProperty(Component component, string name) => Get(component, name) as string;

        // TMP's own "no limit" width (TMP_Text.k_LargePositiveFloat).
        const float Unbounded = 32767f;

        /// <summary>
        /// What the text needs against the given rect size (in the RectTransform's units), or null when it fits. TMP's
        /// own verdict after layout (isTextTruncated, isTextOverflowing) comes first; without one, the preferred size
        /// is compared — except with auto-sizing, whose preferred size is for the largest font.
        /// </summary>
        public static (Vector2 needs, string effect)? Problem(Component text, Vector2 size)
        {
            var content = StringProperty(text, "text");
            if (string.IsNullOrEmpty(content)) return null;
            var margin = Get(text, "margin") is Vector4 value ? value : Vector4.zero;
            var wraps = Wraps(text);
            var preferred = Preferred(text, content, wraps ? WrapWidth(size, margin) : Unbounded) ?? size;
            return Fit(size, preferred, wraps, Get(text, "isTextTruncated") is true, Get(text, "isTextOverflowing") is true,
                Get(text, "enableAutoSizing") is true, Get(text, "overflowMode")?.ToString());
        }

        /// <summary>The width TMP lays lines out in: the rect less its margins (left, top, right, bottom); this is what GetPreferredValues takes.</summary>
        internal static float WrapWidth(Vector2 rect, Vector4 margin) => Mathf.Max(1f, rect.x - margin.x - margin.z);

        /// <summary>
        /// The verdict from numbers alone. <paramref name="preferred"/> is what GetPreferredValues returned: it already
        /// includes the (positive) margins, so it is compared against the whole rect, not the rect less margins.
        /// </summary>
        internal static (Vector2 needs, string effect)? Fit(Vector2 rect, Vector2 preferred, bool wraps, bool truncated, bool overflowing,
            bool autoSizing, string overflowMode)
        {
            // Wrapped text takes the width it is given; what it needs is height.
            var needs = new Vector2(wraps ? rect.x : preferred.x, preferred.y);
            if (truncated) return (needs, $"truncated, overflow mode {overflowMode}");
            if (overflowing) return (needs, "spills outside its rect");
            if (autoSizing) return null;
            const float tolerance = 1f;
            if (needs.x <= rect.x + tolerance && needs.y <= rect.y + tolerance) return null;
            var mode = overflowMode ?? "Overflow";
            return (needs, mode == "Overflow" ? "spills outside its rect" : $"cut, overflow mode {mode}");
        }

        static bool Wraps(Component text)
        {
            var mode = Get(text, "textWrappingMode");
            if (mode != null)
            {
                var name = mode.ToString();
                return name == "Normal" || name == "PreserveWhitespace";
            }
            return Get(text, "enableWordWrapping") is true;
        }

        static Vector2? Preferred(Component text, string content, float width)
        {
            if (_preferredValues == null) return null;
            try { return (Vector2)_preferredValues.Invoke(text, new object[] { content, width, 0f }); }
            catch (Exception) { return null; }
        }

        static object Get(Component component, string name)
        {
            if (component == null) return null;
            var key = (component.GetType(), name);
            if (!Properties.TryGetValue(key, out var property))
            {
                property = key.Item1.GetProperty(name, Public);
                if (property != null && (!property.CanRead || property.GetIndexParameters().Length > 0)) property = null;
                Properties[key] = property;
            }
            if (property == null) return null;
            try { return property.GetValue(component); }
            catch (Exception) { return null; }
        }
    }
}
