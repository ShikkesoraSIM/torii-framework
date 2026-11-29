// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Declarative.Primitives;
using osu.Framework.Graphics.Effects;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Logging;
using osuTK;

namespace osu.Framework.Graphics.Declarative.Css
{
    /// <summary>
    /// Custom-component-aware CSS engine.
    /// <list type="bullet">
    /// <item>Cascades rules (specificity, source order, <c>!important</c>, inline styles) per node.</item>
    /// <item>Resolves custom properties at their declaration site and inherits them; live engine variables
    /// (<c>--beat-kick</c>, <c>--cursor-dx</c>, ...) stay symbolic and are re-evaluated every frame.</item>
    /// <item>Diffs the computed style against what was last applied: properties that stop being declared are reset to the
    /// drawable's initial value, unchanged properties are left alone.</item>
    /// <item>Owns interpolation for <c>opacity</c>, colours and <c>transform</c> (transitions, <c>@starting-style</c>,
    /// <c>@keyframes</c>), so transitions and live variables compose instead of fighting each other.</item>
    /// </list>
    /// </summary>
    public sealed class CssEngine
    {
        private readonly List<CssStylesheet> stylesheets = new();
        private readonly Dictionary<string, string> rootVariables = new(StringComparer.Ordinal);

        private readonly Dictionary<string, string> liveEngineVars = new(StringComparer.Ordinal)
        {
            ["--beat-kick"] = "0",
            ["--kiai"] = "0",
            ["--cursor-dx"] = "0",
            ["--cursor-dy"] = "0",
        };

        private readonly Dictionary<string, CssKeyframes> keyframes = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<DeclarativeNode> activeNodes = new();
        private readonly List<DeclarativeNode> activeScratch = new();
        private readonly HashSet<DeclarativeNode> pendingOrderSync = new();
        private readonly HashSet<string> warningSet = new(StringComparer.Ordinal);
        private readonly List<string> warnings = new();
        private readonly Stopwatch fallbackClock = Stopwatch.StartNew();

        private static readonly HashSet<string> inherited_properties = new(StringComparer.OrdinalIgnoreCase)
        {
            "color", "font-size", "font-weight", "-osu-shadow",
        };

        private static readonly HashSet<string> known_properties = new(StringComparer.OrdinalIgnoreCase)
        {
            "width", "height", "padding", "margin", "gap", "order", "z-index", "display",
            "opacity", "color", "background", "background-color", "-osu-tint",
            "border", "border-radius", "box-shadow", "backdrop-filter",
            "transform", "x", "y",
            "transition", "transition-property", "transition-duration", "transition-delay", "transition-timing-function",
            "animation",
            "font-size", "font-weight", "-osu-shadow",
            "-osu-anchor", "-osu-origin", "-osu-fill-direction", "-osu-grid-cols", "-osu-grid-rows",
            "-osu-corner-exponent", "-osu-masking", "-osu-glass-scale", "-osu-fill-mode", "-osu-blending", "-osu-draw-order",
        };

        /// <summary>
        /// Resolves CSS <c>font-size</c> and <c>font-weight</c> into a framework <see cref="FontUsage"/>.
        /// Games can override this to bind their own font family (e.g. <c>OsuFont.GetFont</c>).
        /// </summary>
        public Func<float, string?, FontUsage> FontResolver { get; set; } = DefaultFontResolver;

        /// <summary>
        /// Time source (milliseconds) driving transitions and animations. <see cref="Razor.DeclarativeRootContainer"/> binds this
        /// to its clock; by default a monotonic stopwatch is used.
        /// </summary>
        public Func<double> TimeSource { get; set; }

        /// <summary>
        /// Raised once per distinct style warning (unknown property, invalid value, unsupported selector...).
        /// </summary>
        public event Action<string>? WarningRaised;

        public static FontUsage DefaultFontResolver(float size, string? weight)
            => FrameworkFont.Regular.With(size: size, weight: mapFontWeight(weight));

        private static string? mapFontWeight(string? weight) => (weight ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "bold" or "700" or "800" or "900" => "Bold",
            "semibold" or "600"               => "SemiBold",
            "light" or "300" or "200" or "100" => "Light",
            _                                  => null,
        };

        public IReadOnlyList<CssStylesheet> Stylesheets => stylesheets;
        public IReadOnlyDictionary<string, string> LiveEngineVariables => liveEngineVars;
        public IReadOnlyDictionary<string, string> RootVariables => rootVariables;
        public IReadOnlyList<string> Warnings => warnings;
        public int StylesheetVersion { get; private set; }

        /// <summary>
        /// Union of pseudo-states referenced by any loaded selector. State changes outside this set never need a restyle.
        /// </summary>
        public StylePseudoState ReferencedStates { get; private set; } = StylePseudoState.Exiting;

        /// <summary>
        /// Whether any loaded selector depends on siblings (<c>+</c>, <c>~</c>, <c>:first-child</c>, ...).
        /// </summary>
        public bool UsesSiblingSelectors { get; private set; }

        public CssEngine()
        {
            TimeSource = () => fallbackClock.Elapsed.TotalMilliseconds;
        }

        private double now => TimeSource();

        public void SetStylesheets(IEnumerable<CssStylesheet> sheets)
        {
            stylesheets.Clear();
            rootVariables.Clear();
            keyframes.Clear();

            var referenced = StylePseudoState.Exiting;
            bool siblings = false;

            foreach (var sheet in sheets)
            {
                stylesheets.Add(sheet);

                foreach (string w in sheet.ParseWarnings)
                    warn(w);

                foreach (var (name, kf) in sheet.Keyframes)
                    keyframes[name] = kf;

                foreach (var rule in sheet.Rules)
                {
                    foreach (var sel in rule.Selectors)
                    {
                        foreach (var simple in sel.Chain)
                            referenced |= simple.ReferencedStates;

                        siblings |= sel.UsesSiblingCombinators;

                        if (!rule.IsStartingStyle && sel.Chain.Count == 1 && sel.Chain[0].IsRoot)
                        {
                            foreach (var decl in rule.Declarations)
                            {
                                if (decl.Property.StartsWith("--", StringComparison.Ordinal))
                                    rootVariables[decl.Property] = decl.Value;
                            }
                        }
                    }
                }
            }

            ReferencedStates = referenced;
            UsesSiblingSelectors = siblings;
            StylesheetVersion++;
        }

        public void SetRootVariable(string name, string value)
        {
            rootVariables[name] = value;
            StylesheetVersion++;
        }

        /// <summary>
        /// Sets a per-frame live engine variable. Any name can be registered (games add their own, e.g. <c>--kiai</c>).
        /// References to live variables are kept symbolic during cascading and re-evaluated every frame.
        /// </summary>
        public void SetLiveEngineVariable(string name, float value)
        {
            liveEngineVars[name] = value.ToString("0.####", CultureInfo.InvariantCulture);
        }

        #region Public entry points

        /// <summary>
        /// Full style cascade for a subtree. Used on mount, re-render, CSS hot-reload, and state changes.
        /// </summary>
        public void ApplySubtree(DeclarativeNode node, bool animate)
        {
            ensureAncestorsStyled(node, animate);
            applySubtreeRecursive(node, animate);
            FlushChildOrder();
        }

        /// <summary>
        /// Cascades a single node (its ancestors must already have been styled for inheritance to be correct).
        /// </summary>
        public void ApplyNode(DeclarativeNode node, bool animate)
        {
            if (node.IsRemovedBySkin || node.Drawable.IsDisposed)
                return;

            applyNodeInternal(node, animate);
        }

        /// <summary>
        /// Immediately re-evaluates live engine variables for every live node in a subtree.
        /// </summary>
        public void ApplyLiveVariablesSubtree(DeclarativeNode node)
        {
            if (node.IsRemovedBySkin)
                return;

            if (node.StyleState is { } st && st.LiveProperties.Count > 0)
                tickNode(node, st, now, refreshLive: true);

            for (int i = 0; i < node.Children.Count; i++)
                ApplyLiveVariablesSubtree(node.Children[i]);

            FlushChildOrder();
        }

        /// <summary>
        /// Advances transitions, keyframe animations and live variables for active nodes. Call once per frame.
        /// </summary>
        public void Update()
        {
            if (activeNodes.Count == 0)
            {
                FlushChildOrder();
                return;
            }

            double t = now;

            activeScratch.Clear();
            activeScratch.AddRange(activeNodes);

            foreach (var node in activeScratch)
            {
                var st = node.StyleState;

                if (st == null || node.Drawable.IsDisposed || node.IsRemovedBySkin)
                {
                    activeNodes.Remove(node);
                    continue;
                }

                tickNode(node, st, t, refreshLive: st.LiveProperties.Count > 0);

                if (!st.IsActive(t))
                    activeNodes.Remove(node);
            }

            FlushChildOrder();
        }

        /// <summary>
        /// Stops tracking a subtree that is being removed permanently.
        /// </summary>
        public void Forget(DeclarativeNode node)
        {
            activeNodes.Remove(node);
            pendingOrderSync.Remove(node);
            for (int i = 0; i < node.Children.Count; i++)
                Forget(node.Children[i]);
        }

        /// <summary>
        /// Longest remaining transition/animation time in a subtree (used to delay removal of <c>:exiting</c> nodes).
        /// </summary>
        public double GetRemainingAnimationMs(DeclarativeNode node)
        {
            double t = now;
            return remainingRecursive(node, t);
        }

        [Obsolete("Use GetRemainingAnimationMs")]
        public double GetMaxExitDurationMs(DeclarativeNode node) => GetRemainingAnimationMs(node);

        private double remainingRecursive(DeclarativeNode node, double t)
        {
            double max = 0;

            if (node.StyleState is { } st)
            {
                max = Math.Max(max, st.Opacity.RemainingMs(t));
                max = Math.Max(max, st.Colour.RemainingMs(t));
                max = Math.Max(max, st.Transform.RemainingMs(t));
                max = Math.Max(max, st.Width.RemainingMs(t));
                max = Math.Max(max, st.Height.RemainingMs(t));
                max = Math.Max(max, st.BorderThickness.RemainingMs(t));
                max = Math.Max(max, st.BorderColour.RemainingMs(t));
                max = Math.Max(max, st.CornerRadius.RemainingMs(t));

                if (st.Animation is { Finished: false } anim && !double.IsPositiveInfinity(anim.TotalMs))
                    max = Math.Max(max, anim.StartTime + anim.TotalMs - t);
            }

            for (int i = 0; i < node.Children.Count; i++)
                max = Math.Max(max, remainingRecursive(node.Children[i], t));

            return max;
        }

        /// <summary>
        /// Marks a node whose children's order (DOM order, CSS <c>order</c>, <c>z-index</c>) must be re-synced to drawables.
        /// </summary>
        public void InvalidateChildOrder(DeclarativeNode parent) => pendingOrderSync.Add(parent);

        public void FlushChildOrder()
        {
            if (pendingOrderSync.Count == 0)
                return;

            var nodes = new List<DeclarativeNode>(pendingOrderSync);
            pendingOrderSync.Clear();

            foreach (var n in nodes)
                DeclarativeChildOrder.Sync(n);
        }

        #endregion

        #region Cascade

        private void ensureAncestorsStyled(DeclarativeNode node, bool animate)
        {
            var chain = new List<DeclarativeNode>();
            for (var p = node.Parent; p != null && p.StyleState == null; p = p.Parent)
                chain.Add(p);

            for (int i = chain.Count - 1; i >= 0; i--)
                ApplyNode(chain[i], animate);
        }

        private void applySubtreeRecursive(DeclarativeNode node, bool animate)
        {
            if (node.IsRemovedBySkin || node.Drawable.IsDisposed)
                return;

            applyNodeInternal(node, animate);

            for (int i = 0; i < node.Children.Count; i++)
                applySubtreeRecursive(node.Children[i], animate);
        }

        private readonly record struct MatchedRule(CssSpecificity Specificity, int SheetIndex, int Order, string Selector, CssRule Rule);

        private static int compareMatches(MatchedRule a, MatchedRule b)
        {
            int c = a.Specificity.CompareTo(b.Specificity);
            if (c != 0) return c;

            c = a.SheetIndex.CompareTo(b.SheetIndex);
            return c != 0 ? c : a.Order.CompareTo(b.Order);
        }

        private void applyNodeInternal(DeclarativeNode node, bool animate)
        {
            double t = now;
            var st = node.StyleState;

            if (st == null)
            {
                st = node.StyleState = new NodeStyleState { Initial = InitialDrawableValues.Capture(node.Drawable) };
                st.BasePosition = st.Initial.Position;
                st.BaseRelativePositionAxes = st.Initial.RelativePositionAxes;
            }

            node.StyleWarnings.Clear();

            // 1. Match rules
            var matchedNormal = new List<MatchedRule>();
            var matchedStarting = new List<MatchedRule>();

            for (int sIdx = 0; sIdx < stylesheets.Count; sIdx++)
            {
                var sheet = stylesheets[sIdx];
                for (int rIdx = 0; rIdx < sheet.Rules.Count; rIdx++)
                {
                    var rule = sheet.Rules[rIdx];
                    CssSelector? best = null;

                    foreach (var sel in rule.Selectors)
                    {
                        if (MatchesSelector(node, sel) && (best == null || sel.Specificity.CompareTo(best.Specificity) > 0))
                            best = sel;
                    }

                    if (best == null)
                        continue;

                    var entry = new MatchedRule(best.Specificity, sIdx, rule.SourceOrder, best.RawText, rule);
                    (rule.IsStartingStyle ? matchedStarting : matchedNormal).Add(entry);
                }
            }

            matchedNormal.Sort(compareMatches);
            matchedStarting.Sort(compareMatches);

            node.MatchedSelectors.Clear();
            foreach (var m in matchedNormal)
                node.MatchedSelectors.Add($"{m.Selector}  (spec {m.Specificity})");

            // 2. Cascade declarations: normal rules < inline < !important rules < !important inline
            var raw = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var rawCustom = new Dictionary<string, string>(StringComparer.Ordinal);

            // Transition declarations in cascade order (merged per property afterwards, see mergeTransitions).
            var transitionDecls = new List<(string Property, string Value)>();

            void put(string prop, string value)
            {
                if (prop.StartsWith("--", StringComparison.Ordinal))
                    rawCustom[prop] = value;
                else
                    raw[prop] = value;

                if (prop.StartsWith("transition", StringComparison.OrdinalIgnoreCase))
                    transitionDecls.Add((prop.ToLowerInvariant(), value));
            }

            foreach (var m in matchedNormal)
            {
                foreach (var d in m.Rule.Declarations)
                {
                    if (!d.Important)
                        put(d.Property, d.Value);
                }
            }

            foreach (var (prop, val) in node.InlineStyles)
                put(prop, val);

            foreach (var (prop, val) in node.OuterInlineStyles)
                put(prop, val);

            foreach (var m in matchedNormal)
            {
                foreach (var d in m.Rule.Declarations)
                {
                    if (d.Important)
                        put(d.Property, d.Value);
                }
            }

            // 3. Custom properties: resolved where declared, then inherited
            computeCustomProperties(node, rawCustom);

            // 4. Inherited properties
            node.InheritedValues.Clear();
            if (node.Parent != null)
            {
                foreach (var (k, v) in node.Parent.InheritedValues)
                    node.InheritedValues[k] = v;
            }

            // 5. Resolve var() (keeping live variables symbolic)
            var expressions = resolveAll(node, raw);

            foreach (string prop in inherited_properties)
            {
                if (!expressions.TryGetValue(prop, out string? expr))
                    continue;

                // A <box>'s `color` is its fill, not a colour for descendants.
                if (prop == "color" && node.Drawable is DeclarativeBox)
                    continue;

                node.InheritedValues[prop] = expr;
            }

            if (consumesInheritedText(node.Drawable))
            {
                foreach (string prop in inherited_properties)
                {
                    if (!expressions.ContainsKey(prop) && node.InheritedValues.TryGetValue(prop, out string? inheritedExpr))
                    {
                        if (prop != "color" || node.Drawable is SpriteText or SpriteIcon)
                            expressions[prop] = inheritedExpr;
                    }
                }
            }

            foreach (string prop in expressions.Keys)
            {
                if (!known_properties.Contains(prop))
                    nodeWarn(node, $"unknown property '{prop}'");
            }

            st.Expressions = expressions;

            st.LiveProperties.Clear();
            foreach (var (prop, expr) in expressions)
            {
                if (CssValueParser.ContainsVarReference(expr, liveEngineVars.Keys))
                    st.LiveProperties.Add(prop);
            }

            node.UsesLiveEngineVars = st.LiveProperties.Count > 0;

            var resolved = evaluateAll(expressions);

            node.ComputedDeclarations.Clear();
            foreach (var (k, v) in resolved)
                node.ComputedDeclarations[k] = v;

            // 6. Transitions
            st.Transitions = mergeTransitions(node, transitionDecls);
            node.ActiveTransitions.Clear();
            node.ActiveTransitions.AddRange(st.Transitions);

            // 7. Layout properties, resetting anything no longer declared (width/height may animate)
            applyStatic(node, st, resolved, animate && node.HasAppliedInitialStyle, t);

            // 8. Animated channels (+ @starting-style on first mount)
            Dictionary<string, string>? startingResolved = null;

            if (!node.HasAppliedInitialStyle && matchedStarting.Count > 0)
            {
                var startingRaw = new Dictionary<string, string>(raw, StringComparer.OrdinalIgnoreCase);
                foreach (var m in matchedStarting)
                {
                    foreach (var d in m.Rule.Declarations)
                    {
                        if (!d.Property.StartsWith("--", StringComparison.Ordinal))
                            startingRaw[d.Property] = d.Value;
                    }
                }

                startingResolved = evaluateAll(resolveAll(node, startingRaw));
            }

            bool animateChannels = animate && (node.HasAppliedInitialStyle || startingResolved != null);
            updateChannels(node, st, expressions, resolved, startingResolved, animateChannels, t);

            node.HasAppliedInitialStyle = true;

            // 9. Keyframe animations
            updateAnimation(node, st, resolved, t);

            // 10. Write outputs
            writeChannels(node, st, t);

            if (st.IsActive(t))
                activeNodes.Add(node);
            else
                activeNodes.Remove(node);
        }

        private static bool consumesInheritedText(Drawable d) => d is SpriteText or SpriteIcon;

        private void computeCustomProperties(DeclarativeNode node, Dictionary<string, string> rawCustom)
        {
            var parentVars = node.Parent?.CustomProperties;
            var resolvedOwn = new Dictionary<string, string?>(StringComparer.Ordinal);
            var visiting = new HashSet<string>(StringComparer.Ordinal);

            string? lookupInherited(string name)
            {
                if (parentVars != null && parentVars.TryGetValue(name, out string? pv))
                    return pv;

                if (rootVariables.TryGetValue(name, out string? rv))
                {
                    // Root variables are a baseline for nodes styled before their ancestors (e.g. detached subtrees).
                    if (!visiting.Add(name)) return null;

                    string r = CssValueParser.SubstituteVariables(rv, lookupInherited, liveEngineVars.Keys as ICollection<string>, out _);
                    visiting.Remove(name);
                    return r;
                }

                return null;
            }

            string? lookup(string name)
            {
                if (rawCustom.TryGetValue(name, out string? declared))
                {
                    if (resolvedOwn.TryGetValue(name, out string? done))
                        return done;

                    if (!visiting.Add(name))
                        return null; // cycle => guaranteed-invalid value

                    string value = CssValueParser.SubstituteVariables(declared, lookupForDeclared(name), liveEngineVars.Keys as ICollection<string>, out bool unresolved);
                    visiting.Remove(name);

                    string? result = unresolved ? null : value;
                    resolvedOwn[name] = result;
                    return result;
                }

                return lookupInherited(name);
            }

            // Within a custom property declaration, a self-reference like `--x: calc(var(--x) + 1)` refers to the inherited value.
            Func<string, string?> lookupForDeclared(string self) => n => n == self ? lookupInherited(n) : lookup(n);

            node.CustomProperties.Clear();
            if (parentVars != null)
            {
                foreach (var (k, v) in parentVars)
                    node.CustomProperties[k] = v;
            }
            else
            {
                foreach (string k in rootVariables.Keys)
                {
                    string? v = lookupInherited(k);
                    if (v != null) node.CustomProperties[k] = v;
                }
            }

            foreach (string name in rawCustom.Keys)
            {
                string? v = lookup(name);
                if (v != null)
                    node.CustomProperties[name] = v;
                else
                {
                    node.CustomProperties.Remove(name);
                    nodeWarn(node, $"custom property '{name}' could not be resolved (undefined var() or cycle)");
                }
            }
        }

        /// <summary>
        /// Substitutes non-live <c>var()</c> references. Declarations referencing undefined variables without fallback are dropped (CSS: invalid at computed-value time).
        /// </summary>
        private Dictionary<string, string> resolveAll(DeclarativeNode node, Dictionary<string, string> raw)
        {
            var result = new Dictionary<string, string>(raw.Count, StringComparer.OrdinalIgnoreCase);

            foreach (var (prop, value) in raw)
            {
                string expr = CssValueParser.SubstituteVariables(value, name => node.CustomProperties.TryGetValue(name, out string? v) ? v : null,
                    liveEngineVars.Keys as ICollection<string>, out bool unresolved);

                if (unresolved)
                {
                    nodeWarn(node, $"'{prop}: {value}' references an undefined variable; declaration ignored");
                    continue;
                }

                result[prop] = expr;
            }

            return result;
        }

        private Dictionary<string, string> evaluateAll(Dictionary<string, string> expressions)
        {
            var result = new Dictionary<string, string>(expressions.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (prop, expr) in expressions)
                result[prop] = evaluateExpression(expr);
            return result;
        }

        private string evaluateExpression(string expr)
        {
            string s = expr;
            if (s.Contains("var(", StringComparison.OrdinalIgnoreCase))
                s = CssValueParser.SubstituteVariables(s, name => liveEngineVars.TryGetValue(name, out string? v) ? v : null, null, out _);

            return CssValueParser.EvaluateMathFunctions(s).Trim();
        }

        /// <summary>
        /// Torii dialect: transitions merge <em>per property</em> across the cascade instead of the whole list being replaced.
        /// A rule's <c>transition: border ...</c> only overrides earlier entries for <c>border</c>, so a skin can add a transition
        /// for one property without restating every transition the base stylesheet declares on more specific selectors.
        /// <c>transition: none</c> clears everything declared before it; the <c>transition-duration</c> / <c>-delay</c> /
        /// <c>-timing-function</c> longhands adjust every entry merged so far (cycling through their lists).
        /// </summary>
        private List<CssTransitionSpec> mergeTransitions(DeclarativeNode node, List<(string Property, string Value)> declarations)
        {
            var merged = new List<CssTransitionSpec>();
            var localWarnings = new List<string>();

            void upsert(CssTransitionSpec spec)
            {
                int existing = merged.FindIndex(m => m.Property == spec.Property);
                if (existing >= 0) merged[existing] = spec;
                else merged.Add(spec);
            }

            foreach (var (prop, rawValue) in declarations)
            {
                string value = CssValueParser.SubstituteVariables(rawValue, name => node.CustomProperties.TryGetValue(name, out string? v) ? v : null,
                    liveEngineVars.Keys as ICollection<string>, out bool unresolved);
                if (unresolved)
                    continue;

                value = evaluateExpression(value);
                var list = CssValueParser.splitTopLevelCommas(value);

                switch (prop)
                {
                    case "transition":
                        if (value.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
                        {
                            merged.Clear();
                            break;
                        }

                        foreach (var spec in CssValueParser.ParseTransitions(value, 0, localWarnings))
                            upsert(spec);
                        break;

                    case "transition-property":
                        foreach (string p in list)
                        {
                            string name = p.Trim().ToLowerInvariant();
                            if (merged.FindIndex(m => m.Property == name) < 0)
                                merged.Add(new CssTransitionSpec(name, 0, Easing.Out, 0));
                        }

                        break;

                    case "transition-duration":
                        for (int i = 0; i < merged.Count && list.Count > 0; i++)
                            merged[i] = merged[i] with { DurationMs = CssValueParser.ParseTimeMs(list[i % list.Count]) };
                        break;

                    case "transition-delay":
                        for (int i = 0; i < merged.Count && list.Count > 0; i++)
                            merged[i] = merged[i] with { DelayMs = CssValueParser.ParseTimeMs(list[i % list.Count]) };
                        break;

                    case "transition-timing-function":
                        for (int i = 0; i < merged.Count && list.Count > 0; i++)
                        {
                            if (CssValueParser.TryParseEasing(list[i % list.Count], out var e))
                                merged[i] = merged[i] with { Easing = e };
                            else
                                localWarnings.Add($"unsupported timing function '{list[i % list.Count]}'");
                        }

                        break;
                }
            }

            foreach (string w in localWarnings)
                nodeWarn(node, w);

            return merged;
        }

        /// <summary>
        /// Finds the transition for a property (the last matching entry wins, as in CSS).
        /// </summary>
        private static CssTransitionSpec? findTransition(NodeStyleState st, params string[] properties)
        {
            // A property-specific entry beats `all`.
            CssTransitionSpec? all = null;

            foreach (var tr in st.Transitions)
            {
                if (tr.Property == "all")
                {
                    all = tr;
                    continue;
                }

                foreach (string p in properties)
                {
                    if (tr.Property.Equals(p, StringComparison.OrdinalIgnoreCase))
                        return tr;
                }
            }

            return all;
        }

        #endregion

        #region Static properties

        private void applyStatic(DeclarativeNode node, NodeStyleState st, Dictionary<string, string> resolved, bool animate, double t)
        {
            var d = node.Drawable;
            var init = st.Initial;

            bool touch(string prop) => resolved.ContainsKey(prop) || st.Owned.Contains(prop);

            bool get(string prop, out string value)
            {
                if (resolved.TryGetValue(prop, out string? v))
                {
                    st.Owned.Add(prop);
                    value = v;
                    return true;
                }

                st.Owned.Remove(prop);
                value = string.Empty;
                return false;
            }

            void invalid(string prop, string value) => nodeWarn(node, $"invalid value for '{prop}': '{value}'");

            // ── Sizing ──
            if (touch("width") || touch("height"))
                applySizing(node, st, get, animate, t);

            if (touch("-osu-anchor"))
            {
                if (!get("-osu-anchor", out string v))
                    d.Anchor = init.Anchor;
                else if (CssValueParser.TryParseAnchor(v, out var a))
                    d.Anchor = a;
                else invalid("-osu-anchor", v);
            }

            if (touch("-osu-origin"))
            {
                if (!get("-osu-origin", out string v))
                    d.Origin = init.Origin;
                else if (CssValueParser.TryParseAnchor(v, out var a))
                    d.Origin = a;
                else invalid("-osu-origin", v);
            }

            if (touch("margin"))
                d.Margin = get("margin", out string v) ? CssValueParser.ParseMarginPadding(v) : init.Margin;

            if (touch("-osu-fill-mode"))
            {
                d.FillMode = get("-osu-fill-mode", out string v)
                    ? v.Trim().ToLowerInvariant() switch
                    {
                        "fit" or "contain" => FillMode.Fit,
                        "fill" or "cover" => FillMode.Fill,
                        "stretch" => FillMode.Stretch,
                        _ => init.FillMode,
                    }
                    : init.FillMode;
            }

            if (touch("-osu-blending"))
            {
                d.Blending = get("-osu-blending", out string v)
                    ? v.Trim().ToLowerInvariant() switch
                    {
                        "additive" => BlendingParameters.Additive,
                        "mixture" or "normal" => BlendingParameters.Mixture,
                        "inherit" => BlendingParameters.Inherit,
                        _ => init.Blending,
                    }
                    : init.Blending;
            }

            // ── order / z-index ──
            float order = get("order", out string orderStr) ? CssValueParser.ParseFloat(orderStr) : 0f;
            float zIndex = get("z-index", out string zStr) && !zStr.Equals("auto", StringComparison.OrdinalIgnoreCase) ? CssValueParser.ParseFloat(zStr) : 0f;

            if (order != node.CssOrder || zIndex != node.CssZIndex)
            {
                node.CssOrder = order;
                node.CssZIndex = zIndex;
                if (node.Parent != null)
                    pendingOrderSync.Add(node.Parent);
            }

            // ── -osu-draw-order (applies to this node's children) ──
            bool reverseOrder = get("-osu-draw-order", out string drawOrder) && drawOrder.Trim().Equals("reverse", StringComparison.OrdinalIgnoreCase);
            if (reverseOrder != node.ReverseChildDrawOrder)
            {
                node.ReverseChildDrawOrder = reverseOrder;
                pendingOrderSync.Add(node);
            }

            // ── display ──
            bool displayNone = get("display", out string dispStr) && dispStr.Trim().Equals("none", StringComparison.OrdinalIgnoreCase);
            if (displayNone != st.DisplayNone)
            {
                st.DisplayNone = displayNone;
                d.BypassAutoSizeAxes = displayNone ? Axes.Both : init.BypassAutoSizeAxes;
                ensureOwned(st.Opacity, init.Alpha); // alpha must be (re)written

            }

            // ── x / y (base position, composed with transform translate) ──
            if (touch("x") || touch("y"))
                applyBasePosition(node, st, get);

            // ── Composite drawable decorations ──
            if (d is CompositeDrawable cd)
                applyDecorations(node, st, cd, touch, get, invalid, animate, t);

            if (d is FillFlowContainer flow)
            {
                if (touch("-osu-fill-direction"))
                {
                    if (!get("-osu-fill-direction", out string v))
                        flow.Direction = init.Direction;
                    else if (CssValueParser.TryParseFillDirection(v, out var dir))
                        flow.Direction = dir;
                    else invalid("-osu-fill-direction", v);
                }

                if (touch("gap"))
                    flow.Spacing = get("gap", out string v) ? CssValueParser.ParseGap(v) : init.Spacing;
            }

            if (d is DeclarativeGrid grid)
            {
                var gridWarnings = new List<string>();
                if (get("-osu-grid-cols", out string cols))
                    grid.ColumnDimensions = CssValueParser.ParseGridDimensions(cols, gridWarnings);
                if (get("-osu-grid-rows", out string rows))
                    grid.RowDimensions = CssValueParser.ParseGridDimensions(rows, gridWarnings);
                foreach (string w in gridWarnings) nodeWarn(node, w);
            }

            if (d is DeclarativeBox declBox && (touch("backdrop-filter") || touch("-osu-glass-scale")))
            {
                float blur = get("backdrop-filter", out string bf) ? CssValueParser.ParseBackdropBlur(bf) : 0f;
                float scale = get("-osu-glass-scale", out string gs) ? Math.Clamp(CssValueParser.ParseFloat(gs, 0.2f), 0.05f, 1f) : 0.2f;
                declBox.SetBackdropFilter(blur, scale);
            }

            if (d is SpriteText text)
            {
                if (touch("font-size") || touch("font-weight"))
                {
                    bool hasSize = get("font-size", out string fs);
                    bool hasWeight = get("font-weight", out string fw);

                    if (!hasSize && !hasWeight)
                        text.Font = init.Font;
                    else
                    {
                        float size = hasSize && CssValueParser.TryParsePixels(fs, out float px) ? px : init.Font.Size;
                        text.Font = FontResolver(size, hasWeight ? fw : init.Font.Weight);
                    }
                }

                if (touch("-osu-shadow"))
                    text.Shadow = get("-osu-shadow", out string sh) ? sh.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) : init.Shadow;
            }

            if (d is SpriteIcon spriteIcon && touch("-osu-shadow"))
                spriteIcon.Shadow = get("-osu-shadow", out string ish) ? ish.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) : init.Shadow;
        }

        private delegate bool Getter(string prop, out string value);

        private void applyDecorations(DeclarativeNode node, NodeStyleState st, CompositeDrawable cd, Func<string, bool> touch, Getter get, Action<string, string> invalid,
                                      bool animate, double t)
        {
            var init = st.Initial;
            var container = cd as Container<Drawable>;

            if (container == null)
            {
                foreach (string p in new[] { "padding", "-osu-masking", "border-radius", "border", "box-shadow", "-osu-corner-exponent" })
                {
                    if (get(p, out _))
                        nodeWarn(node, $"'{p}' is not supported on <{node.TagName}>");
                }

                return;
            }

            if (touch("padding"))
                container.Padding = get("padding", out string pad) ? CssValueParser.ParseMarginPadding(pad) : init.Padding;

            if (touch("-osu-corner-exponent"))
                container.CornerExponent = get("-osu-corner-exponent", out string ce) ? MathF.Max(1f, CssValueParser.ParseFloat(ce, 2f)) : init.CornerExponent;

            if (!(touch("-osu-masking") || touch("border-radius") || touch("border") || touch("box-shadow")))
                return;

            // Corner radius (animatable)
            float radius = init.CornerRadius;
            if (get("border-radius", out string br))
            {
                if (CssValueParser.TryParsePixels(br, out float r))
                    radius = MathF.Max(0, r);
                else invalid("border-radius", br);
            }

            animateValue(st.CornerRadius, radius, init.CornerRadius, animate, findTransition(st, "border-radius"), t);

            // Border thickness + colour (animatable)
            float thickness = init.BorderThickness;
            ColourInfo colour = init.BorderColour;

            if (get("border", out string border))
            {
                if (CssValueParser.TryParseBorder(border, out float bt, out var bc))
                {
                    thickness = bt;
                    colour = bc;
                }
                else invalid("border", border);
            }

            if (!st.BorderThickness.Owned)
            {
                st.BorderThickness.Target = st.BorderThickness.Current = init.BorderThickness;
                st.BorderColour.Target = st.BorderColour.Current = init.BorderColour;
            }

            // Growing from / shrinking to no border animates only the thickness, in the visible colour
            // (rather than fading through the "none" colour).
            if (thickness <= 0)
                colour = st.BorderColour.Target;
            else if (st.BorderThickness.Current <= 0)
            {
                st.BorderColour.Owned = true;
                st.BorderColour.Target = colour;
                st.BorderColour.Jump();
            }

            animateValue(st.BorderThickness, thickness, init.BorderThickness, animate, findTransition(st, "border", "border-width"), t);
            animateValue(st.BorderColour, colour, init.BorderColour, animate, findTransition(st, "border", "border-color"), t);

            // Shadow (not animated)
            st.ShadowNeedsMasking = false;
            if (get("box-shadow", out string shadow))
            {
                if (CssValueParser.TryParseBoxShadow(shadow, out var edge))
                {
                    container.EdgeEffect = edge;
                    st.ShadowNeedsMasking = edge.Type != EdgeEffectType.None;
                }
                else invalid("box-shadow", shadow);
            }
            else
                container.EdgeEffect = init.EdgeEffect;

            st.MaskingOverride = get("-osu-masking", out string mask) ? mask.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) : null;

            writeDecorations(container, st, t, force: true);
        }

        /// <summary>
        /// Moves a channel towards a new target, animating when a transition applies. Takes ownership from the initial value on first use.
        /// </summary>
        private static void animateValue<T>(StyleChannel<T> ch, T target, T initial, bool animate, CssTransitionSpec? transition, double t)
        {
            if (!ch.Owned)
            {
                ch.Owned = true;
                ch.Target = ch.Current = initial;
                ch.Transition = null;
            }

            if (EqualityComparer<T>.Default.Equals(ch.Target, target))
                return;

            ch.Target = target;

            if (animate && transition is { } tr && (tr.DurationMs > 0 || tr.DelayMs > 0))
                ch.StartTransition(t, tr.DelayMs, tr.DurationMs, tr.Easing);
            else
                ch.Jump();

            ch.HasWritten = false;
        }

        private static void writeDecorations(Container<Drawable> container, NodeStyleState st, double t, bool force)
        {
            bool any = false;

            if (st.CornerRadius.Owned && (force || st.CornerRadius.IsTransitioning || !st.CornerRadius.HasWritten))
            {
                container.CornerRadius = st.CornerRadius.LastWritten = st.CornerRadius.Evaluate(t);
                st.CornerRadius.HasWritten = true;
                any = true;
            }

            if (st.BorderThickness.Owned && (force || st.BorderThickness.IsTransitioning || !st.BorderThickness.HasWritten))
            {
                container.BorderThickness = st.BorderThickness.LastWritten = st.BorderThickness.Evaluate(t);
                st.BorderThickness.HasWritten = true;
                any = true;
            }

            if (st.BorderColour.Owned && (force || st.BorderColour.IsTransitioning || !st.BorderColour.HasWritten))
            {
                container.BorderColour = st.BorderColour.LastWritten = st.BorderColour.Evaluate(t);
                st.BorderColour.HasWritten = true;
                any = true;
            }

            if (!any)
                return;

            // Masking follows what's currently visible (so a border animating out keeps masking until it's gone).
            container.Masking = st.MaskingOverride
                                ?? (st.Initial.Masking || st.ShadowNeedsMasking
                                                       || st.CornerRadius.Current > 0 || st.BorderThickness.Current > 0);
        }

        private enum AxisMode
        {
            Initial,
            Auto,
            Relative,
            Absolute,
        }

        private void applySizing(DeclarativeNode node, NodeStyleState st, Getter get, bool animate, double t)
        {
            var d = node.Drawable;
            var init = st.Initial;

            // Boxes are leaf fills; text/sprites/icons size themselves. Only real containers can auto-size.
            var autoSizable = d is Container<Drawable> c0 && d is not DeclarativeBox ? c0 : null;

            (AxisMode mode, float value) parse(string prop)
            {
                if (!get(prop, out string v))
                    return (AxisMode.Initial, 0);

                if (!CssValueParser.TryParseLength(v, out var len))
                {
                    nodeWarn(node, $"invalid value for '{prop}': '{v}'");
                    return (AxisMode.Initial, 0);
                }

                if (len.IsAuto)
                {
                    if (autoSizable == null && d is not SpriteText)
                    {
                        nodeWarn(node, $"'{prop}: auto' is not supported on <{node.TagName}>");
                        return (AxisMode.Initial, 0);
                    }

                    return (AxisMode.Auto, 0);
                }

                return (len.IsPercent ? AxisMode.Relative : AxisMode.Absolute, len.Value);
            }

            var (modeX, valueX) = parse("width");
            var (modeY, valueY) = parse("height");

            Axes rel = Axes.None, auto = Axes.None;

            void resolveAxis(Axes axis, AxisMode mode)
            {
                switch (mode)
                {
                    case AxisMode.Initial:
                        rel |= init.RelativeSizeAxes & axis;
                        auto |= init.AutoSizeAxes & axis;
                        break;

                    case AxisMode.Auto:
                        if (autoSizable != null) auto |= axis;
                        break;

                    case AxisMode.Relative:
                        rel |= axis;
                        break;
                }
            }

            resolveAxis(Axes.X, modeX);
            resolveAxis(Axes.Y, modeY);

            try
            {
                // Order matters for osu.Framework's "no axis can be relative and auto at once" rule on the same drawable:
                // drop auto-size axes first, switch relative axes, set sizes, then add auto-size axes.
                if (autoSizable != null)
                    autoSizable.AutoSizeAxes &= auto;

                d.RelativeSizeAxes = rel;

                bool xActive = (auto & Axes.X) == 0 && !(d is SpriteText && modeX is AxisMode.Initial or AxisMode.Auto);
                bool yActive = (auto & Axes.Y) == 0 && !(d is SpriteText && modeY is AxisMode.Initial or AxisMode.Auto);

                updateSizeChannel(st.Width, xActive, modeX == AxisMode.Initial ? init.Size.X : valueX, (rel & Axes.X) != 0, ref st.WidthRelative,
                    animate, findTransition(st, "width", "size"), t);
                updateSizeChannel(st.Height, yActive, modeY == AxisMode.Initial ? init.Size.Y : valueY, (rel & Axes.Y) != 0, ref st.HeightRelative,
                    animate, findTransition(st, "height", "size"), t);

                if (xActive)
                {
                    d.Width = st.Width.LastWritten = st.Width.Evaluate(t);
                    st.Width.HasWritten = true;
                }

                if (yActive)
                {
                    d.Height = st.Height.LastWritten = st.Height.Evaluate(t);
                    st.Height.HasWritten = true;
                }

                if (autoSizable != null)
                    autoSizable.AutoSizeAxes = auto;
            }
            catch (InvalidOperationException ex)
            {
                nodeWarn(node, $"sizing failed: {ex.Message}");
            }

        }

        /// <summary>
        /// Width/height interpolate when a transition is defined and the axis stays in the same mode (absolute or relative);
        /// switching modes (or to/from <c>auto</c>) jumps.
        /// </summary>
        private static void updateSizeChannel(StyleChannel<float> ch, bool active, float target, bool relative, ref bool wasRelative,
                                              bool animate, CssTransitionSpec? transition, double t)
        {
            if (!active)
            {
                ch.Owned = false;
                ch.Transition = null;
                return;
            }

            bool canAnimate = ch.Owned && relative == wasRelative && animate && transition is { } tr && (tr.DurationMs > 0 || tr.DelayMs > 0);
            wasRelative = relative;

            if (!canAnimate)
            {
                ch.Owned = true;
                ch.Target = target;
                ch.Jump();
                return;
            }

            if (ch.Target != target)
            {
                ch.Target = target;
                ch.StartTransition(t, transition!.Value.DelayMs, transition.Value.DurationMs, transition.Value.Easing);
            }
        }

        private void applyBasePosition(DeclarativeNode node, NodeStyleState st, Getter get)
        {
            var init = st.Initial;
            var pos = init.Position;
            var relAxes = init.RelativePositionAxes;

            void axis(string prop, Axes a, ref float component)
            {
                if (!get(prop, out string v))
                    return;

                if (!CssValueParser.TryParseLength(v, out var len) || len.IsAuto)
                {
                    nodeWarn(node, $"invalid value for '{prop}': '{v}'");
                    return;
                }

                component = len.Value;
                relAxes = len.IsPercent ? relAxes | a : relAxes & ~a;
            }

            axis("x", Axes.X, ref pos.X);
            axis("y", Axes.Y, ref pos.Y);

            if (node.Parent?.Drawable is FlowContainer<Drawable> && (st.Owned.Contains("x") || st.Owned.Contains("y")))
                nodeWarn(node, "'x'/'y' have no effect on children of <flow> (the flow positions them); use transform: translate(...)");

            st.BasePosition = pos;
            st.BaseRelativePositionAxes = relAxes;
            st.PositionOwned = st.Owned.Contains("x") || st.Owned.Contains("y") || st.PositionOwned;
            ensureOwned(st.Transform, initialTransform(init));
        }

        #endregion

        #region Animated channels

        private string colourPropertyFor(DeclarativeNode node, Dictionary<string, string> resolved, out string[] transitionNames)
        {
            switch (node.Drawable)
            {
                case DeclarativeBox:
                    transitionNames = new[] { "background", "background-color", "color" };
                    if (resolved.ContainsKey("background")) return "background";
                    if (resolved.ContainsKey("background-color")) return "background-color";
                    return "color";

                case CompositeDrawable:
                    transitionNames = new[] { "-osu-tint", "color" };
                    if (resolved.ContainsKey("background") || resolved.ContainsKey("background-color"))
                        nodeWarn(node, $"'background' only applies to <box>; use '-osu-tint' to tint <{node.TagName}> and its children");
                    return "-osu-tint";

                default:
                    transitionNames = new[] { "color" };
                    return "color";
            }
        }

        private void updateChannels(DeclarativeNode node, NodeStyleState st, Dictionary<string, string> expressions, Dictionary<string, string> resolved,
                                    Dictionary<string, string>? startingResolved, bool animate, double t)
        {
            var init = st.Initial;

            // opacity
            setChannel(st.Opacity, "opacity", expressions, resolved, startingResolved, init.Alpha,
                v => CssValueParser.TryParseFloat(v, out float a) ? Math.Clamp(a, 0f, 1f) : (float?)null,
                findTransition(st, "opacity"), animate, t, node);

            // colour
            string colourProp = colourPropertyFor(node, resolved, out string[] colourTransitionNames);
            setChannel(st.Colour, colourProp, expressions, resolved, startingResolved, init.Colour,
                v => CssValueParser.TryParseColourInfo(v, out var c) ? c : (ColourInfo?)null,
                findTransition(st, colourTransitionNames), animate, t, node);

            // transform
            setChannel(st.Transform, "transform", expressions, resolved, startingResolved, initialTransform(init),
                v => CssValueParser.TryParseTransform(v, out var tf, out _) ? tf : (CssTransformValue?)null,
                findTransition(st, "transform", "translate", "scale", "rotate"), animate, t, node);
        }

        private void setChannel<T>(StyleChannel<T> ch, string prop, Dictionary<string, string> expressions, Dictionary<string, string> resolved,
                                   Dictionary<string, string>? startingResolved, T initial, Func<string, T?> parse, CssTransitionSpec? transition,
                                   bool animate, double t, DeclarativeNode node)
            where T : struct
        {
            bool declared = resolved.TryGetValue(prop, out string? value);
            bool inStartingStyle = startingResolved != null && startingResolved.ContainsKey(prop);

            // A property only named in @starting-style still animates: from its starting value to the initial value.
            if (!declared && !ch.Owned && !inStartingStyle)
                return;

            T target = initial;
            if (declared)
            {
                if (parse(value!) is { } parsed)
                    target = parsed;
                else
                    nodeWarn(node, $"invalid value for '{prop}': '{value}'");
            }

            string? expression = declared ? expressions[prop] : null;
            bool expressionChanged = !ch.Owned || !string.Equals(expression, ch.TargetExpression, StringComparison.Ordinal);

            bool firstOwn = !ch.Owned;
            ch.Owned = true;
            ch.Target = target;
            ch.TargetExpression = expression;

            if (firstOwn)
            {
                // Start from the drawable's initial value (or the @starting-style value) the first time CSS takes over.
                ch.Current = initial;
                ch.Transition = null;
            }

            if (startingResolved != null && startingResolved.TryGetValue(prop, out string? startValue) && parse(startValue) is { } startParsed)
            {
                ch.Current = startParsed;
                ch.Transition = null;
                ch.HasWritten = false;
                expressionChanged = true;
            }

            if (!expressionChanged)
                return;

            if (animate && transition is { } tr && (tr.DurationMs > 0 || tr.DelayMs > 0))
                ch.StartTransition(t, tr.DelayMs, tr.DurationMs, tr.Easing);
            else
                ch.Jump();
        }

        /// <summary>
        /// Takes ownership of a channel that CSS hasn't declared yet (e.g. for <c>display</c>, <c>x</c>/<c>y</c> or a keyframe
        /// animation), starting from the drawable's initial value.
        /// </summary>
        private static void ensureOwned<T>(StyleChannel<T> ch, T initial)
        {
            if (!ch.Owned)
            {
                ch.Owned = true;
                ch.Target = ch.Current = initial;
                ch.TargetExpression = null;
                ch.Transition = null;
            }

            ch.HasWritten = false;
        }

        private static CssTransformValue initialTransform(InitialDrawableValues init)
            => new(Vector2.Zero, Vector2.Zero, init.Scale, init.Rotation, init.Shear);

        private void refreshLiveTargets(DeclarativeNode node, NodeStyleState st)
        {
            var liveResolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string prop in st.LiveProperties)
            {
                if (st.Expressions.TryGetValue(prop, out string? expr))
                    liveResolved[prop] = evaluateExpression(expr);
            }

            bool staticLive = false;
            foreach (var (prop, value) in liveResolved)
            {
                node.ComputedDeclarations[prop] = value;

                switch (prop)
                {
                    case "opacity":
                        if (CssValueParser.TryParseFloat(value, out float a))
                            st.Opacity.Target = Math.Clamp(a, 0f, 1f);
                        break;

                    case "transform":
                        if (CssValueParser.TryParseTransform(value, out var tf, out _))
                            st.Transform.Target = tf;
                        break;

                    case "color":
                    case "background":
                    case "background-color":
                    case "-osu-tint":
                        if (CssValueParser.TryParseColourInfo(value, out var c))
                            st.Colour.Target = c;
                        break;

                    default:
                        if (!prop.StartsWith("transition", StringComparison.Ordinal) && prop != "animation")
                            staticLive = true;
                        break;
                }
            }

            if (staticLive)
            {
                var all = new Dictionary<string, string>(node.ComputedDeclarations, StringComparer.OrdinalIgnoreCase);
                applyStatic(node, st, all, animate: false, now);
            }
        }

        private void tickNode(DeclarativeNode node, NodeStyleState st, double t, bool refreshLive)
        {
            if (refreshLive)
                refreshLiveTargets(node, st);

            advanceAnimation(node, st, t);
            writeChannels(node, st, t);
        }

        private void writeChannels(DeclarativeNode node, NodeStyleState st, double t)
        {
            var d = node.Drawable;
            if (d.IsDisposed)
                return;

            if (st.Opacity.Owned)
            {
                float alpha = st.Opacity.Evaluate(t);
                if (st.DisplayNone) alpha = 0;

                if (!st.Opacity.HasWritten || st.Opacity.LastWritten != alpha)
                {
                    d.Alpha = alpha;
                    st.Opacity.LastWritten = alpha;
                    st.Opacity.HasWritten = true;
                }
            }

            if (st.Colour.Owned)
            {
                var colour = st.Colour.Evaluate(t);

                if (!st.Colour.HasWritten || !st.Colour.LastWritten.Equals(colour))
                {
                    if (d is DeclarativeBox box)
                        box.SetTintColour(colour);
                    else
                        d.Colour = colour;

                    st.Colour.LastWritten = colour;
                    st.Colour.HasWritten = true;
                }
            }

            if (st.Width.Owned && (st.Width.IsTransitioning || !st.Width.HasWritten))
            {
                float w = st.Width.Evaluate(t);
                if (!st.Width.HasWritten || st.Width.LastWritten != w)
                {
                    d.Width = st.Width.LastWritten = w;
                    st.Width.HasWritten = true;
                }
            }

            if (st.Height.Owned && (st.Height.IsTransitioning || !st.Height.HasWritten))
            {
                float h = st.Height.Evaluate(t);
                if (!st.Height.HasWritten || st.Height.LastWritten != h)
                {
                    d.Height = st.Height.LastWritten = h;
                    st.Height.HasWritten = true;
                }
            }

            if (d is Container<Drawable> decorated)
                writeDecorations(decorated, st, t, force: false);

            if (st.Transform.Owned)
            {
                var tf = st.Transform.Evaluate(t);
                bool changed = !st.Transform.HasWritten || st.Transform.LastWritten != tf || tf.TranslatePercent != Vector2.Zero;

                if (changed)
                {
                    applyTransform(node, st, tf);
                    st.Transform.LastWritten = tf;
                    st.Transform.HasWritten = true;
                }
            }
        }

        private static void applyTransform(DeclarativeNode node, NodeStyleState st, CssTransformValue tf)
        {
            var d = node.Drawable;

            var translate = tf.Translate + tf.TranslatePercent * d.DrawSize;

            // Use the DOM parent's drawable: Drawable.Parent isn't assigned until the drawable is loaded.
            var parentDrawable = node.Parent?.Drawable;

            if (parentDrawable is IDeclarativeChildTranslateHost translateHost)
            {
                // Flow children are positioned by the flow; the translation is applied on top of the layout (as in CSS).
                translateHost.SetChildTranslate(d, translate);
            }
            else
            {
                var basePos = st.BasePosition;
                var relAxes = st.BaseRelativePositionAxes;
                var parentSize = (parentDrawable as CompositeDrawable)?.ChildSize ?? Vector2.One;

                var pos = basePos;
                pos.X += (relAxes & Axes.X) != 0 ? (parentSize.X > 0 ? translate.X / parentSize.X : 0) : translate.X;
                pos.Y += (relAxes & Axes.Y) != 0 ? (parentSize.Y > 0 ? translate.Y / parentSize.Y : 0) : translate.Y;

                if (d.RelativePositionAxes != relAxes)
                    d.RelativePositionAxes = relAxes;

                d.Position = pos;
            }

            d.Scale = tf.Scale;
            d.Rotation = tf.RotationDeg;
            d.Shear = tf.Shear;
        }

        #endregion

        #region Keyframe animations

        private void updateAnimation(DeclarativeNode node, NodeStyleState st, Dictionary<string, string> resolved, double t)
        {
            if (!resolved.TryGetValue("animation", out string? animStr)
                || !CssValueParser.TryParseAnimation(animStr, out var spec))
            {
                if (st.Animation != null)
                    stopAnimation(st);
                return;
            }

            if (st.Animation != null && st.Animation.Signature == animStr)
                return;

            if (!keyframes.TryGetValue(spec.Name, out var kf) || kf.Stops.Count == 0)
            {
                nodeWarn(node, $"@keyframes '{spec.Name}' not found");
                if (st.Animation != null)
                    stopAnimation(st);
                return;
            }

            if (spec.DurationMs <= 0)
            {
                if (st.Animation != null)
                    stopAnimation(st);
                return;
            }

            var anim = new AnimationState
            {
                Signature = animStr,
                Spec = spec,
                Keyframes = kf,
                StartTime = t,
            };

            foreach (var stop in kf.Stops)
            {
                foreach (var decl in stop.Declarations)
                {
                    string prop = normaliseAnimatedProperty(node, decl.Property);
                    if (prop.Length == 0)
                    {
                        nodeWarn(node, $"@keyframes '{kf.Name}': '{decl.Property}' cannot be animated");
                        continue;
                    }

                    if (!anim.Tracks.TryGetValue(prop, out var track))
                        anim.Tracks[prop] = track = new KeyframeTrack();

                    string expr = CssValueParser.SubstituteVariables(decl.Value, name => node.CustomProperties.TryGetValue(name, out string? v) ? v : null,
                        liveEngineVars.Keys as ICollection<string>, out _);
                    track.Stops.Add((stop.Progress, expr));
                }
            }

            if (anim.Tracks.ContainsKey("opacity")) ensureOwned(st.Opacity, st.Initial.Alpha);
            if (anim.Tracks.ContainsKey("colour")) ensureOwned(st.Colour, st.Initial.Colour);
            if (anim.Tracks.ContainsKey("transform")) ensureOwned(st.Transform, initialTransform(st.Initial));

            st.Animation = anim;
            advanceAnimation(node, st, t);
        }

        private static string normaliseAnimatedProperty(DeclarativeNode node, string prop) => prop.ToLowerInvariant() switch
        {
            "opacity" => "opacity",
            "transform" => "transform",
            "color" or "background" or "background-color" or "-osu-tint" => "colour",
            _ => string.Empty,
        };

        private static void stopAnimation(NodeStyleState st)
        {
            st.Animation = null;
            st.Opacity.HasAnimationOverride = false;
            st.Colour.HasAnimationOverride = false;
            st.Transform.HasAnimationOverride = false;

            // Force the base values to be written back.
            st.Opacity.HasWritten = st.Colour.HasWritten = st.Transform.HasWritten = false;
        }

        private void advanceAnimation(DeclarativeNode node, NodeStyleState st, double t)
        {
            var anim = st.Animation;
            if (anim == null || anim.Finished)
                return;

            var spec = anim.Spec;
            double local = t - anim.StartTime - spec.DelayMs;
            double? progress = null; // null => no override this frame

            if (local < 0)
            {
                if (spec.FillBackwards)
                    progress = directedProgress(spec, 0, 0);
            }
            else
            {
                double iterationFloat = local / spec.DurationMs;

                if (iterationFloat >= spec.IterationCount)
                {
                    if (spec.FillForwards)
                    {
                        double lastIteration = Math.Max(0, Math.Ceiling(spec.IterationCount) - 1);
                        double endFraction = spec.IterationCount - Math.Floor(spec.IterationCount);
                        progress = directedProgress(spec, (int)lastIteration, endFraction == 0 ? 1 : endFraction);
                    }

                    anim.Finished = true;
                }
                else
                {
                    int iteration = (int)Math.Floor(iterationFloat);
                    progress = directedProgress(spec, iteration, iterationFloat - iteration);
                }
            }

            applyAnimationProgress(node, st, anim, progress);

            if (anim.Finished && !spec.FillForwards)
                stopAnimation(st);
        }

        private static double directedProgress(CssAnimationSpec spec, int iteration, double fraction)
        {
            bool reverse = spec.Direction switch
            {
                CssAnimationDirection.Reverse => true,
                CssAnimationDirection.Alternate => iteration % 2 == 1,
                CssAnimationDirection.AlternateReverse => iteration % 2 == 0,
                _ => false,
            };

            return reverse ? 1 - fraction : fraction;
        }

        private void applyAnimationProgress(DeclarativeNode node, NodeStyleState st, AnimationState anim, double? progress)
        {
            if (progress == null)
            {
                st.Opacity.HasAnimationOverride = st.Colour.HasAnimationOverride = st.Transform.HasAnimationOverride = false;
                return;
            }

            float p = (float)progress.Value;

            foreach (var (prop, track) in anim.Tracks)
            {
                switch (prop)
                {
                    case "opacity":
                        st.Opacity.AnimationOverride = sampleTrack(track, p, anim.Spec.Easing, st.Opacity.Current,
                            v => CssValueParser.TryParseFloat(v, out float a) ? Math.Clamp(a, 0f, 1f) : (float?)null, (a, b, k) => a + (b - a) * k);
                        st.Opacity.HasAnimationOverride = true;
                        break;

                    case "colour":
                        st.Colour.AnimationOverride = sampleTrack(track, p, anim.Spec.Easing, st.Colour.Current,
                            v => CssValueParser.TryParseColourInfo(v, out var c) ? c : (ColourInfo?)null,
                            (a, b, k) => osu.Framework.Utils.Interpolation.ValueAt(k, a, b, 0, 1));
                        st.Colour.HasAnimationOverride = true;
                        break;

                    case "transform":
                        st.Transform.AnimationOverride = sampleTrack(track, p, anim.Spec.Easing, st.Transform.Current,
                            v => CssValueParser.TryParseTransform(v, out var tf, out _) ? tf : (CssTransformValue?)null, CssTransformValue.Lerp);
                        st.Transform.HasAnimationOverride = true;
                        break;
                }
            }
        }

        /// <summary>
        /// Samples a keyframe track. Missing 0%/100% keyframes use the element's un-animated value, as in CSS.
        /// The timing function applies per keyframe interval.
        /// </summary>
        private T sampleTrack<T>(KeyframeTrack track, float p, Easing easing, T baseValue, Func<string, T?> parse, Func<T, T, float, T> lerp)
            where T : struct
        {
            float prevOffset = 0;
            T prevValue = baseValue;

            foreach (var (offset, expr) in track.Stops)
            {
                T value = parse(evaluateExpression(expr)) ?? baseValue;

                if (p <= offset)
                {
                    float span = offset - prevOffset;
                    float k = span <= 1e-6f ? 1 : (p - prevOffset) / span;
                    k = (float)osu.Framework.Utils.Interpolation.ApplyEasing(easing, Math.Clamp(k, 0, 1));
                    return lerp(prevValue, value, k);
                }

                prevOffset = offset;
                prevValue = value;
            }

            // After the last keyframe: interpolate towards the base value at 100%.
            float tailSpan = 1 - prevOffset;
            float tk = tailSpan <= 1e-6f ? 1 : (p - prevOffset) / tailSpan;
            tk = (float)osu.Framework.Utils.Interpolation.ApplyEasing(easing, Math.Clamp(tk, 0, 1));
            return lerp(prevValue, baseValue, tk);
        }

        #endregion

        #region Selector matching

        public static bool MatchesSelector(DeclarativeNode node, CssSelector selector)
        {
            if (selector.Chain.Count == 0 || selector.Error != null)
                return false;

            return matchChain(node, selector.Chain, selector.Chain.Count - 1);
        }

        private static bool matchChain(DeclarativeNode node, List<CssSimpleSelector> chain, int index)
        {
            var simple = chain[index];
            var host = node;

            if (simple.PartName != null)
            {
                // `Component[...]:state::part(name):part-state` — the part must be named `name`, carry the part states,
                // and its owning component must match the rest of the compound.
                if (!string.Equals(node.PartName, simple.PartName, StringComparison.OrdinalIgnoreCase))
                    return false;

                if ((node.PseudoStates & simple.PartRequiredStates) != simple.PartRequiredStates)
                    return false;

                if (node.OwnerComponent == null)
                    return false;

                host = node.OwnerComponent;
            }

            if (!matchesCompound(host, simple))
                return false;

            if (index == 0)
                return true;

            switch (simple.CombinatorFromPrevious)
            {
                case CssCombinator.Child:
                    return host.Parent != null && matchChain(host.Parent, chain, index - 1);

                case CssCombinator.AdjacentSibling:
                {
                    var prev = previousSibling(host);
                    return prev != null && matchChain(prev, chain, index - 1);
                }

                case CssCombinator.GeneralSibling:
                {
                    for (var prev = previousSibling(host); prev != null; prev = previousSibling(prev))
                    {
                        if (matchChain(prev, chain, index - 1))
                            return true;
                    }

                    return false;
                }

                default:
                    for (var ancestor = host.Parent; ancestor != null; ancestor = ancestor.Parent)
                    {
                        if (matchChain(ancestor, chain, index - 1))
                            return true;
                    }

                    return false;
            }
        }

        private static DeclarativeNode? previousSibling(DeclarativeNode node)
        {
            DeclarativeNode? prev = null;
            foreach (var s in node.LayoutSiblings())
            {
                if (s == node)
                    return prev;

                prev = s;
            }

            return null;
        }

        private static bool matchesCompound(DeclarativeNode node, CssSimpleSelector simple)
        {
            if (simple.IsRoot && node.Parent != null)
                return false;

            if (!simple.IsUniversal && !string.IsNullOrEmpty(simple.TagName)
                                    && !string.Equals(node.TagName, simple.TagName, StringComparison.OrdinalIgnoreCase))
                return false;

            if ((node.PseudoStates & simple.RequiredStates) != simple.RequiredStates)
                return false;

            if (simple.Id != null && (!node.Attributes.TryGetValue("id", out string? id) || !string.Equals(id, simple.Id, StringComparison.Ordinal)))
                return false;

            for (int i = 0; i < simple.Classes.Count; i++)
            {
                if (!node.Classes.Contains(simple.Classes[i]))
                    return false;
            }

            for (int i = 0; i < simple.Attributes.Count; i++)
            {
                var matcher = simple.Attributes[i];
                node.Attributes.TryGetValue(matcher.Name, out string? actual);
                if (!matcher.Matches(actual))
                    return false;
            }

            if (simple.Structural != CssStructuralPseudo.None && !matchesStructural(node, simple.Structural))
                return false;

            if (simple.Nth.Count > 0 && !matchesNth(node, simple.Nth))
                return false;

            foreach (var neg in simple.Negations)
            {
                if (matchesCompound(node, neg))
                    return false;
            }

            return true;
        }

        private static bool matchesNth(DeclarativeNode node, List<CssNthConstraint> constraints)
        {
            int position = 0, count = 0;

            if (node.Parent == null)
                position = count = 1;
            else
            {
                foreach (var s in node.LayoutSiblings())
                {
                    count++;
                    if (s == node)
                        position = count;
                }
            }

            if (position == 0)
                return false;

            foreach (var c in constraints)
            {
                if (!c.Matches(c.FromEnd ? count - position + 1 : position))
                    return false;
            }

            return true;
        }

        private static bool matchesStructural(DeclarativeNode node, CssStructuralPseudo structural)
        {
            if ((structural & CssStructuralPseudo.Empty) != 0 && (node.Children.Count > 0 || !string.IsNullOrEmpty(node.TextContent)))
                return false;

            if ((structural & (CssStructuralPseudo.FirstChild | CssStructuralPseudo.LastChild | CssStructuralPseudo.OnlyChild)) == 0)
                return true;

            DeclarativeNode? first = null, last = null;
            foreach (var s in node.LayoutSiblings())
            {
                first ??= s;
                last = s;
            }

            if (node.Parent == null)
                first = last = node;

            if ((structural & CssStructuralPseudo.FirstChild) != 0 && first != node) return false;
            if ((structural & CssStructuralPseudo.LastChild) != 0 && last != node) return false;
            if ((structural & CssStructuralPseudo.OnlyChild) != 0 && (first != node || last != node)) return false;

            return true;
        }

        #endregion

        #region Diagnostics

        private void nodeWarn(DeclarativeNode node, string message)
        {
            if (!node.StyleWarnings.Contains(message))
                node.StyleWarnings.Add(message);

            warn($"<{node.TagName}{(node.PartName != null ? $" part=\"{node.PartName}\"" : string.Empty)}>: {message}");
        }

        private void warn(string message)
        {
            if (!warningSet.Add(message))
                return;

            if (warnings.Count < 500)
                warnings.Add(message);

            Logger.Log($"[DeclarativeUI] CSS: {message}", LoggingTarget.Runtime, LogLevel.Debug);
            WarningRaised?.Invoke(message);
        }

        #endregion
    }
}
