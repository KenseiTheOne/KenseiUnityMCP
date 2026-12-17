using System.Collections.Generic;
using UnityEngine;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>Why an interactable element would not get a pointer pressed at its tap point.</summary>
    internal enum PointerState
    {
        /// <summary>Not checked (not interactable, disabled or filtered out).</summary>
        Unknown,
        Receives,
        /// <summary>Something above it takes the pointer.</summary>
        Blocked,
        /// <summary>A pointer there does not reach it at all (no raycast target, raycaster or picking).</summary>
        NotHit,
        /// <summary>No visible part on screen to press.</summary>
        NotVisible,
    }

    /// <summary>One visible UI element, from uGUI or UI Toolkit, in the terms get_ui prints and the audit measures.</summary>
    internal sealed class UiElement
    {
        /// <summary>How the other tools address it: "#instanceId" printed after the name (uGUI) or "Doc//path" (UI Toolkit).</summary>
        public string Id;

        /// <summary>What the list line starts with: the object name (uGUI) or the path inside the document (UI Toolkit).</summary>
        public string Label;

        /// <summary>Name the filter matches (uGUI object name, UI Toolkit element name or type).</summary>
        public string Name;

        public string Kind;
        public UiRect Rect;

        /// <summary>Rect ∩ ancestor masks ∩ screen: what can be seen and pressed.</summary>
        public UiRect Visible;

        /// <summary>The area the ancestor masks leave (screen pixels), when there is a mask above.</summary>
        public UiRect? Clip;

        /// <summary>The innermost mask that cuts the element, for audit evidence.</summary>
        public string ClippedBy;

        public string Text;
        public bool IsText;
        public string Value;
        public bool Interactable;
        public bool Enabled = true;

        /// <summary>Drawn with zero alpha but still a raycast target.</summary>
        public bool Invisible;

        public UiElement Parent;
        public UiGroup Group;

        /// <summary>
        /// The area that takes a pointer for this element: the bounds of its raycast-target graphics, each cut by the
        /// masks inside the element (a scroll view's viewport) but not by those above it (see <see cref="Clip"/>).
        /// </summary>
        public UiRect HitArea;

        public PointerState Pointer;

        /// <summary>For <see cref="PointerState.Blocked"/>/<see cref="PointerState.NotHit"/>: what takes the pointer or why nothing does.</summary>
        public string PointerNote;

        /// <summary>The listed element that takes the pointer instead, when it is one.</summary>
        public UiElement Blocker;

        /// <summary>The object that takes the pointer instead (a GameObject or VisualElement), listed or not.</summary>
        public object BlockerSource;

        /// <summary>Text does not fit: what it needs against what it has; null when it fits or cannot be measured.</summary>
        public string TextProblem;

        /// <summary>Inside scrollable content: being cut by the viewport is how scrolling works, not a defect.</summary>
        public bool Scrollable;

        /// <summary>Source object (GameObject or VisualElement).</summary>
        public object Source;

        public bool IsDescendantOf(UiElement other)
        {
            for (var p = Parent; p != null; p = p.Parent)
                if (p == other) return true;
            return false;
        }

        public UiRect Masked(UiRect rect) => Clip.HasValue ? rect.Intersect(Clip.Value) : rect;

        /// <summary>Where a tap on the element lands: the centre of its visible part.</summary>
        public Vector2 TapPoint => Visible.Center;

        public string Ref => Id.StartsWith("#") ? $"{Label} {Id}" : Id;
    }

    /// <summary>A canvas or a UI Toolkit document with its elements in draw (hierarchy) order.</summary>
    internal sealed class UiGroup
    {
        public string Header;
        public readonly List<UiElement> Elements = new List<UiElement>();

        /// <summary>Graphics that swallow pointers while showing nothing, as the audit reports them.</summary>
        public readonly List<UiBlocker> InvisibleBlockers = new List<UiBlocker>();

        /// <summary>
        /// Still laid out for another Game view size, and it could not be brought up to date: its rects are listed as
        /// they are (the header says so) and stay out of the audit, where every one of them would be a false finding.
        /// </summary>
        public bool Stale;
    }

    /// <summary>
    /// A fully transparent raycast target that leads to no pointer handler, or (<see cref="Count"/> graphics under) a
    /// CanvasGroup hidden with alpha 0 that still blocks raycasts.
    /// </summary>
    internal sealed class UiBlocker
    {
        public string Ref;
        public UiRect Rect;
        public int Count;

        /// <summary>The graphic's GameObject, or the hidden CanvasGroup's.</summary>
        public GameObject Source;

        public bool IsHiddenGroup;
    }

    /// <summary>Everything one read of the screen found.</summary>
    internal sealed class UiSnapshot
    {
        public Vector2Int Screen;
        public readonly List<UiGroup> Groups = new List<UiGroup>();
        public readonly List<string> Notes = new List<string>();

        public IEnumerable<UiElement> Elements()
        {
            foreach (var group in Groups)
                foreach (var element in group.Elements)
                    yield return element;
        }

        /// <summary>The elements whose positions can be trusted: those of groups that are not <see cref="UiGroup.Stale"/>.</summary>
        public IEnumerable<UiElement> Measured()
        {
            foreach (var group in Groups)
            {
                if (group.Stale) continue;
                foreach (var element in group.Elements)
                    yield return element;
            }
        }
    }
}
