// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#pragma warning disable BL0006 // RenderTree types are intentionally used to build a native osu.Framework renderer.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.Logging.Abstractions;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Declarative.Css;
using osu.Framework.Graphics.Declarative.Primitives;
using osu.Framework.Graphics.Declarative.Skins;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.UserInterface;
using osu.Framework.Logging;
using osu.Framework.Threading;
using osuTK;

namespace osu.Framework.Graphics.Declarative.Razor
{
    /// <summary>
    /// <see cref="Dispatcher"/> that marshals Razor component work onto <see cref="osu.Framework"/>'s Update thread <see cref="Scheduler"/>.
    /// </summary>
    /// <remarks>
    /// Once disposed, access checks pass (so the renderer can be torn down from osu's asynchronous disposal thread),
    /// but no further work is executed.
    /// </remarks>
    public sealed class FrameworkGameDispatcher : Dispatcher
    {
        private readonly Scheduler scheduler;
        private readonly Func<bool> isOnUpdateThread;
        private volatile bool isDisposed;

        public FrameworkGameDispatcher(Scheduler scheduler, Func<bool> isOnUpdateThread)
        {
            this.scheduler = scheduler;
            this.isOnUpdateThread = isOnUpdateThread;
        }

        public bool IsDisposed => isDisposed;

        public void MarkDisposed() => isDisposed = true;

        public override bool CheckAccess() => isDisposed || isOnUpdateThread();

        public override Task InvokeAsync(Action workItem)
        {
            if (isDisposed) return Task.CompletedTask;

            if (isOnUpdateThread())
            {
                workItem();
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.Add(() =>
            {
                if (isDisposed)
                {
                    tcs.TrySetCanceled();
                    return;
                }

                try
                {
                    workItem();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return tcs.Task;
        }

        public override Task InvokeAsync(Func<Task> workItem)
        {
            if (isDisposed) return Task.CompletedTask;

            if (isOnUpdateThread())
                return workItem();

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.Add(() =>
            {
                if (isDisposed)
                {
                    tcs.TrySetCanceled();
                    return;
                }

                Task inner;
                try
                {
                    inner = workItem();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                    return;
                }

                inner.ContinueWith(t =>
                {
                    if (t.IsFaulted) tcs.TrySetException(t.Exception!.InnerExceptions);
                    else if (t.IsCanceled) tcs.TrySetCanceled();
                    else tcs.TrySetResult();
                }, TaskScheduler.Default);
            });
            return tcs.Task;
        }

        public override Task<TResult> InvokeAsync<TResult>(Func<TResult> workItem)
        {
            if (isDisposed) return Task.FromCanceled<TResult>(new System.Threading.CancellationToken(true));

            if (isOnUpdateThread())
                return Task.FromResult(workItem());

            var tcs = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.Add(() =>
            {
                if (isDisposed)
                {
                    tcs.TrySetCanceled();
                    return;
                }

                try
                {
                    tcs.TrySetResult(workItem());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return tcs.Task;
        }

        public override Task<TResult> InvokeAsync<TResult>(Func<Task<TResult>> workItem)
        {
            if (isDisposed) return Task.FromCanceled<TResult>(new System.Threading.CancellationToken(true));

            if (isOnUpdateThread())
                return workItem();

            var tcs = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.Add(() =>
            {
                if (isDisposed)
                {
                    tcs.TrySetCanceled();
                    return;
                }

                Task<TResult> inner;
                try
                {
                    inner = workItem();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                    return;
                }

                inner.ContinueWith(t =>
                {
                    if (t.IsFaulted) tcs.TrySetException(t.Exception!.InnerExceptions);
                    else if (t.IsCanceled) tcs.TrySetCanceled();
                    else tcs.TrySetResult(t.GetAwaiter().GetResult());
                }, TaskScheduler.Default);
            });
            return tcs.Task;
        }
    }

    /// <summary>
    /// Native <see cref="Renderer"/> that compiles standard <c>.razor</c> components directly into
    /// <see cref="osu.Framework.Graphics.Drawable"/> trees and <see cref="DeclarativeNode"/> DOM metadata,
    /// styled live by <see cref="CssEngine"/>.
    /// </summary>
    /// <remarks>
    /// Razor edits address children by <em>frame</em> sibling index (text, markup, elements and components all count; regions are
    /// flattened). The renderer therefore keeps a logical child list per element that mirrors Razor's frames one-to-one
    /// (<see cref="LogicalChild"/>); each entry maps to zero or more DOM nodes. DOM order is then mirrored onto drawables
    /// (flow layout positions, depth, grid cells) by <see cref="DeclarativeChildOrder"/>.
    /// </remarks>
    public sealed class DeclarativeRazorRenderer : Renderer
    {
        public override Dispatcher Dispatcher { get; }

        public DeclarativeNode RootNode { get; }
        public CssEngine CssEngine { get; }
        public IDeclarativePrimitiveFactory PrimitiveFactory { get; }
        public DeclarativeSkinRuntime? SkinRuntime { get; set; }

        public event Action? TreeChanged;
        public event Action<Exception>? RenderException;

        private enum LogicalKind
        {
            Element,
            Component,
            Text,
            Markup,
            Host,
        }

        private sealed class LogicalChild
        {
            public LogicalKind Kind;
            public readonly List<DeclarativeNode> Nodes = new();

            /// <summary>
            /// Attribute target: the element node, the component node, or (for <c>&lt;host&gt;</c>) the enclosing component node.
            /// </summary>
            public DeclarativeNode? Target;

            public RazorScope? ChildScope;
            public string Text = string.Empty;
        }

        private sealed class RazorScope
        {
            public readonly DeclarativeNode DomParent;
            public readonly RazorScope? ParentScope;
            public readonly LogicalChild? AliasEntry;
            public readonly bool IsComponentRoot;
            public readonly List<LogicalChild> Children = new();

            public RazorScope(DeclarativeNode domParent, bool isComponentRoot, RazorScope? parentScope = null, LogicalChild? aliasEntry = null)
            {
                DomParent = domParent;
                IsComponentRoot = isComponentRoot;
                ParentScope = parentScope;
                AliasEntry = aliasEntry;
            }
        }

        private sealed class NodeEvents
        {
            public Action? Click;
            public Action<bool>? Hover;
            public Action? Enter;
            public Action? Leave;
            public Action<Vector2>? Drag;
            public Action? DragEnd;

            public bool Any => Click != null || Hover != null || Enter != null || Leave != null || Drag != null || DragEnd != null;
        }

        private readonly Dictionary<int, DeclarativeNode> componentNodes = new();
        private readonly Dictionary<int, RazorScope> componentScopes = new();
        private readonly List<int> activeExtensionComponentIds = new();
        private readonly Dictionary<int, HashSet<int>> appliedPatches = new();
        private readonly Dictionary<int, List<DeclarativeNode>> anchoredSkinExtensions = new();
        private readonly Dictionary<int, HashSet<string>> passthroughAttributes = new();
        private readonly HashSet<string> warnedTags = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<DeclarativeNode> pendingRestyle = new();
        private readonly Scheduler scheduler;
        private int? activeRootComponentId;
        private bool restyleScheduled;
        private bool isDisposed;

        public DeclarativeRazorRenderer(
            IServiceProvider services,
            Scheduler scheduler,
            Func<bool> isOnUpdateThread,
            Container hostContainer,
            CssEngine cssEngine,
            IDeclarativePrimitiveFactory? primitiveFactory = null)
            : base(services, NullLoggerFactory.Instance)
        {
            this.scheduler = scheduler;
            CssEngine = cssEngine;
            PrimitiveFactory = primitiveFactory ?? DefaultDeclarativePrimitiveFactory.Instance;
            Dispatcher = new FrameworkGameDispatcher(scheduler, isOnUpdateThread);

            RootNode = new DeclarativeNode("root", hostContainer, isCustomComponent: false)
            {
                CssEngine = cssEngine,
            };
        }

        #region Mounting

        public Task MountRootComponentAsync(Type componentType, Dictionary<string, object?>? parameters = null)
        {
            return Dispatcher.InvokeAsync(async () =>
            {
                foreach (int extId in activeExtensionComponentIds.ToArray())
                {
                    if (componentNodes.TryGetValue(extId, out var extNode))
                        finalizeRemoval(extNode);
                    tryRemoveRootComponent(extId);
                }

                activeExtensionComponentIds.Clear();
                appliedPatches.Clear();
                anchoredSkinExtensions.Clear();

                if (activeRootComponentId.HasValue)
                {
                    int oldId = activeRootComponentId.Value;
                    activeRootComponentId = null;

                    if (componentNodes.TryGetValue(oldId, out var oldNode))
                        finalizeRemoval(oldNode);

                    tryRemoveRootComponent(oldId);
                }

                var component = InstantiateComponent(componentType);
                int componentId = AssignRootComponentId(component);
                activeRootComponentId = componentId;

                var compNode = createComponentNode(componentType, component, componentId);
                RootNode.InsertChild(0, compNode);
                attachDrawable(RootNode, compNode);

                var paramView = parameters != null
                    ? ParameterView.FromDictionary(parameters)
                    : ParameterView.Empty;

                await RenderRootComponentAsync(componentId, paramView);
                TreeChanged?.Invoke();
            });
        }

        private DeclarativeNode createComponentNode(Type componentType, IComponent instance, int componentId)
        {
            var container = PrimitiveFactory.CreateContainer();
            var node = new DeclarativeNode(componentType.Name, container, isCustomComponent: true)
            {
                ComponentInstance = instance,
                RazorComponentId = componentId,
                IsSkinOverride = SkinRuntime is { IsEnabled: true } && instance.GetType() != componentType,
            };

            container.Node = node;
            hookNodeInvalidation(node);

            componentNodes[componentId] = node;
            componentScopes[componentId] = new RazorScope(node, isComponentRoot: true);
            return node;
        }

        private void tryRemoveRootComponent(int componentId)
        {
            try
            {
                RemoveRootComponent(componentId);
            }
            catch (ArgumentException)
            {
                // Already removed.
            }
            catch (InvalidOperationException)
            {
                // Not a root component (or renderer disposing).
            }
        }

        protected override void HandleException(Exception exception)
        {
            Logger.Error(exception, "[DeclarativeUI] Unhandled Razor render exception");
            RenderException?.Invoke(exception);
        }

        #endregion

        #region Render batches

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)
        {
            var updated = renderBatch.UpdatedComponents;
            var referenceFrames = renderBatch.ReferenceFrames;
            var dirty = new HashSet<DeclarativeNode>();

            for (int i = 0; i < updated.Count; i++)
            {
                ref readonly var diff = ref updated.Array[i];
                if (!componentNodes.TryGetValue(diff.ComponentId, out var compNode) || !componentScopes.TryGetValue(diff.ComponentId, out var scope))
                    continue;

                applyEdits(scope, diff, referenceFrames.Array, diff.ComponentId);
                syncComponentTagAttributes(diff.ComponentId);
                dirty.Add(compNode);
            }

            for (int i = 0; i < renderBatch.DisposedComponentIDs.Count; i++)
            {
                int disposedId = renderBatch.DisposedComponentIDs.Array[i];
                componentNodes.Remove(disposedId);
                componentScopes.Remove(disposedId);
                passthroughAttributes.Remove(disposedId);
            }

            foreach (var root in minimalRoots(dirty))
            {
                if (root.Drawable.IsDisposed)
                    continue;

                applySkinPatches(root);
                CssEngine.ApplySubtree(root, animate: true);
            }

            CssEngine.FlushChildOrder();
            TreeChanged?.Invoke();
            return Task.CompletedTask;
        }

        /// <summary>
        /// Drops nodes whose ancestor is also in the set (their subtree gets restyled anyway).
        /// </summary>
        private static List<DeclarativeNode> minimalRoots(HashSet<DeclarativeNode> nodes)
        {
            var result = new List<DeclarativeNode>();

            foreach (var n in nodes)
            {
                bool covered = false;
                for (var p = n.Parent; p != null; p = p.Parent)
                {
                    if (nodes.Contains(p))
                    {
                        covered = true;
                        break;
                    }
                }

                if (!covered)
                    result.Add(n);
            }

            return result;
        }

        private void applyEdits(RazorScope rootScope, in RenderTreeDiff diff, RenderTreeFrame[] frames, int componentId)
        {
            var stack = new Stack<RazorScope>();
            stack.Push(rootScope);

            List<(int From, int To)>? permutation = null;

            var edits = diff.Edits;
            for (int i = 0; i < edits.Count; i++)
            {
                ref readonly var edit = ref edits.Array![edits.Offset + i];
                var scope = stack.Peek();

                switch (edit.Type)
                {
                    case RenderTreeEditType.PrependFrame:
                        insertFrame(scope, edit.SiblingIndex, frames, edit.ReferenceFrameIndex, componentId);
                        break;

                    case RenderTreeEditType.RemoveFrame:
                        removeEntry(scope, edit.SiblingIndex);
                        break;

                    case RenderTreeEditType.SetAttribute:
                    {
                        ref readonly var frame = ref frames[edit.ReferenceFrameIndex];
                        if (entryAt(scope, edit.SiblingIndex)?.Target is { } target)
                            applyAttribute(target, frame.AttributeName, frame.AttributeValue, frame.AttributeEventHandlerId);
                        break;
                    }

                    case RenderTreeEditType.RemoveAttribute:
                        if (entryAt(scope, edit.SiblingIndex)?.Target is { } removeTarget && !string.IsNullOrEmpty(edit.RemovedAttributeName))
                            applyAttribute(removeTarget, edit.RemovedAttributeName, null, 0);
                        break;

                    case RenderTreeEditType.UpdateText:
                    {
                        ref readonly var frame = ref frames[edit.ReferenceFrameIndex];
                        if (entryAt(scope, edit.SiblingIndex) is { } entry)
                            updateText(scope, entry, frame.TextContent ?? string.Empty);
                        break;
                    }

                    case RenderTreeEditType.UpdateMarkup:
                    {
                        ref readonly var frame = ref frames[edit.ReferenceFrameIndex];
                        if (entryAt(scope, edit.SiblingIndex) is { } entry)
                            replaceMarkup(scope, entry, frame.MarkupContent ?? string.Empty);
                        break;
                    }

                    case RenderTreeEditType.StepIn:
                        stack.Push(entryAt(scope, edit.SiblingIndex)?.ChildScope ?? new RazorScope(scope.DomParent, false));
                        break;

                    case RenderTreeEditType.StepOut:
                        if (stack.Count > 1)
                            stack.Pop();
                        break;

                    case RenderTreeEditType.PermutationListEntry:
                        (permutation ??= new List<(int, int)>()).Add((edit.SiblingIndex, edit.MoveToSiblingIndex));
                        break;

                    case RenderTreeEditType.PermutationListEnd:
                        if (permutation != null)
                        {
                            applyPermutation(scope, permutation);
                            permutation = null;
                        }

                        break;
                }
            }
        }

        private static LogicalChild? entryAt(RazorScope scope, int index)
            => index >= 0 && index < scope.Children.Count ? scope.Children[index] : null;

        /// <summary>
        /// Applies a keyed-list permutation. All (from, to) pairs refer to positions before the permutation (Blazor semantics).
        /// </summary>
        private void applyPermutation(RazorScope scope, List<(int From, int To)> moves)
        {
            var snapshot = scope.Children.ToArray();

            foreach (var (from, to) in moves)
            {
                if (from < 0 || from >= snapshot.Length || to < 0 || to >= snapshot.Length)
                    return;
            }

            foreach (var (from, to) in moves)
                scope.Children[to] = snapshot[from];

            // Rebuild DOM order for the moved entries: re-insert every node of the scope in logical order.
            var parent = scope.DomParent;
            var ordered = new List<DeclarativeNode>();
            foreach (var entry in scope.Children)
                collectDomNodes(entry, ordered);

            if (ordered.Count == 0)
                return;

            // Positions currently occupied by this scope's nodes, in DOM order.
            var slots = new List<int>();
            for (int i = 0; i < parent.Children.Count; i++)
            {
                if (ordered.Contains(parent.Children[i]))
                    slots.Add(i);
            }

            for (int k = 0; k < slots.Count && k < ordered.Count; k++)
                parent.Children[slots[k]] = ordered[k];

            CssEngine.InvalidateChildOrder(parent);
        }

        private static void collectDomNodes(LogicalChild entry, List<DeclarativeNode> output)
        {
            if (entry.Kind == LogicalKind.Host && entry.ChildScope != null)
            {
                foreach (var c in entry.ChildScope.Children)
                    collectDomNodes(c, output);
                return;
            }

            foreach (var n in entry.Nodes)
            {
                if (n.Parent != null)
                    output.Add(n);
            }
        }

        #endregion

        #region Frame insertion

        private static int frameLength(in RenderTreeFrame frame) => frame.FrameType switch
        {
            RenderTreeFrameType.Element => frame.ElementSubtreeLength,
            RenderTreeFrameType.Component => frame.ComponentSubtreeLength,
            RenderTreeFrameType.Region => frame.RegionSubtreeLength,
            _ => 1,
        };

        /// <summary>
        /// Inserts the frame at <paramref name="frameIndex"/> as logical entries starting at <paramref name="index"/>.
        /// Returns the number of logical entries inserted (regions are flattened; captures insert none).
        /// </summary>
        private int insertFrame(RazorScope scope, int index, RenderTreeFrame[] frames, int frameIndex, int componentId)
        {
            ref readonly var frame = ref frames[frameIndex];
            index = Math.Clamp(index, 0, scope.Children.Count);

            switch (frame.FrameType)
            {
                case RenderTreeFrameType.Element:
                {
                    string tag = frame.ElementName;
                    int end = frameIndex + frame.ElementSubtreeLength;

                    // `<host>` at the top level of a component binds its attributes to the component node itself.
                    if (tag.Equals("host", StringComparison.OrdinalIgnoreCase) && scope.IsComponentRoot)
                    {
                        var compNode = scope.DomParent;
                        var hostEntry = new LogicalChild { Kind = LogicalKind.Host, Target = compNode };
                        hostEntry.ChildScope = new RazorScope(compNode, false, scope, hostEntry);
                        scope.Children.Insert(index, hostEntry);
                        compNode.IsHostBound = true;

                        insertElementBody(compNode, hostEntry.ChildScope, frames, frameIndex + 1, end, componentId);
                        return 1;
                    }

                    if (tag.Equals("host", StringComparison.OrdinalIgnoreCase))
                        warnOnce("host-nested", "<host> must be the top-level element of a component; treating it as <container>");

                    var node = createElementNode(tag, componentId);
                    var entry = new LogicalChild { Kind = LogicalKind.Element, Target = node };
                    entry.Nodes.Add(node);
                    entry.ChildScope = new RazorScope(node, false);
                    scope.Children.Insert(index, entry);
                    attachEntryNodes(scope, index, entry);

                    insertElementBody(node, entry.ChildScope, frames, frameIndex + 1, end, componentId);
                    return 1;
                }

                case RenderTreeFrameType.Component:
                {
                    var compNode = createComponentNode(frame.ComponentType, frame.Component, frame.ComponentId);
                    compNode.CreatedByComponentId = componentId;

                    var entry = new LogicalChild { Kind = LogicalKind.Component, Target = compNode };
                    entry.Nodes.Add(compNode);
                    scope.Children.Insert(index, entry);
                    attachEntryNodes(scope, index, entry);

                    applyComponentTagAttributes(compNode, frames, frameIndex);
                    return 1;
                }

                case RenderTreeFrameType.Text:
                {
                    var entry = new LogicalChild { Kind = LogicalKind.Text, Text = frame.TextContent ?? string.Empty };
                    scope.Children.Insert(index, entry);

                    if (scope.DomParent.Drawable is SpriteText)
                        recomputeText(scope);
                    else if (!string.IsNullOrWhiteSpace(entry.Text))
                    {
                        entry.Nodes.Add(createTextNode(entry.Text));
                        attachEntryNodes(scope, index, entry);
                    }

                    return 1;
                }

                case RenderTreeFrameType.Markup:
                {
                    var entry = new LogicalChild { Kind = LogicalKind.Markup };
                    scope.Children.Insert(index, entry);
                    fillMarkupEntry(scope, index, entry, frame.MarkupContent ?? string.Empty);
                    return 1;
                }

                case RenderTreeFrameType.Region:
                {
                    int end = frameIndex + frame.RegionSubtreeLength;
                    int inserted = 0;
                    int cursor = frameIndex + 1;

                    while (cursor < end)
                    {
                        inserted += insertFrame(scope, index + inserted, frames, cursor, componentId);
                        cursor += frameLength(frames[cursor]);
                    }

                    return inserted;
                }

                default:
                    // Attributes, element/component reference captures, named events, render modes: no siblings.
                    return 0;
            }
        }

        private void insertElementBody(DeclarativeNode node, RazorScope childScope, RenderTreeFrame[] frames, int start, int end, int componentId)
        {
            int cursor = start;

            while (cursor < end)
            {
                ref readonly var f = ref frames[cursor];

                if (f.FrameType == RenderTreeFrameType.Attribute)
                {
                    applyAttribute(node, f.AttributeName, f.AttributeValue, f.AttributeEventHandlerId);
                    cursor++;
                    continue;
                }

                insertFrame(childScope, childScope.Children.Count, frames, cursor, componentId);
                cursor += frameLength(f);
            }
        }

        private void fillMarkupEntry(RazorScope scope, int index, LogicalChild entry, string markup)
        {
            var warnings = new List<string>();
            var parsed = HtmlFragmentParser.Parse(markup, warnings);
            foreach (string w in warnings)
                warnOnce("markup:" + w, $"static markup: {w}");

            if (scope.DomParent.Drawable is SpriteText)
            {
                entry.Text = HtmlFragmentParser.GetText(parsed);
                recomputeText(scope);
                return;
            }

            foreach (var htmlNode in parsed)
            {
                var n = createStaticNode(htmlNode);
                if (n != null)
                    entry.Nodes.Add(n);
            }

            attachEntryNodes(scope, index, entry);
        }

        private void replaceMarkup(RazorScope scope, LogicalChild entry, string markup)
        {
            foreach (var n in entry.Nodes)
                beginRemoval(n, allowExitAnimation: false);

            entry.Nodes.Clear();
            entry.Text = string.Empty;
            fillMarkupEntry(scope, scope.Children.IndexOf(entry), entry, markup);
        }

        private void updateText(RazorScope scope, LogicalChild entry, string text)
        {
            entry.Text = text;

            if (scope.DomParent.Drawable is SpriteText)
            {
                recomputeText(scope);
                return;
            }

            if (entry.Nodes.Count > 0)
            {
                var textNode = entry.Nodes[0];
                textNode.TextContent = text;
                if (textNode.Drawable is SpriteText st)
                    st.Text = text;
            }
            else if (!string.IsNullOrWhiteSpace(text))
            {
                entry.Nodes.Add(createTextNode(text));
                attachEntryNodes(scope, scope.Children.IndexOf(entry), entry);
            }
        }

        /// <summary>
        /// A text primitive's content is the concatenation of all its text/markup children (<c>&lt;span&gt;Score: @score&lt;/span&gt;</c>).
        /// </summary>
        private static void recomputeText(RazorScope scope)
        {
            var parts = new System.Text.StringBuilder();
            foreach (var c in scope.Children)
            {
                if (c.Kind is LogicalKind.Text or LogicalKind.Markup)
                    parts.Append(c.Text);
            }

            string text = parts.ToString();
            scope.DomParent.TextContent = text;
            if (scope.DomParent.Drawable is SpriteText st)
                st.Text = text;
        }

        private DeclarativeNode createElementNode(string tag, int? componentId)
        {
            var drawable = createPrimitiveDrawable(tag);
            var node = new DeclarativeNode(tag, drawable, isCustomComponent: false)
            {
                CreatedByComponentId = componentId,
            };

            if (drawable is IDeclarativeNodeHost nodeHost)
                nodeHost.Node = node;

            hookNodeInvalidation(node);
            return node;
        }

        private DeclarativeNode createTextNode(string content)
        {
            var textDrawable = PrimitiveFactory.CreateText();
            textDrawable.Text = content;
            var textNode = new DeclarativeNode("#text", textDrawable, isCustomComponent: false)
            {
                TextContent = content,
            };

            if (textDrawable is IDeclarativeNodeHost textHost)
                textHost.Node = textNode;

            return textNode;
        }

        /// <summary>
        /// Builds a detached node subtree from parsed static markup.
        /// </summary>
        private DeclarativeNode? createStaticNode(HtmlFragmentParser.HtmlNode htmlNode)
        {
            if (htmlNode is HtmlFragmentParser.HtmlText text)
                return string.IsNullOrWhiteSpace(text.Text) ? null : createTextNode(text.Text);

            var el = (HtmlFragmentParser.HtmlElement)htmlNode;
            var node = createElementNode(el.Tag, null);

            foreach (var (name, value) in el.Attributes)
                applyAttribute(node, name, value, 0);

            if (node.Drawable is SpriteText st)
            {
                string content = HtmlFragmentParser.GetText(el.Children);
                node.TextContent = content;
                st.Text = content;
                return node;
            }

            foreach (var child in el.Children)
            {
                var c = createStaticNode(child);
                if (c == null) continue;

                node.InsertChild(node.Children.Count, c);
                attachDrawable(node, c);
            }

            return node;
        }

        #endregion

        #region DOM placement

        /// <summary>
        /// Inserts an entry's nodes into the DOM at the position matching its logical index.
        /// </summary>
        private void attachEntryNodes(RazorScope scope, int entryIndex, LogicalChild entry)
        {
            if (entry.Nodes.Count == 0)
                return;

            var parent = scope.DomParent;
            int domIndex = domIndexFor(scope, entryIndex);

            foreach (var node in entry.Nodes)
            {
                parent.InsertChild(domIndex++, node);
                attachDrawable(parent, node);
            }
        }

        private static DeclarativeNode? firstDomNode(LogicalChild entry, DeclarativeNode parent)
        {
            if (entry.Kind == LogicalKind.Host)
            {
                if (entry.ChildScope == null) return null;

                foreach (var c in entry.ChildScope.Children)
                {
                    if (firstDomNode(c, parent) is { } n)
                        return n;
                }

                return null;
            }

            foreach (var n in entry.Nodes)
            {
                if (n.Parent == parent)
                    return n;
            }

            return null;
        }

        private static int domIndexFor(RazorScope scope, int entryIndex)
        {
            var parent = scope.DomParent;
            var s = scope;
            int idx = entryIndex;

            while (true)
            {
                for (int k = idx + 1; k < s.Children.Count; k++)
                {
                    if (firstDomNode(s.Children[k], parent) is { } next)
                    {
                        int j = parent.Children.IndexOf(next);
                        // Keep skin "outside-before" extensions directly in front of their anchor.
                        while (j > 0 && parent.Children[j - 1].SkinExtensionOrigin == "outside-before")
                            j--;
                        return j;
                    }
                }

                if (s.AliasEntry != null && s.ParentScope != null)
                {
                    idx = s.ParentScope.Children.IndexOf(s.AliasEntry);
                    s = s.ParentScope;
                    continue;
                }

                break;
            }

            // Append, but stay in front of skin "inside-after" extensions.
            int pos = parent.Children.Count;
            while (pos > 0 && parent.Children[pos - 1].SkinExtensionOrigin == "inside-after")
                pos--;
            return pos;
        }

        private void attachDrawable(DeclarativeNode parent, DeclarativeNode child)
        {
            var pd = parent.Drawable;

            if (pd is DeclarativeGrid)
            {
                if (child.Drawable is not DeclarativeGridRow)
                    warnOnce("grid-child", "<grid> children must be <row> elements");
            }
            else if (pd is DeclarativeGridRow)
            {
                // Cells are placed by DeclarativeChildOrder.
            }
            else if (pd is DeclarativeProceduralHost)
                warnOnce("procedural-child", "<procedural> cannot have markup children");
            else if (pd is Container<Drawable> container)
                container.Add(child.Drawable);
            else
                warnOnce("leaf-child:" + parent.TagName, $"<{parent.TagName}> cannot contain child elements; <{child.TagName}> was not displayed");

            CssEngine.InvalidateChildOrder(parent);
        }

        #endregion

        #region Removal

        private void removeEntry(RazorScope scope, int index)
        {
            if (entryAt(scope, index) is not { } entry)
                return;

            scope.Children.RemoveAt(index);

            switch (entry.Kind)
            {
                case LogicalKind.Host:
                    if (entry.ChildScope != null)
                    {
                        for (int i = entry.ChildScope.Children.Count - 1; i >= 0; i--)
                            removeEntry(entry.ChildScope, i);
                    }

                    scope.DomParent.IsHostBound = false;
                    break;

                case LogicalKind.Text:
                case LogicalKind.Markup:
                    if (scope.DomParent.Drawable is SpriteText)
                        recomputeText(scope);
                    else
                    {
                        foreach (var n in entry.Nodes)
                            beginRemoval(n, allowExitAnimation: false);
                    }

                    break;

                default:
                    foreach (var n in entry.Nodes)
                        beginRemoval(n, allowExitAnimation: true);
                    break;
            }
        }

        /// <summary>
        /// Starts removing a node. With an exit animation, the node stays in the DOM (with <c>:exiting</c> and its ancestors
        /// intact, so selectors like <c>MainMenuView::part(bar):exiting</c> match) until its transitions finish.
        /// </summary>
        private void beginRemoval(DeclarativeNode node, bool allowExitAnimation)
        {
            if (node.IsExiting)
                return;

            cleanupAnchoredSkinExtensions(node);

            if (allowExitAnimation && node.Parent != null && !node.Drawable.IsDisposed && !node.IsRemovedBySkin)
            {
                node.IsExiting = true;
                node.PseudoStates |= StylePseudoState.Exiting;
                CssEngine.ApplySubtree(node, animate: true);

                double remaining = CssEngine.GetRemainingAnimationMs(node);
                if (remaining > 0)
                {
                    scheduler.AddDelayed(() => finalizeRemoval(node), remaining + 16);
                    return;
                }
            }

            finalizeRemoval(node);
        }

        private void finalizeRemoval(DeclarativeNode node)
        {
            var parent = node.Parent;

            cleanupAnchoredSkinExtensions(node);
            releaseSubtree(node);
            CssEngine.Forget(node);

            parent?.RemoveChild(node);
            removeDrawableNow(node, parent);

            if (parent != null)
                CssEngine.InvalidateChildOrder(parent);
        }

        private void releaseSubtree(DeclarativeNode node)
        {
            if (node.Drawable is IDeclarativeDrawable dd)
                DeclarativeInteraction.Release(dd);

            appliedPatches.Remove(node.NodeId);
            pendingRestyle.Remove(node);

            if (node.RazorComponentId is int id && activeExtensionComponentIds.Remove(id))
            {
                componentNodes.Remove(id);
                componentScopes.Remove(id);
                scheduler.Add(() =>
                {
                    if (!isDisposed)
                        tryRemoveRootComponent(id);
                });
            }

            foreach (var c in node.Children)
                releaseSubtree(c);
        }

        private static void removeDrawableNow(DeclarativeNode node, DeclarativeNode? parent)
        {
            var drawable = node.Drawable;

            // Skin-removed descendants were detached from the scene graph; dispose them explicitly.
            disposeDetachedDescendants(node);

            if (parent?.Drawable is DeclarativeGrid grid && drawable is DeclarativeGridRow row)
                grid.RemoveRow(row);
            else if (parent?.Drawable is DeclarativeGridRow parentRow)
                parentRow.RemoveCell(drawable);

            if (drawable.Parent is Container<Drawable> container && !container.IsDisposed)
                container.Remove(drawable, disposeImmediately: true);
            else if (!drawable.IsDisposed)
                drawable.Dispose();
        }

        private static void disposeDetachedDescendants(DeclarativeNode node)
        {
            foreach (var c in node.Children)
            {
                if (c.IsRemovedBySkin && c.Drawable.Parent == null && !c.Drawable.IsDisposed)
                    c.Drawable.Dispose();
                else
                    disposeDetachedDescendants(c);
            }
        }

        #endregion

        #region Attributes

        /// <summary>
        /// Applies (or, with a null <paramref name="value"/>, removes) an attribute. Shared by Razor frames, Razor edits and static markup.
        /// </summary>
        private void applyAttribute(DeclarativeNode node, string name, object? value, ulong eventHandlerId)
        {
            string lower = name.ToLowerInvariant();

            // Values wrapped with DeclarativeValue.Of(...) (or any parameterless value-returning delegate) survive Blazor's
            // stringification of element attributes; unwrap them for everything except handler/capture attributes.
            if (value is Delegate getter && lower != "capture" && !isEventAttribute(lower)
                && getter.Method.ReturnType != typeof(void) && getter.Method.GetParameters().Length == 0)
            {
                value = getter.DynamicInvoke();
            }

            bool removing = value == null && eventHandlerId == 0;

            // 1. Events (`onclick="@((Action)fn)"` delegates or Razor `@onclick` EventCallbacks)
            if (isEventAttribute(lower))
            {
                applyEvent(node, lower, value, eventHandlerId);
                return;
            }

            switch (lower)
            {
                case "capture":
                    if (value is Action<Drawable> capture)
                        capture(node.Drawable);
                    return;

                case "part":
                    node.PartName = removing ? null : value?.ToString();
                    return;

                case "style":
                    node.InlineStyles.Clear();
                    if (value is string styleStr && !string.IsNullOrWhiteSpace(styleStr))
                    {
                        var decls = new List<CssDeclaration>();
                        CssParser.parseDeclarations(styleStr, decls);
                        foreach (var d in decls)
                            node.InlineStyles[d.Property] = d.Value;
                    }

                    return;

                case "class":
                    node.Classes.Clear();
                    if (value?.ToString() is { } cls)
                    {
                        foreach (string token in cls.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            node.Classes.Add(token);
                    }

                    return;

                case "disabled":
                    // HTML-style boolean attribute: maps to :disabled and stays matchable as [disabled].
                    setPlainAttribute(node, name, value);
                    node.SetPseudoState(StylePseudoState.Disabled, !removing && !isFalse(value));
                    return;
            }

            // 2. Explicit pseudo-states (`state:expanded="@bool"`). Blazor omits attributes whose value is `false`,
            //    so a true -> false change arrives as a RemoveAttribute edit (value == null here).
            if (lower.StartsWith("state:", StringComparison.Ordinal))
            {
                var flag = lower["state:".Length..] switch
                {
                    "hover" => StylePseudoState.Hover,
                    "active" => StylePseudoState.Active,
                    "focus" => StylePseudoState.Focus,
                    "disabled" => StylePseudoState.Disabled,
                    "selected" => StylePseudoState.Selected,
                    "checked" => StylePseudoState.Checked,
                    "expanded" => StylePseudoState.Expanded,
                    _ => StylePseudoState.None,
                };

                if (flag == StylePseudoState.None)
                    warnOnce("state:" + lower, $"unknown pseudo-state attribute '{name}'");
                else
                    node.SetPseudoState(flag, !removing && !isFalse(value));
                return;
            }

            // 3. Primitive-specific properties
            switch (node.Drawable)
            {
                case DeclarativeSprite sprite when lower is "src" or "texture":
                    sprite.Source = value?.ToString();
                    setPlainAttribute(node, "src", value);
                    return;

                case DeclarativeIcon icon when lower is "glyph" or "icon":
                    if (value is IconUsage usage)
                        icon.Icon = usage;
                    else if (removing)
                        icon.Icon = default;
                    else
                        warnOnce("glyph-type", "<icon glyph> received a string: Blazor stringifies element attribute objects; use glyph=\"@DeclarativeValue.Of(icon)\"");
                    return;

                case DeclarativeProceduralHost procHost when lower == "drawable":
                    if (value is Drawable hosted)
                        procHost.HostedDrawable = hosted;
                    else if (removing)
                        procHost.HostedDrawable = null;
                    else
                        warnOnce("drawable-type", "<procedural drawable> received a string: Blazor stringifies element attribute objects; use drawable=\"@DeclarativeValue.Of(myDrawable)\"");
                    return;

                case TextBox textBox when lower == "placeholder":
                    textBox.PlaceholderText = value?.ToString() ?? string.Empty;
                    setPlainAttribute(node, name, value);
                    return;
            }

            // 4. General DOM / component prop attribute (matched by CSS `[attr="val"]`)
            setPlainAttribute(node, name, value);
        }

        private static bool isFalse(object? value) => value is false || (value is string s && s.Equals("false", StringComparison.OrdinalIgnoreCase));

        private static void setPlainAttribute(DeclarativeNode node, string name, object? value)
        {
            if (value == null)
            {
                node.Attributes.Remove(name);
                return;
            }

            node.Attributes[name] = value is bool b ? (b ? "true" : "false") : value.ToString() ?? string.Empty;
        }

        private static bool isEventAttribute(string lower) => lower is "onclick" or "onhover" or "ondrag" or "ondragend"
            or "onmouseenter" or "onmouseover" or "onmouseleave" or "onmouseout";

        private void applyEvent(DeclarativeNode node, string lower, object? value, ulong handlerId)
        {
            var events = node.EventState as NodeEvents ?? new NodeEvents();
            node.EventState = events;

            Action? callback0 = handlerId != 0 ? makeEventInvoker(handlerId) : value as Action;

            switch (lower)
            {
                case "onclick":
                    events.Click = callback0;
                    break;

                case "onhover":
                    events.Hover = value as Action<bool>;
                    if (value != null && events.Hover == null)
                        warnOnce("onhover-type", "onhover expects an Action<bool>");
                    break;

                case "onmouseenter":
                case "onmouseover":
                    events.Enter = callback0;
                    break;

                case "onmouseleave":
                case "onmouseout":
                    events.Leave = callback0;
                    break;

                case "ondrag":
                    events.Drag = value as Action<Vector2>;
                    if (value != null && events.Drag == null)
                        warnOnce("ondrag-type", "ondrag expects an Action<Vector2>");
                    break;

                case "ondragend":
                    events.DragEnd = callback0;
                    break;
            }

            if (node.Drawable is IDeclarativeDrawable dd)
            {
                dd.OnClickAction = events.Click;
                dd.OnDragDelta = events.Drag;
                dd.OnDragEnded = events.DragEnd;

                if (events.Hover != null || events.Enter != null || events.Leave != null)
                {
                    dd.OnHoverChanged = hovered =>
                    {
                        events.Hover?.Invoke(hovered);
                        if (hovered) events.Enter?.Invoke();
                        else events.Leave?.Invoke();
                    };
                }
                else
                    dd.OnHoverChanged = null;
            }
            else if (events.Any)
                warnOnce("events:" + node.TagName, $"<{node.TagName}> does not support event handlers");
        }

        private Action makeEventInvoker(ulong handlerId) => () =>
        {
            if (isDisposed)
                return;

            Task task;
            try
            {
                task = DispatchEventAsync(handlerId, null, EventArgs.Empty);
            }
            catch (ArgumentException)
            {
                // Stale event handler id on an exiting/unmounting element.
                return;
            }

            if (task.IsCompleted)
            {
                if (task.IsFaulted)
                    HandleException(task.Exception!.GetBaseException());
                return;
            }

            task.ContinueWith(t =>
            {
                var ex = t.Exception?.GetBaseException();
                if (ex != null)
                    scheduler.Add(() => HandleException(ex));
            }, TaskContinuationOptions.OnlyOnFaulted);
        };

        private static readonly string[] passthrough_names = { "part", "style", "class" };

        /// <summary>
        /// Attributes written on a component's tag (<c>&lt;MenuButton part="x" style="--i: 2"&gt;</c>) apply to the component's node.
        /// The component must accept them (e.g. by deriving from <see cref="DeclarativeComponent"/>).
        /// </summary>
        private void applyComponentTagAttributes(DeclarativeNode compNode, RenderTreeFrame[] frames, int componentFrameIndex)
        {
            ref readonly var frame = ref frames[componentFrameIndex];
            int end = componentFrameIndex + frame.ComponentSubtreeLength;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = componentFrameIndex + 1; i < end; i++)
            {
                ref readonly var attr = ref frames[i];
                if (attr.FrameType != RenderTreeFrameType.Attribute)
                    break;

                string name = attr.AttributeName;
                if (Array.IndexOf(passthrough_names, name.ToLowerInvariant()) < 0)
                    continue;

                seen.Add(name);
                applyPassthrough(compNode, name, attr.AttributeValue);
            }

            if (compNode.RazorComponentId is int id)
            {
                var previous = passthroughAttributes.TryGetValue(id, out var prev) ? prev : null;
                if (previous != null)
                {
                    foreach (string name in previous)
                    {
                        if (!seen.Contains(name))
                            applyPassthrough(compNode, name, null);
                    }
                }

                passthroughAttributes[id] = seen;
            }
        }

        private static void applyPassthrough(DeclarativeNode compNode, string name, object? value)
        {
            switch (name.ToLowerInvariant())
            {
                case "part":
                    compNode.PartName = value?.ToString();
                    break;

                case "style":
                    compNode.OuterInlineStyles.Clear();
                    if (value is string s && !string.IsNullOrWhiteSpace(s))
                    {
                        var decls = new List<CssDeclaration>();
                        CssParser.parseDeclarations(s, decls);
                        foreach (var d in decls)
                            compNode.OuterInlineStyles[d.Property] = d.Value;
                    }

                    break;

                case "class":
                    compNode.Classes.Clear();
                    if (value?.ToString() is { } cls)
                    {
                        foreach (string token in cls.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            compNode.Classes.Add(token);
                    }

                    break;
            }
        }

        /// <summary>
        /// Component parameter changes don't produce edits in the parent's diff, so re-read the attributes of every child component
        /// frame in the parent's current render tree after each render.
        /// </summary>
        private void syncComponentTagAttributes(int parentComponentId)
        {
            ArrayRange<RenderTreeFrame> frames;
            try
            {
                frames = GetCurrentRenderTreeFrames(parentComponentId);
            }
            catch (ArgumentException)
            {
                return;
            }

            for (int i = 0; i < frames.Count; i++)
            {
                ref readonly var f = ref frames.Array[i];
                if (f.FrameType == RenderTreeFrameType.Component && componentNodes.TryGetValue(f.ComponentId, out var compNode))
                    applyComponentTagAttributes(compNode, frames.Array, i);
            }
        }

        #endregion

        #region Skin patches

        private void applySkinPatches(DeclarativeNode subtreeRoot)
        {
            var patches = SkinRuntime is { IsEnabled: true } runtime ? runtime.CompiledPatches : null;
            if (patches == null || patches.Count == 0)
                return;

            // Snapshot nodes first so newly inserted patch nodes don't trigger recursive re-matching
            var snapshot = new List<DeclarativeNode>();
            collectOriginalNodes(subtreeRoot, snapshot);

            foreach (var patch in patches)
            {
                foreach (var target in snapshot)
                {
                    if (target.IsRemovedBySkin || target.IsExiting || target.SkinExtensionOrigin != null)
                        continue;

                    if (appliedPatches.TryGetValue(target.NodeId, out var applied) && applied.Contains(patch.PatchIndex))
                        continue;

                    if (!CssEngine.MatchesSelector(target, patch.Selector))
                        continue;

                    if (applied == null)
                        appliedPatches[target.NodeId] = applied = new HashSet<int>();
                    applied.Add(patch.PatchIndex);

                    switch (patch.Action)
                    {
                        case SkinPatchAction.Remove:
                            applyRemovePatch(target);
                            break;

                        case SkinPatchAction.Set:
                            applySetPatch(target, patch);
                            break;

                        default:
                            applyInsertPatch(target, patch);
                            break;
                    }
                }
            }

            CssEngine.FlushChildOrder();
        }

        private static void collectOriginalNodes(DeclarativeNode node, List<DeclarativeNode> output)
        {
            if (node.SkinExtensionOrigin != null)
                return;

            output.Add(node);

            for (int i = 0; i < node.Children.Count; i++)
                collectOriginalNodes(node.Children[i], output);
        }

        /// <summary>
        /// <c>&lt;skin-set selector="MenuButton#edit" Label="Create" /&gt;</c>: records the values for the matched component, which
        /// re-applies them whenever its parent sets parameters (<see cref="ISkinConfigurable"/>), then re-renders it once with them.
        /// </summary>
        private void applySetPatch(DeclarativeNode target, CompiledSkinPatch patch)
        {
            string where = $"<skin-set selector=\"{patch.RawSelector}\"> ({patch.SourceFile})";

            if (target.ComponentInstance is not { } instance)
            {
                warnOnce($"skin-set:{patch.PatchIndex}:element",
                    $"{where} matched <{target.TagName}>, which isn't a component. <skin-set> changes component parameters; use CSS for elements and parts.");
                return;
            }

            if (instance is not ISkinConfigurable)
            {
                warnOnce($"skin-set:{patch.PatchIndex}:{instance.GetType().FullName}",
                    $"{where}: {instance.GetType().Name} doesn't support <skin-set> (it must implement {nameof(ISkinConfigurable)}).");
                return;
            }

            foreach (var (name, raw) in patch.Parameters ?? new Dictionary<string, string>())
            {
                if (SkinParameters.TryBind(instance.GetType(), name, raw, out var property, out object? value, out string? error))
                    SkinParameters.Set(instance, property!, value);
                else
                    warnOnce($"skin-set:{patch.PatchIndex}:{name}", $"{where}: {error}");
            }

            if (!SkinParameters.IsApplied(instance))
                _ = Dispatcher.InvokeAsync(() => instance.SetParametersAsync(ParameterView.Empty));
        }

        private void applyRemovePatch(DeclarativeNode target)
        {
            target.IsRemovedBySkin = true;

            // Behaviour-only components switch themselves off too (their instance stays mounted in Blazor).
            notifyRemovedBySkin(target);

            // Detach (but don't dispose) so Razor can keep addressing the node; it's disposed when finally removed.
            var drawable = target.Drawable;
            if (drawable is IDeclarativeDrawable dd)
                DeclarativeInteraction.Release(dd);

            if (target.Parent?.Drawable is DeclarativeGrid or DeclarativeGridRow)
            {
                if (target.Parent != null) CssEngine.InvalidateChildOrder(target.Parent);
            }
            else if (drawable.Parent is Container<Drawable> parentContainer)
                parentContainer.Remove(drawable, disposeImmediately: false);

            if (target.Parent != null)
                CssEngine.InvalidateChildOrder(target.Parent);
        }

        private void notifyRemovedBySkin(DeclarativeNode node)
        {
            if (node.ComponentInstance is IRemovableBySkin removable)
            {
                try
                {
                    removable.OnRemovedBySkin();
                }
                catch (Exception ex)
                {
                    HandleException(ex);
                }
            }

            foreach (var child in node.Children)
                notifyRemovedBySkin(child);
        }

        private void applyInsertPatch(DeclarativeNode target, CompiledSkinPatch patch)
        {
            DeclarativeNode? parent;
            int domIndex;

            switch (patch.Position)
            {
                case SkinInsertPosition.InsideBefore:
                    parent = target;
                    domIndex = 0;
                    while (domIndex < parent.Children.Count && parent.Children[domIndex].SkinExtensionOrigin == "inside-before")
                        domIndex++;
                    break;

                case SkinInsertPosition.InsideAfter:
                    parent = target;
                    domIndex = target.Children.Count;
                    break;

                case SkinInsertPosition.OutsideBefore:
                    parent = target.Parent;
                    domIndex = parent?.Children.IndexOf(target) ?? -1;
                    break;

                case SkinInsertPosition.OutsideAfter:
                    parent = target.Parent;
                    domIndex = parent?.Children.IndexOf(target) ?? -1;
                    if (domIndex >= 0)
                    {
                        domIndex++;
                        while (domIndex < parent!.Children.Count && parent.Children[domIndex].SkinExtensionOrigin == "outside-after")
                            domIndex++;
                    }

                    break;

                default:
                    return;
            }

            if (parent == null || domIndex < 0)
                return;

            string originTag = patch.Position switch
            {
                SkinInsertPosition.InsideBefore => "inside-before",
                SkinInsertPosition.InsideAfter => "inside-after",
                SkinInsertPosition.OutsideBefore => "outside-before",
                _ => "outside-after",
            };

            var injected = new List<DeclarativeNode>();

            if (patch.ComponentType != null)
            {
                var extInstance = InstantiateComponent(patch.ComponentType);
                int extCompId = AssignRootComponentId(extInstance);
                activeExtensionComponentIds.Add(extCompId);

                var extNode = createComponentNode(patch.ComponentType, extInstance, extCompId);
                injected.Add(extNode);

                // Defer rendering the extension root component until after the current Razor batch finishes
                // (calling RenderRootComponentAsync synchronously inside UpdateDisplayAsync re-enters ProcessRenderQueue).
                scheduler.Add(() =>
                {
                    if (!isDisposed && activeExtensionComponentIds.Contains(extCompId))
                        _ = RenderRootComponentAsync(extCompId, ParameterView.Empty);
                });
            }
            else if (!string.IsNullOrWhiteSpace(patch.Markup))
            {
                var warnings = new List<string>();
                foreach (var htmlNode in HtmlFragmentParser.Parse(patch.Markup, warnings))
                {
                    if (createStaticNode(htmlNode) is { } n)
                        injected.Add(n);
                }

                foreach (string w in warnings)
                    warnOnce("patch:" + w, $"skin patch '{patch.RawSelector}' ({patch.SourceFile}): {w}");
            }

            foreach (var n in injected)
            {
                n.SkinExtensionOrigin = originTag;
                parent.InsertChild(domIndex++, n);
                attachDrawable(parent, n);
                registerAnchoredExtension(target.NodeId, n);
            }
        }

        private void registerAnchoredExtension(int targetNodeId, DeclarativeNode injected)
        {
            if (!anchoredSkinExtensions.TryGetValue(targetNodeId, out var list))
                anchoredSkinExtensions[targetNodeId] = list = new List<DeclarativeNode>();

            list.Add(injected);
        }

        private void cleanupAnchoredSkinExtensions(DeclarativeNode removedSubtree)
        {
            for (int i = removedSubtree.Children.Count - 1; i >= 0; i--)
            {
                var child = removedSubtree.Children[i];
                if (child.SkinExtensionOrigin == null)
                    cleanupAnchoredSkinExtensions(child);
            }

            if (anchoredSkinExtensions.Remove(removedSubtree.NodeId, out var extensions))
            {
                foreach (var ext in extensions)
                    finalizeRemoval(ext);
            }
        }

        #endregion

        #region State invalidation

        private void hookNodeInvalidation(DeclarativeNode node)
        {
            node.StateInvalidated += onNodeStateInvalidated;
        }

        private void onNodeStateInvalidated(DeclarativeNode node, StylePseudoState changed)
        {
            // Skip restyles for states no loaded selector cares about (e.g. :hover with no :hover rules).
            if ((changed & CssEngine.ReferencedStates) == 0)
                return;

            pendingRestyle.Add(node);

            if (!restyleScheduled)
            {
                restyleScheduled = true;
                scheduler.Add(flushRestyle);
            }
        }

        private void flushRestyle()
        {
            restyleScheduled = false;
            if (isDisposed || pendingRestyle.Count == 0)
                return;

            var nodes = new HashSet<DeclarativeNode>();
            foreach (var n in pendingRestyle)
            {
                if (n.IsExiting || n.Drawable.IsDisposed)
                    continue;

                // Sibling selectors can depend on this node's state, so restyle from the parent.
                nodes.Add(CssEngine.UsesSiblingSelectors && n.Parent != null ? n.Parent : n);
            }

            pendingRestyle.Clear();

            foreach (var root in minimalRoots(nodes))
                CssEngine.ApplySubtree(root, animate: true);
        }

        #endregion

        private Drawable createPrimitiveDrawable(string tag)
        {
            switch (tag.ToLowerInvariant())
            {
                case "container": return PrimitiveFactory.CreateContainer();
                case "flow": return PrimitiveFactory.CreateFlow();
                case "grid": return PrimitiveFactory.CreateGrid();
                case "row": return PrimitiveFactory.CreateGridRow();
                case "scroll": return PrimitiveFactory.CreateScroll();
                case "box": return PrimitiveFactory.CreateBox();
                case "span":
                case "label":
                case "text":
                    return PrimitiveFactory.CreateText();
                case "sprite": return PrimitiveFactory.CreateSprite();
                case "icon": return PrimitiveFactory.CreateIcon();
                case "input": return PrimitiveFactory.CreateInput();
                case "procedural": return PrimitiveFactory.CreateProceduralHost();

                default:
                    warnOnce("tag:" + tag, $"unknown element <{tag}> rendered as <container> (primitives: container, flow, grid, row, scroll, box, span, label, sprite, icon, input, procedural)");
                    return PrimitiveFactory.CreateContainer();
            }
        }

        private void warnOnce(string key, string message)
        {
            if (!warnedTags.Add(key))
                return;

            Logger.Log($"[DeclarativeUI] {message}", LoggingTarget.Runtime, LogLevel.Important);
        }

        protected override void Dispose(bool disposing)
        {
            isDisposed = true;
            base.Dispose(disposing);
        }
    }
}
