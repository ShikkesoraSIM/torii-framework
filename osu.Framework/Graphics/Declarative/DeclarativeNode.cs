// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.AspNetCore.Components;
using osu.Framework.Graphics.Declarative.Css;

namespace osu.Framework.Graphics.Declarative
{
    /// <summary>
    /// Represents a live node in the declarative DOM + Custom Component tree, paired 1:1 with
    /// an underlying <see cref="osu.Framework.Graphics.Drawable"/>.
    /// </summary>
    public sealed class DeclarativeNode
    {
        private static int nextId;

        public int NodeId { get; } = Interlocked.Increment(ref nextId);

        /// <summary>
        /// Lowercase primitive tag ("container", "flow", "grid", "box", "text", "sprite", "icon", "scroll", "input", "procedural")
        /// or PascalCase custom component name ("MainMenuView", "CookieLogo", "MenuButton").
        /// </summary>
        public string TagName { get; set; }

        /// <summary>
        /// True when this node is the host root of a declared Razor custom component.
        /// </summary>
        public bool IsCustomComponent { get; set; }

        public IComponent? ComponentInstance { get; set; }
        public int? RazorComponentId { get; set; }

        /// <summary>
        /// Optional component-scoped part name (e.g. <c>part="bg"</c>), targeted in CSS via <c>MenuButton::part(bg)</c>.
        /// </summary>
        public string? PartName { get; set; }

        /// <summary>
        /// Nearest enclosing custom component node that owns this node's <see cref="PartName"/>.
        /// </summary>
        public DeclarativeNode? OwnerComponent { get; set; }

        public Drawable Drawable { get; set; }

        public DeclarativeNode? Parent { get; private set; }
        public List<DeclarativeNode> Children { get; } = new();

        public Dictionary<string, string> Attributes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> InlineStyles { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Inline styles passed by the parent on a component's tag (<c>&lt;MenuButton style="..."&gt;</c>). They override the
        /// component's own <c>&lt;host style="..."&gt;</c>, like an outer <c>style</c> attribute overrides a shadow host's styles.
        /// </summary>
        public Dictionary<string, string> OuterInlineStyles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Classes { get; } = new(StringComparer.Ordinal);

        public StylePseudoState PseudoStates { get; set; }
        public string? TextContent { get; set; }

        /// <summary>
        /// Whether this node has completed its initial <c>@starting-style</c> frame.
        /// </summary>
        public bool HasAppliedInitialStyle { get; set; }

        /// <summary>
        /// True while the node is playing an <c>:exiting</c> CSS transition before disposal.
        /// </summary>
        public bool IsExiting { get; set; }

        /// <summary>
        /// True if this custom component was replaced by an active declarative UI skin override.
        /// </summary>
        public bool IsSkinOverride { get; set; }

        /// <summary>
        /// Non-null if this node was injected by a skin <c>insert</c> patch (e.g. <c>inside-before</c>).
        /// </summary>
        public string? SkinExtensionOrigin { get; set; }

        /// <summary>
        /// True if this node's drawable was removed from the scene graph by a skin <c>remove</c> patch.
        /// </summary>
        public bool IsRemovedBySkin { get; set; }

        /// <summary>
        /// True when this custom component's template has a <c>&lt;host&gt;</c> element whose attributes apply to this node.
        /// </summary>
        public bool IsHostBound { get; set; }

        /// <summary>
        /// Razor component ID whose render tree created this node (used to re-sync attributes passed on component tags).
        /// </summary>
        public int? CreatedByComponentId { get; set; }

        /// <summary>
        /// CSS <c>order</c> (flow position) and <c>z-index</c> (draw order) resolved for this node.
        /// </summary>
        public float CssOrder { get; set; }

        public float CssZIndex { get; set; }

        /// <summary>
        /// CSS <c>-osu-draw-order: reverse</c> on this node: earlier children draw on top of later ones.
        /// </summary>
        public bool ReverseChildDrawOrder { get; set; }

        /// <summary>
        /// Values of inherited CSS properties (<c>color</c>, <c>font-size</c>, <c>font-weight</c>, <c>-osu-shadow</c>) visible to descendants.
        /// </summary>
        public Dictionary<string, string> InheritedValues { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Style problems found while cascading this node (unknown properties, unparsable values), shown in the DOM inspector.
        /// </summary>
        public List<string> StyleWarnings { get; } = new();

        /// <summary>
        /// Engine-private per-node style state (initial values, owned properties, transitions, animations).
        /// </summary>
        internal NodeStyleState? StyleState { get; set; }

        private int hoverSources;
        private int activeSources;

        /// <summary>
        /// Adds or removes a hover source on this node and all of its DOM ancestors, so CSS <c>:hover</c> applies to
        /// every ancestor of the hovered element (as in CSS), even when an inner interactive element blocks input.
        /// </summary>
        public void AddHoverSource(bool hovered)
        {
            for (var n = this; n != null; n = n.Parent)
            {
                n.hoverSources = Math.Max(0, n.hoverSources + (hovered ? 1 : -1));
                n.SetPseudoState(StylePseudoState.Hover, n.hoverSources > 0);
            }
        }

        public void AddActiveSource(bool active)
        {
            for (var n = this; n != null; n = n.Parent)
            {
                n.activeSources = Math.Max(0, n.activeSources + (active ? 1 : -1));
                n.SetPseudoState(StylePseudoState.Active, n.activeSources > 0);
            }
        }

        /// <summary>
        /// True when any matched CSS property on this node uses live engine variables
        /// (<c>--beat-kick</c>, <c>--cursor-dx</c>, <c>--cursor-dy</c>, <c>--kiai</c>).
        /// </summary>
        public bool UsesLiveEngineVars { get; set; }

        /// <summary>
        /// Resolved CSS custom properties (<c>--*</c>) inherited + declared on this node.
        /// </summary>
        public Dictionary<string, string> CustomProperties { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Last resolved CSS declarations (property name -> resolved string value) for the DOM inspector.
        /// </summary>
        public Dictionary<string, string> ComputedDeclarations { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Selector strings of CSS rules that matched this node on the last cascade pass (for the DOM inspector).
        /// </summary>
        public List<string> MatchedSelectors { get; } = new();

        /// <summary>
        /// Transition definitions parsed from the CSS <c>transition</c> properties on the last cascade.
        /// </summary>
        public List<CssTransitionSpec> ActiveTransitions { get; } = new();

        /// <summary>
        /// Name of the currently running <c>@keyframes</c> animation (if any).
        /// </summary>
        public string? RunningAnimationSignature { get; set; }

        /// <summary>
        /// Fired when pseudo-states change (with the flags that changed) so the renderer can restyle this node.
        /// </summary>
        public event Action<DeclarativeNode, StylePseudoState>? StateInvalidated;

        /// <summary>
        /// Renderer-private event handler bookkeeping.
        /// </summary>
        internal object? EventState { get; set; }

        /// <summary>
        /// Active <see cref="CssEngine"/> attached to the root node of this declarative tree (for DOM/CSS inspection).
        /// </summary>
        public CssEngine? CssEngine { get; set; }

        public CssEngine? FindCssEngine()
        {
            for (var cur = this; cur != null; cur = cur.Parent)
            {
                if (cur.CssEngine != null)
                    return cur.CssEngine;
            }
            return null;
        }

        public DeclarativeNode(string tagName, Drawable drawable, bool isCustomComponent = false)
        {
            TagName = tagName;
            Drawable = drawable;
            IsCustomComponent = isCustomComponent;
        }

        public void InsertChild(int index, DeclarativeNode child)
        {
            child.Parent?.Children.Remove(child);
            child.Parent = this;

            var owner = IsCustomComponent ? this : OwnerComponent;
            if (child.OwnerComponent != owner)
                child.setOwnerRecursive(owner);

            if (index >= 0 && index <= Children.Count)
                Children.Insert(index, child);
            else
                Children.Add(child);
        }

        public void RemoveChild(DeclarativeNode child)
        {
            if (Children.Remove(child))
                child.Parent = null;
        }

        private void setOwnerRecursive(DeclarativeNode? owner)
        {
            var previous = OwnerComponent;
            OwnerComponent = owner;

            // Descendants that inherited the previous owner (i.e. aren't inside a nested component) follow along.
            if (IsCustomComponent)
                return;

            foreach (var c in Children)
            {
                if (c.OwnerComponent == previous)
                    c.setOwnerRecursive(owner);
            }
        }

        /// <summary>
        /// DOM siblings that participate in layout (excluding nodes removed by skins or playing exit animations).
        /// </summary>
        public IEnumerable<DeclarativeNode> LayoutSiblings()
        {
            if (Parent == null)
                yield break;

            foreach (var c in Parent.Children)
            {
                if (!c.IsRemovedBySkin && !c.IsExiting)
                    yield return c;
            }
        }

        public void SetPseudoState(StylePseudoState flag, bool enabled)
        {
            var next = enabled ? (PseudoStates | flag) : (PseudoStates & ~flag);
            if (next == PseudoStates)
                return;

            PseudoStates = next;
            StateInvalidated?.Invoke(this, flag);
        }

        public string GetDisplayLabel()
        {
            string label = $"<{TagName}";
            if (!string.IsNullOrEmpty(PartName))
                label += $" part=\"{PartName}\"";

            if (Attributes.TryGetValue("variant", out string? variant) && !string.IsNullOrEmpty(variant))
                label += $" variant=\"{variant}\"";
            else if (Attributes.TryGetValue("state", out string? st) && !string.IsNullOrEmpty(st))
                label += $" state=\"{st}\"";

            label += ">";
            return label;
        }
    }
}
