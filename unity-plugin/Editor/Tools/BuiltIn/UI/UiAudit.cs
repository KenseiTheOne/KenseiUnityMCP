using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using UnityEngine;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// Layout defects found by measuring a <see cref="UiSnapshot"/>. Every rule is written to leave intended designs
    /// alone (nesting, layering, scrolling, cropped images), and each finding carries the ids and numbers behind it.
    /// </summary>
    internal static class UiAudit
    {
        const int MaxPerRule = 15;
        const int MaxPairCandidates = 400;

        /// <summary>Two controls conflict when they share at least this much of the smaller one…</summary>
        internal const float OverlapMin = 0.10f;

        /// <summary>…and less than this: a control wholly inside another one is layering (a button over a scroll area).</summary>
        internal const float OverlapMax = 0.95f;

        /// <summary>The share of a rect that has to be outside or cut before it is worth a finding.</summary>
        internal const float HiddenMin = 0.02f;

        /// <summary>44 pt (Apple's minimum target) on a 390 pt wide phone, as a share of the screen's short side.</summary>
        internal const float AutoTouchShare = 44f / 390f;

        internal static int AutoTouchSize(Vector2Int screen) => Mathf.RoundToInt(Math.Min(screen.x, screen.y) * AutoTouchShare);

        public static void Write(StringBuilder sb, UiSnapshot snapshot, Func<object, bool> inRoot, int minTouchSize)
        {
            var touch = minTouchSize > 0 ? minTouchSize : AutoTouchSize(snapshot.Screen);
            var sections = new List<(string title, List<string> findings)>
            {
                ("unreachable (an enabled control whose tap point something else takes)", Unreachable(snapshot, inRoot)),
                ($"overlap (reachable controls, neither inside the other, sharing {Percent(OverlapMin)}-{Percent(OverlapMax)} of the smaller)", Overlaps(snapshot, inRoot)),
                ("off-screen (controls and texts; scroll content exempt)", OffScreen(snapshot, inRoot)),
                ("clipped by a mask (controls and texts; scroll content exempt)", Clipped(snapshot, inRoot)),
                ("text does not fit", TextOverflow(snapshot, inRoot)),
                ($"touch target under {touch} px{(minTouchSize > 0 ? "" : " (auto: 44 pt on a 390 pt wide phone)")}", SmallTargets(snapshot, inRoot, touch)),
                ("invisible blocker (alpha 0, still a raycast target)", InvisibleBlockers(snapshot, inRoot)),
            };
            var count = sections.Sum(s => s.findings.Count);
            sb.AppendLine();
            var stale = snapshot.Groups.Count(g => g.Stale);
            if (stale > 0) sb.AppendLine($"Left out of the audit: {stale} canvas(es)/document(s) still laid out for another Game view size (marked above).");
            if (count == 0)
            {
                sb.AppendLine($"Audit: no findings (unreachable, overlap, off-screen, clipped, text fit, touch target under {touch} px, invisible blockers).");
                return;
            }
            sb.AppendLine($"Audit: {count} findings");
            foreach (var (title, findings) in sections)
            {
                if (findings.Count == 0) continue;
                sb.AppendLine($"{title}: {findings.Count}");
                foreach (var finding in findings.Take(MaxPerRule)) sb.Append("  ").AppendLine(finding);
                if (findings.Count > MaxPerRule) sb.AppendLine($"  … {findings.Count - MaxPerRule} more");
            }
        }

        static IEnumerable<UiElement> In(UiSnapshot snapshot, Func<object, bool> inRoot) =>
            inRoot == null ? snapshot.Measured() : snapshot.Measured().Where(e => inRoot(e.Source));

        static bool IsControl(UiElement element) => element.Interactable && element.Enabled;

        internal static List<string> Unreachable(UiSnapshot snapshot, Func<object, bool> inRoot) =>
            In(snapshot, inRoot)
                .Where(e => IsControl(e) && (e.Pointer == PointerState.Blocked || e.Pointer == PointerState.NotHit))
                // A control whose tap point is taken by something inside it (an input field in a scroll view, a nested
                // carousel) is nesting, as in the overlap rule: the listing says where the pointer goes, the audit is silent.
                .Where(e => !IsInside(e.BlockerSource, e.Source))
                .Select(e => $"{e.Ref} {e.Kind} at {Point(e.TapPoint)}: {e.PointerNote}")
                .ToList();

        /// <summary>Whether <paramref name="inner"/> (a GameObject or a VisualElement) is below <paramref name="outer"/> in its hierarchy.</summary>
        static bool IsInside(object inner, object outer)
        {
            if (inner is GameObject child && outer is GameObject parent) return child != parent && child.transform.IsChildOf(parent.transform);
#if KENSEI_MCP_UITK
            if (inner is UnityEngine.UIElements.VisualElement element && outer is UnityEngine.UIElements.VisualElement ancestor)
                for (var e = element.hierarchy.parent; e != null; e = e.hierarchy.parent)
                    if (e == ancestor) return true;
#endif
            return false;
        }

        /// <summary>The part of a control a pointer can reach: its hit area cut by masks and the screen.</summary>
        static UiRect Reach(UiElement element, UiRect screen) =>
            element.Masked(element.HitArea.IsEmpty ? element.Rect : element.HitArea).Intersect(screen);

        internal static List<string> Overlaps(UiSnapshot snapshot, Func<object, bool> inRoot)
        {
            var screen = UiScreen.Bounds(snapshot.Screen);
            // Only controls that take a pointer at their own tap point: one buried under a popup is covered, not in conflict.
            var controls = snapshot.Measured().Where(e => IsControl(e) && e.Pointer == PointerState.Receives).Take(MaxPairCandidates).ToList();
            var findings = new List<string>();
            for (var i = 0; i < controls.Count; i++)
                for (var j = i + 1; j < controls.Count; j++)
                {
                    var a = controls[i];
                    var b = controls[j];
                    if (inRoot != null && !inRoot(a.Source) && !inRoot(b.Source)) continue;
                    if (a.IsDescendantOf(b) || b.IsDescendantOf(a)) continue;
                    var reachA = Reach(a, screen);
                    var reachB = Reach(b, screen);
                    var shared = reachA.Intersect(reachB);
                    if (shared.W < 2 || shared.H < 2) continue;
                    var smaller = reachA.Area <= reachB.Area ? a : b;
                    var share = shared.Area / Math.Min(reachA.Area, reachB.Area);
                    if (share < OverlapMin || share >= OverlapMax) continue;
                    findings.Add($"{a.Ref} {a.Kind} × {b.Ref} {b.Kind}: share {shared.Size} px at {UiRect.Px(shared.X)},{UiRect.Px(shared.Y)} = {Percent(share)} of {smaller.Label}");
                }
            return findings;
        }

        static bool IsMeasured(UiElement element) => (element.Interactable || element.IsText) && !element.Scrollable;

        internal static List<string> OffScreen(UiSnapshot snapshot, Func<object, bool> inRoot)
        {
            var screen = UiScreen.Bounds(snapshot.Screen);
            var findings = new List<string>();
            foreach (var element in In(snapshot, inRoot))
            {
                if (!IsMeasured(element) || element.Rect.Area <= 0) continue;
                var outside = 1 - element.Rect.Intersect(screen).Area / element.Rect.Area;
                if (outside < HiddenMin) continue;
                findings.Add(outside >= 0.999f
                    ? $"{element.Ref} {element.Kind}: fully outside, rect {element.Rect}, Game view {snapshot.Screen.x}x{snapshot.Screen.y}"
                    : $"{element.Ref} {element.Kind}: {Percent(outside)} outside, rect {element.Rect} ({Overhang(element.Rect, screen)})");
            }
            return findings;
        }

        static string Overhang(UiRect rect, UiRect screen)
        {
            var parts = new List<string>();
            if (rect.X < screen.X) parts.Add($"{UiRect.Px(screen.X - rect.X)} px past the left edge");
            if (rect.Y < screen.Y) parts.Add($"{UiRect.Px(screen.Y - rect.Y)} px past the top");
            if (rect.Right > screen.Right) parts.Add($"{UiRect.Px(rect.Right - screen.Right)} px past the right edge");
            if (rect.Bottom > screen.Bottom) parts.Add($"{UiRect.Px(rect.Bottom - screen.Bottom)} px past the bottom");
            return string.Join(", ", parts);
        }

        internal static List<string> Clipped(UiSnapshot snapshot, Func<object, bool> inRoot)
        {
            var findings = new List<string>();
            foreach (var element in In(snapshot, inRoot))
            {
                if (!IsMeasured(element) || element.ClippedBy == null || element.Rect.Area <= 0) continue;
                var hidden = 1 - element.Masked(element.Rect).Area / element.Rect.Area;
                if (hidden < HiddenMin) continue;
                findings.Add($"{element.Ref} {element.Kind}: {Percent(hidden)} hidden by {element.ClippedBy}, rect {element.Rect}, visible {element.Masked(element.Rect)}");
            }
            return findings;
        }

        internal static List<string> TextOverflow(UiSnapshot snapshot, Func<object, bool> inRoot) =>
            In(snapshot, inRoot).Where(e => e.TextProblem != null)
                .Select(e => $"{e.Ref} {UiTool.Quote(e.Text ?? "")}: {e.TextProblem}").ToList();

        internal static List<string> SmallTargets(UiSnapshot snapshot, Func<object, bool> inRoot, int minSize)
        {
            var findings = new List<string>();
            foreach (var element in In(snapshot, inRoot))
            {
                // Scrollbars are indicators on touch screens; a control that is not on screen is another finding.
                if (!IsControl(element) || element.Pointer == PointerState.NotVisible || element.Kind == "Scrollbar" || element.Kind == "Scroller") continue;
                var area = element.HitArea.IsEmpty ? element.Rect : element.HitArea;
                if (area.W >= minSize - 0.5f && area.H >= minSize - 0.5f) continue;
                findings.Add($"{element.Ref} {element.Kind}: hit area {area.Size} px");
            }
            return findings;
        }

        internal static List<string> InvisibleBlockers(UiSnapshot snapshot, Func<object, bool> inRoot)
        {
            var findings = new List<string>();
            foreach (var group in snapshot.Groups.Where(g => !g.Stale))
                foreach (var blocker in group.InvisibleBlockers)
                {
                    var blocked = snapshot.Measured()
                        .Where(e => e.BlockerSource is GameObject taker && (taker == blocker.Source || (blocker.IsHiddenGroup && taker.transform.IsChildOf(blocker.Source.transform))))
                        .ToList();
                    if (inRoot != null && !inRoot(blocker.Source) && !blocked.Any(e => inRoot(e.Source))) continue;
                    var what = blocker.IsHiddenGroup
                        ? $"CanvasGroup at alpha 0 with blocksRaycasts on: {blocker.Count} invisible raycast target(s) over {blocker.Rect}"
                        : $"alpha 0, raycastTarget on, no pointer handler, rect {blocker.Rect}";
                    var blocks = blocked.Count == 0 ? "" : "; blocks " + string.Join(", ", blocked.Take(5).Select(e => e.Ref)) + (blocked.Count > 5 ? $" and {blocked.Count - 5} more" : "");
                    findings.Add($"{blocker.Ref}: {what}{blocks}");
                }
            return findings;
        }

        static string Percent(float share) => Mathf.RoundToInt(share * 100).ToString(CultureInfo.InvariantCulture) + "%";

        static string Point(Vector2 point) => $"{UiRect.Px(point.x)},{UiRect.Px(point.y)}";
    }
}
