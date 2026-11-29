// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using osu.Framework.Allocation;
using osu.Framework.Extensions.EnumExtensions;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.UserInterface;
using osu.Framework.Graphics.Visualisation;
using osu.Framework.Input.Events;
using osuTK;
using osuTK.Input;

namespace osu.Framework.Graphics.Declarative.Primitives
{
    /// <summary>
    /// Base linkage interface implemented by every declarative primitive drawable so
    /// <c>osu.Framework</c>'s built-in <c>DrawVisualiser</c> (<c>Ctrl+F1</c>) displays its DOM tag,
    /// part, skin status, and full DOM/CSS inspector tab.
    /// </summary>
    public interface IDeclarativeNodeHost : IHasDeclarativeDomInfo
    {
        DeclarativeNode? Node { get; set; }

        string? IHasDeclarativeDomInfo.DomDisplayLabel => DeclarativeDomInspectorHelper.FormatLabel(Node);

        IEnumerable<(string Section, IEnumerable<(string Key, string Value)> Entries)> IHasDeclarativeDomInfo.GetDomInspectorSections()
            => DeclarativeDomInspectorHelper.GetSections(Node);
    }

    /// <summary>
    /// Interface implemented by declarative primitive drawables that expose click/hover/drag events and CSS
    /// <c>:hover</c>/<c>:active</c> states. Implementations forward their input overrides to <see cref="DeclarativeInteraction"/>.
    /// </summary>
    public interface IDeclarativeDrawable : IDeclarativeNodeHost
    {
        Action? OnClickAction { get; set; }
        Action<bool>? OnHoverChanged { get; set; }
        Action<Vector2>? OnDragDelta { get; set; }
        Action? OnDragEnded { get; set; }

        /// <summary>
        /// Interaction bookkeeping owned by <see cref="DeclarativeInteraction"/>.
        /// </summary>
        DeclarativeInteractionState InteractionState { get; }
    }

    public sealed class DeclarativeInteractionState
    {
        public bool Hovered;
        public bool Pressed;
    }

    /// <summary>
    /// Shared input behaviour for all declarative primitives:
    /// <list type="bullet">
    /// <item><c>:hover</c> and <c>:active</c> propagate to every DOM ancestor (as in CSS), even when an inner interactive element handles the event.</item>
    /// <item>Elements only block input when they have handlers (<c>onclick</c>, <c>onhover</c>, <c>ondrag</c>).</item>
    /// <item><c>:disabled</c> elements swallow clicks and drags.</item>
    /// </list>
    /// </summary>
    public static class DeclarativeInteraction
    {
        public static bool IsInteractive(IDeclarativeDrawable d)
            => d.OnClickAction != null || d.OnHoverChanged != null || d.OnDragDelta != null || d.OnDragEnded != null;

        private static bool isDisabled(IDeclarativeDrawable d)
            => d.Node != null && d.Node.PseudoStates.HasFlagFast(StylePseudoState.Disabled);

        public static bool OnHover(IDeclarativeDrawable d)
        {
            if (!d.InteractionState.Hovered)
            {
                d.InteractionState.Hovered = true;
                d.Node?.AddHoverSource(true);
            }

            d.OnHoverChanged?.Invoke(true);
            return IsInteractive(d);
        }

        public static void OnHoverLost(IDeclarativeDrawable d)
        {
            if (d.InteractionState.Hovered)
            {
                d.InteractionState.Hovered = false;
                d.Node?.AddHoverSource(false);
            }

            d.OnHoverChanged?.Invoke(false);
        }

        public static bool OnMouseDown(IDeclarativeDrawable d, MouseDownEvent e)
        {
            if (!IsInteractive(d) || e.Button != MouseButton.Left || isDisabled(d))
                return false;

            if (!d.InteractionState.Pressed)
            {
                d.InteractionState.Pressed = true;
                d.Node?.AddActiveSource(true);
            }

            return true;
        }

        public static void OnMouseUp(IDeclarativeDrawable d)
        {
            if (d.InteractionState.Pressed)
            {
                d.InteractionState.Pressed = false;
                d.Node?.AddActiveSource(false);
            }
        }

        public static bool OnClick(IDeclarativeDrawable d)
        {
            if (d.OnClickAction == null)
                return false;

            if (!isDisabled(d))
                d.OnClickAction.Invoke();

            return true;
        }

        public static bool OnDragStart(IDeclarativeDrawable d) => (d.OnDragDelta != null || d.OnDragEnded != null) && !isDisabled(d);

        public static void OnDrag(IDeclarativeDrawable d, DragEvent e) => d.OnDragDelta?.Invoke(e.MousePosition - e.MouseDownPosition);

        public static void OnDragEnd(IDeclarativeDrawable d) => d.OnDragEnded?.Invoke();

        /// <summary>
        /// Releases any hover/press held by a drawable that is being removed (so ancestors don't keep a stale <c>:hover</c>).
        /// </summary>
        public static void Release(IDeclarativeDrawable d)
        {
            if (d.InteractionState.Hovered)
            {
                d.InteractionState.Hovered = false;
                d.Node?.AddHoverSource(false);
            }

            OnMouseUp(d);
        }

        public static void ClearHandlers(IDeclarativeDrawable d)
        {
            d.OnClickAction = null;
            d.OnHoverChanged = null;
            d.OnDragDelta = null;
            d.OnDragEnded = null;
        }
    }

    /// <summary>
    /// Implemented by containers that position their children themselves (flows), so CSS <c>transform: translate(...)</c>
    /// can be applied on top of their layout instead of being overwritten by it.
    /// </summary>
    public interface IDeclarativeChildTranslateHost
    {
        void SetChildTranslate(Drawable child, Vector2 translate);
    }

    /// <summary>
    /// Factory used by <c>DeclarativeRazorRenderer</c> to instantiate primitive drawables for declarative tags
    /// (<c>&lt;container&gt;</c>, <c>&lt;flow&gt;</c>, <c>&lt;box&gt;</c>, <c>&lt;span&gt;</c>, <c>&lt;scroll&gt;</c>, <c>&lt;input&gt;</c>, etc.).
    /// Games can subclass <see cref="DefaultDeclarativePrimitiveFactory"/> to supply themed/styled variants
    /// (e.g. custom scrollbars, custom text fonts, or GPU backdrop-blur providers).
    /// </summary>
    public interface IDeclarativePrimitiveFactory
    {
        DeclarativeContainer CreateContainer();
        DeclarativeFlow CreateFlow();
        DeclarativeGrid CreateGrid();
        DeclarativeGridRow CreateGridRow();
        Drawable CreateScroll();
        DeclarativeBox CreateBox();
        SpriteText CreateText();
        DeclarativeSprite CreateSprite();
        DeclarativeIcon CreateIcon();
        Drawable CreateInput();
        DeclarativeProceduralHost CreateProceduralHost();
    }

    public class DefaultDeclarativePrimitiveFactory : IDeclarativePrimitiveFactory
    {
        public static DefaultDeclarativePrimitiveFactory Instance { get; } = new();

        public virtual DeclarativeContainer CreateContainer() => new();
        public virtual DeclarativeFlow CreateFlow() => new();
        public virtual DeclarativeGrid CreateGrid() => new();
        public virtual DeclarativeGridRow CreateGridRow() => new();
        public virtual Drawable CreateScroll() => new DeclarativeScroll();
        public virtual DeclarativeBox CreateBox() => new();
        public virtual SpriteText CreateText() => new DeclarativeText();
        public virtual DeclarativeSprite CreateSprite() => new();
        public virtual DeclarativeIcon CreateIcon() => new();
        public virtual Drawable CreateInput() => new DeclarativeInput();
        public virtual DeclarativeProceduralHost CreateProceduralHost() => new();
    }

    /// <summary>
    /// Primitive for <c>&lt;container&gt;</c> and custom component <c>&lt;host&gt;</c> roots.
    /// </summary>
    public partial class DeclarativeContainer : Container, IDeclarativeDrawable
    {
        public DeclarativeNode? Node { get; set; }
        public Action? OnClickAction { get; set; }
        public Action<bool>? OnHoverChanged { get; set; }
        public Action<Vector2>? OnDragDelta { get; set; }
        public Action? OnDragEnded { get; set; }
        public DeclarativeInteractionState InteractionState { get; } = new();

        public bool Interactive => DeclarativeInteraction.IsInteractive(this);

        public override bool DragBlocksClick => false;

        protected override bool OnHover(HoverEvent e) => DeclarativeInteraction.OnHover(this);
        protected override void OnHoverLost(HoverLostEvent e) => DeclarativeInteraction.OnHoverLost(this);
        protected override bool OnMouseDown(MouseDownEvent e) => DeclarativeInteraction.OnMouseDown(this, e);
        protected override void OnMouseUp(MouseUpEvent e) => DeclarativeInteraction.OnMouseUp(this);
        protected override bool OnClick(ClickEvent e) => DeclarativeInteraction.OnClick(this);
        protected override bool OnDragStart(DragStartEvent e) => DeclarativeInteraction.OnDragStart(this);
        protected override void OnDrag(DragEvent e) => DeclarativeInteraction.OnDrag(this, e);
        protected override void OnDragEnd(DragEndEvent e) => DeclarativeInteraction.OnDragEnd(this);
    }

    /// <summary>
    /// Primitive for <c>&lt;flow&gt;</c> (<see cref="FillFlowContainer"/>). Supports CSS translations of its children on top of the flow layout.
    /// </summary>
    public partial class DeclarativeFlow : FillFlowContainer, IDeclarativeDrawable, IDeclarativeChildTranslateHost
    {
        public DeclarativeNode? Node { get; set; }
        public Action? OnClickAction { get; set; }
        public Action<bool>? OnHoverChanged { get; set; }
        public Action<Vector2>? OnDragDelta { get; set; }
        public Action? OnDragEnded { get; set; }
        public DeclarativeInteractionState InteractionState { get; } = new();

        public override bool DragBlocksClick => false;

        private readonly Dictionary<Drawable, Vector2> childTranslates = new();

        public void SetChildTranslate(Drawable child, Vector2 translate)
        {
            if (translate == Vector2.Zero)
            {
                if (childTranslates.Remove(child))
                    InvalidateLayout();
                return;
            }

            if (childTranslates.TryGetValue(child, out var existing) && existing == translate)
                return;

            childTranslates[child] = translate;
            InvalidateLayout();
        }

        protected override IEnumerable<Vector2> ComputeLayoutPositions()
        {
            var positions = base.ComputeLayoutPositions();
            return childTranslates.Count == 0 ? positions : applyTranslates(positions);
        }

        private IEnumerable<Vector2> applyTranslates(IEnumerable<Vector2> positions)
        {
            using var children = FlowingChildren.GetEnumerator();

            foreach (var pos in positions)
            {
                if (children.MoveNext() && childTranslates.TryGetValue(children.Current, out var offset))
                    yield return pos + offset;
                else
                    yield return pos;
            }
        }

        protected internal override bool RemoveInternal(Drawable drawable, bool disposeImmediately)
        {
            childTranslates.Remove(drawable);
            return base.RemoveInternal(drawable, disposeImmediately);
        }

        protected internal override void ClearInternal(bool disposeChildren = true)
        {
            childTranslates.Clear();
            base.ClearInternal(disposeChildren);
        }

        protected override bool OnHover(HoverEvent e) => DeclarativeInteraction.OnHover(this);
        protected override void OnHoverLost(HoverLostEvent e) => DeclarativeInteraction.OnHoverLost(this);
        protected override bool OnMouseDown(MouseDownEvent e) => DeclarativeInteraction.OnMouseDown(this, e);
        protected override void OnMouseUp(MouseUpEvent e) => DeclarativeInteraction.OnMouseUp(this);
        protected override bool OnClick(ClickEvent e) => DeclarativeInteraction.OnClick(this);
        protected override bool OnDragStart(DragStartEvent e) => DeclarativeInteraction.OnDragStart(this);
        protected override void OnDrag(DragEvent e) => DeclarativeInteraction.OnDrag(this, e);
        protected override void OnDragEnd(DragEndEvent e) => DeclarativeInteraction.OnDragEnd(this);
    }

    /// <summary>
    /// Primitive for <c>&lt;grid&gt;</c> (<see cref="GridContainer"/>) that accepts <see cref="DeclarativeGridRow"/> children.
    /// </summary>
    public partial class DeclarativeGrid : GridContainer, IDeclarativeNodeHost
    {
        public DeclarativeNode? Node { get; set; }

        private readonly List<DeclarativeGridRow> rows = new();

        public IReadOnlyList<DeclarativeGridRow> Rows => rows;

        public void InsertRow(int index, DeclarativeGridRow row)
        {
            if (index >= 0 && index <= rows.Count)
                rows.Insert(index, row);
            else
                rows.Add(row);

            row.CellsChanged = RebuildGridContent;
            RebuildGridContent();
        }

        public void RemoveRow(DeclarativeGridRow row)
        {
            if (rows.Remove(row))
            {
                row.CellsChanged = null;
                RebuildGridContent();
            }
        }

        /// <summary>
        /// Replaces the row list (in DOM order).
        /// </summary>
        public void SetRows(IReadOnlyList<DeclarativeGridRow> newRows)
        {
            bool same = newRows.Count == rows.Count;
            for (int i = 0; same && i < rows.Count; i++)
                same = rows[i] == newRows[i];

            if (same)
                return;

            foreach (var r in rows)
                r.CellsChanged = null;

            rows.Clear();
            rows.AddRange(newRows);

            foreach (var r in rows)
                r.CellsChanged = RebuildGridContent;

            RebuildGridContent();
        }

        public void RebuildGridContent()
        {
            if (rows.Count == 0)
            {
                Content = Array.Empty<Drawable[]>();
                return;
            }

            int maxCols = 0;
            for (int r = 0; r < rows.Count; r++)
                maxCols = Math.Max(maxCols, rows[r].Cells.Count);

            var grid = new Drawable[rows.Count][];
            for (int r = 0; r < rows.Count; r++)
            {
                grid[r] = new Drawable[maxCols];
                for (int c = 0; c < rows[r].Cells.Count; c++)
                    grid[r][c] = rows[r].Cells[c];
            }

            Content = grid;
        }
    }

    /// <summary>
    /// Logical container for <c>&lt;row&gt;</c> inside <see cref="DeclarativeGrid"/>. Its cells are placed in the grid, not in this drawable.
    /// </summary>
    public partial class DeclarativeGridRow : Container, IDeclarativeNodeHost
    {
        public DeclarativeNode? Node { get; set; }
        public List<Drawable> Cells { get; } = new();
        public Action? CellsChanged { get; set; }

        public void InsertCell(int index, Drawable cell)
        {
            if (index >= 0 && index <= Cells.Count)
                Cells.Insert(index, cell);
            else
                Cells.Add(cell);

            CellsChanged?.Invoke();
        }

        public void RemoveCell(Drawable cell)
        {
            if (Cells.Remove(cell))
                CellsChanged?.Invoke();
        }

        /// <summary>
        /// Replaces the cell list (in DOM order).
        /// </summary>
        public void SetCells(IReadOnlyList<Drawable> cells)
        {
            bool same = cells.Count == Cells.Count;
            for (int i = 0; same && i < Cells.Count; i++)
                same = Cells[i] == cells[i];

            if (same)
                return;

            Cells.Clear();
            Cells.AddRange(cells);
            CellsChanged?.Invoke();
        }
    }

    /// <summary>
    /// Default framework primitive for <c>&lt;scroll&gt;</c> (<see cref="BasicScrollContainer"/>).
    /// </summary>
    public partial class DeclarativeScroll : BasicScrollContainer, IDeclarativeNodeHost
    {
        public DeclarativeNode? Node { get; set; }

        public DeclarativeScroll()
            : base(Direction.Vertical)
        {
        }
    }

    /// <summary>
    /// Primitive for <c>&lt;box&gt;</c>. Behaves as a plain <see cref="Box"/> fill by default, and lazily attaches a backdrop
    /// drawable via <see cref="BackdropFactory"/> whenever CSS sets <c>backdrop-filter: blur(N)</c> (disposing it again for <c>none</c>).
    /// Children (if any) are drawn above the fill.
    /// </summary>
    public partial class DeclarativeBox : Container, IDeclarativeDrawable
    {
        private const float tint_depth = 1e9f;
        private const float backdrop_depth = 2e9f;

        public DeclarativeNode? Node { get; set; }
        public Action? OnClickAction { get; set; }
        public Action<bool>? OnHoverChanged { get; set; }
        public Action<Vector2>? OnDragDelta { get; set; }
        public Action? OnDragEnded { get; set; }
        public DeclarativeInteractionState InteractionState { get; } = new();

        public override bool DragBlocksClick => false;

        /// <summary>
        /// Optional factory <c>(blurSigma, frameBufferScale) =&gt; Drawable</c> invoked lazily when CSS sets
        /// <c>backdrop-filter: blur(...)</c>.
        /// </summary>
        public Func<float, float, Drawable>? BackdropFactory { get; set; }

        private readonly Box tintBox;
        private Drawable? backdropDrawable;
        private float activeBlurSigma;
        private float activeGlassScale = 0.2f;

        public DeclarativeBox()
        {
            AddInternal(tintBox = new Box
            {
                RelativeSizeAxes = Axes.Both,
                Depth = tint_depth,
            });
        }

        public ColourInfo TintColour => tintBox.Colour;

        public void SetTintColour(ColourInfo colour)
        {
            tintBox.Colour = colour;
        }

        public void FadeTintColour(ColourInfo colour, double duration, Easing easing, double delay = 0)
        {
            tintBox.Delay(delay).FadeColour(colour, duration, easing);
        }

        public void FlashTint(osuTK.Graphics.Color4 flashColour, double duration, Easing easing = Easing.OutQuint)
        {
            tintBox.FlashColour(flashColour, duration, easing);
        }

        public void SetBackdropFilter(float blurSigma, float frameBufferScale = 0.2f)
        {
            if (MathF.Abs(blurSigma - activeBlurSigma) < 0.01f && MathF.Abs(frameBufferScale - activeGlassScale) < 0.01f)
                return;

            activeBlurSigma = blurSigma;
            activeGlassScale = frameBufferScale;

            if (backdropDrawable != null)
            {
                RemoveInternal(backdropDrawable, true);
                backdropDrawable = null;
            }

            if (blurSigma > 0.01f && BackdropFactory != null)
            {
                backdropDrawable = BackdropFactory(blurSigma, frameBufferScale);
                backdropDrawable.Depth = backdrop_depth;
                AddInternal(backdropDrawable);
            }
        }

        protected override bool OnHover(HoverEvent e) => DeclarativeInteraction.OnHover(this);
        protected override void OnHoverLost(HoverLostEvent e) => DeclarativeInteraction.OnHoverLost(this);
        protected override bool OnMouseDown(MouseDownEvent e) => DeclarativeInteraction.OnMouseDown(this, e);
        protected override void OnMouseUp(MouseUpEvent e) => DeclarativeInteraction.OnMouseUp(this);
        protected override bool OnClick(ClickEvent e) => DeclarativeInteraction.OnClick(this);
        protected override bool OnDragStart(DragStartEvent e) => DeclarativeInteraction.OnDragStart(this);
        protected override void OnDrag(DragEvent e) => DeclarativeInteraction.OnDrag(this, e);
        protected override void OnDragEnd(DragEndEvent e) => DeclarativeInteraction.OnDragEnd(this);
    }

    /// <summary>
    /// Default framework primitive for <c>&lt;span&gt;</c> / <c>&lt;label&gt;</c> / <c>&lt;text&gt;</c> (<see cref="SpriteText"/>).
    /// </summary>
    public partial class DeclarativeText : SpriteText, IDeclarativeDrawable
    {
        public DeclarativeNode? Node { get; set; }
        public Action? OnClickAction { get; set; }
        public Action<bool>? OnHoverChanged { get; set; }
        public Action<Vector2>? OnDragDelta { get; set; }
        public Action? OnDragEnded { get; set; }
        public DeclarativeInteractionState InteractionState { get; } = new();

        public DeclarativeText()
        {
            Font = FrameworkFont.Regular.With(size: 16);
        }

        public override bool DragBlocksClick => false;

        protected override bool OnHover(HoverEvent e) => DeclarativeInteraction.OnHover(this);
        protected override void OnHoverLost(HoverLostEvent e) => DeclarativeInteraction.OnHoverLost(this);
        protected override bool OnMouseDown(MouseDownEvent e) => DeclarativeInteraction.OnMouseDown(this, e);
        protected override void OnMouseUp(MouseUpEvent e) => DeclarativeInteraction.OnMouseUp(this);
        protected override bool OnClick(ClickEvent e) => DeclarativeInteraction.OnClick(this);
        protected override bool OnDragStart(DragStartEvent e) => DeclarativeInteraction.OnDragStart(this);
        protected override void OnDrag(DragEvent e) => DeclarativeInteraction.OnDrag(this, e);
        protected override void OnDragEnd(DragEndEvent e) => DeclarativeInteraction.OnDragEnd(this);
    }

    /// <summary>
    /// Primitive for <c>&lt;sprite&gt;</c> (<see cref="Sprite"/>) that resolves textures by resource path.
    /// </summary>
    public partial class DeclarativeSprite : Sprite, IDeclarativeDrawable
    {
        public DeclarativeNode? Node { get; set; }
        public Action? OnClickAction { get; set; }
        public Action<bool>? OnHoverChanged { get; set; }
        public Action<Vector2>? OnDragDelta { get; set; }
        public Action? OnDragEnded { get; set; }
        public DeclarativeInteractionState InteractionState { get; } = new();

        [Resolved(CanBeNull = true)]
        private TextureStore? textures { get; set; }

        private string? pendingSource;

        public string? Source
        {
            get => pendingSource;
            set
            {
                if (string.Equals(pendingSource, value, StringComparison.Ordinal))
                    return;

                pendingSource = value;
                applyTexture();
            }
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();
            applyTexture();
        }

        private void applyTexture()
        {
            if (string.IsNullOrEmpty(pendingSource))
            {
                Texture = null;
                return;
            }

            if (textures == null)
                return;

            Texture = textures.Get(pendingSource);
        }

        public override bool DragBlocksClick => false;

        protected override bool OnHover(HoverEvent e) => DeclarativeInteraction.OnHover(this);
        protected override void OnHoverLost(HoverLostEvent e) => DeclarativeInteraction.OnHoverLost(this);
        protected override bool OnMouseDown(MouseDownEvent e) => DeclarativeInteraction.OnMouseDown(this, e);
        protected override void OnMouseUp(MouseUpEvent e) => DeclarativeInteraction.OnMouseUp(this);
        protected override bool OnClick(ClickEvent e) => DeclarativeInteraction.OnClick(this);
        protected override bool OnDragStart(DragStartEvent e) => DeclarativeInteraction.OnDragStart(this);
        protected override void OnDrag(DragEvent e) => DeclarativeInteraction.OnDrag(this, e);
        protected override void OnDragEnd(DragEndEvent e) => DeclarativeInteraction.OnDragEnd(this);
    }

    /// <summary>
    /// Primitive for <c>&lt;icon&gt;</c> (<see cref="SpriteIcon"/>).
    /// </summary>
    public partial class DeclarativeIcon : SpriteIcon, IDeclarativeDrawable
    {
        public DeclarativeNode? Node { get; set; }
        public Action? OnClickAction { get; set; }
        public Action<bool>? OnHoverChanged { get; set; }
        public Action<Vector2>? OnDragDelta { get; set; }
        public Action? OnDragEnded { get; set; }
        public DeclarativeInteractionState InteractionState { get; } = new();

        public DeclarativeIcon()
        {
            Size = new Vector2(24);
        }

        public override bool DragBlocksClick => false;

        protected override bool OnHover(HoverEvent e) => DeclarativeInteraction.OnHover(this);
        protected override void OnHoverLost(HoverLostEvent e) => DeclarativeInteraction.OnHoverLost(this);
        protected override bool OnMouseDown(MouseDownEvent e) => DeclarativeInteraction.OnMouseDown(this, e);
        protected override void OnMouseUp(MouseUpEvent e) => DeclarativeInteraction.OnMouseUp(this);
        protected override bool OnClick(ClickEvent e) => DeclarativeInteraction.OnClick(this);
        protected override bool OnDragStart(DragStartEvent e) => DeclarativeInteraction.OnDragStart(this);
        protected override void OnDrag(DragEvent e) => DeclarativeInteraction.OnDrag(this, e);
        protected override void OnDragEnd(DragEndEvent e) => DeclarativeInteraction.OnDragEnd(this);
    }

    /// <summary>
    /// Default framework primitive for <c>&lt;input&gt;</c> (<see cref="BasicTextBox"/>).
    /// </summary>
    public partial class DeclarativeInput : BasicTextBox, IDeclarativeNodeHost
    {
        public DeclarativeNode? Node { get; set; }
    }

    /// <summary>
    /// Primitive for <c>&lt;procedural&gt;</c> — mounts any native <see cref="osu.Framework.Graphics.Drawable"/>
    /// directly inside a Razor component tree. The hosted drawable is detached (not disposed) when replaced, and disposed
    /// together with the host — components should create hosted drawables per component instance.
    /// </summary>
    public partial class DeclarativeProceduralHost : Container, IDeclarativeNodeHost
    {
        public DeclarativeNode? Node { get; set; }

        private Drawable? hostedDrawable;

        public Drawable? HostedDrawable
        {
            get => hostedDrawable;
            set
            {
                if (ReferenceEquals(hostedDrawable, value))
                    return;

                Clear(disposeChildren: false);
                hostedDrawable = value;

                if (hostedDrawable == null)
                    return;

                if (hostedDrawable.IsDisposed)
                {
                    osu.Framework.Logging.Logger.Log($"[DeclarativeUI] <procedural> was given a disposed {hostedDrawable.GetType().Name}; create hosted drawables per component instance.");
                    hostedDrawable = null;
                    return;
                }

                // A drawable can only have one parent; detach it from wherever it was (e.g. a previous host during remounts).
                if (hostedDrawable.Parent is Container<Drawable> previousParent)
                    previousParent.Remove(hostedDrawable, false);

                Add(hostedDrawable);
            }
        }
    }

    /// <summary>
    /// Mirrors DOM order (plus CSS <c>order</c> / <c>z-index</c>) onto drawables: flow layout positions, draw depth, and grid rows/cells.
    /// </summary>
    public static class DeclarativeChildOrder
    {
        /// <summary>
        /// Spacing between DOM positions so CSS <c>order</c> / <c>z-index</c> dominate DOM order.
        /// </summary>
        private const float order_stride = 100_000f;

        public static void Sync(DeclarativeNode parent)
        {
            var parentDrawable = parent.Drawable;
            if (parentDrawable.IsDisposed)
                return;

            if (parentDrawable is DeclarativeGrid grid)
            {
                var rows = new List<DeclarativeGridRow>();
                foreach (var child in parent.Children)
                {
                    if (!child.IsRemovedBySkin && child.Drawable is DeclarativeGridRow row && !row.IsDisposed)
                        rows.Add(row);
                }

                grid.SetRows(rows);
                return;
            }

            if (parentDrawable is DeclarativeGridRow gridRow)
            {
                var cells = new List<Drawable>();
                foreach (var child in parent.Children)
                {
                    if (!child.IsRemovedBySkin && !child.Drawable.IsDisposed)
                        cells.Add(child.Drawable);
                }

                gridRow.SetCells(cells);
                return;
            }

            if (parentDrawable is not Container<Drawable> container)
                return;

            var flow = parentDrawable as FlowContainer<Drawable>;
            int index = 0;

            foreach (var child in parent.Children)
            {
                if (child.IsRemovedBySkin)
                    continue;

                var d = child.Drawable;
                int i = index++;

                // Drawable.Parent isn't assigned until load, so membership can't be checked through the child;
                // the container APIs below throw for non-children (e.g. drawables detached by a skin patch).
                if (d.IsDisposed)
                    continue;

                try
                {
                    if (flow != null)
                    {
                        float layoutPosition = child.CssOrder * order_stride + i;
                        if (flow.GetLayoutPosition(d) != layoutPosition)
                            flow.SetLayoutPosition(d, layoutPosition);
                    }

                    // Later siblings draw on top (lower depth) unless the parent reverses draw order; z-index overrides DOM order.
                    float depth = -(child.CssZIndex * order_stride + (parent.ReverseChildDrawOrder ? -i : i));
                    if (d.Depth != depth)
                        container.ChangeChildDepth(d, depth);
                }
                catch (InvalidOperationException)
                {
                    // Not a child of this container (e.g. detached by a skin patch); nothing to order.
                }
            }
        }
    }
}
