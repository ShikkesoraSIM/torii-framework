// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Linq;
using NUnit.Framework;
using osu.Framework.Extensions.EnumExtensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Declarative;
using osu.Framework.Graphics.Declarative.Css;
using osu.Framework.Graphics.Declarative.Primitives;
using osuTK;
using osuTK.Graphics;

namespace osu.Framework.Tests.Declarative
{
    [TestFixture]
    public class DeclarativeCssTest
    {
        private double time;

        private CssEngine createEngine(string css)
        {
            time = 0;
            var engine = new CssEngine { TimeSource = () => time };
            engine.SetStylesheets(new[] { CssParser.Parse(css, "test.css") });
            return engine;
        }

        private static DeclarativeNode component(string tag) => new DeclarativeNode(tag, new DeclarativeContainer(), isCustomComponent: true);

        private static DeclarativeNode part(DeclarativeNode parent, string partName, Drawable? drawable = null)
        {
            drawable ??= new DeclarativeBox();
            var node = new DeclarativeNode("box", drawable) { PartName = partName };
            if (drawable is IDeclarativeNodeHost host)
                host.Node = node;
            parent.InsertChild(parent.Children.Count, node);
            return node;
        }

        [Test]
        public void TestUndeclaredPropertiesResetToInitial()
        {
            var engine = createEngine(@"
                B { transform: skewX(10deg); border-radius: 8px; }
                B:hover { transform: skewX(10deg) scale(1.2); }");

            var b = component("B");
            engine.ApplySubtree(b, animate: false);
            var d = (DeclarativeContainer)b.Drawable;
            Assert.That(d.CornerRadius, Is.EqualTo(8f));
            Assert.That(d.Masking, Is.True);

            b.SetPseudoState(StylePseudoState.Hover, true);
            engine.ApplySubtree(b, animate: false);
            Assert.That(d.Scale.X, Is.EqualTo(1.2f).Within(0.001f));

            // Leaving :hover must drop the scale even though the base rule only names skewX().
            b.SetPseudoState(StylePseudoState.Hover, false);
            engine.ApplySubtree(b, animate: false);
            Assert.That(d.Scale.X, Is.EqualTo(1f).Within(0.001f));
            Assert.That(d.Shear.X, Is.Not.EqualTo(0f));

            // Hot reload removes border-radius entirely => back to the initial (unmasked) state.
            engine.SetStylesheets(new[] { CssParser.Parse("B { }") });
            engine.ApplySubtree(b, animate: false);
            Assert.That(d.CornerRadius, Is.EqualTo(0f));
            Assert.That(d.Masking, Is.False);
            Assert.That(d.Shear.X, Is.EqualTo(0f));
        }

        [Test]
        public void TestStartingStyleTransitionsToTarget()
        {
            var engine = createEngine(@"
                B { opacity: 1; transition: opacity 100ms linear, transform 100ms linear; }
                @starting-style { B { opacity: 0; transform: translateX(-20px) scale(0.5); } }");

            var b = component("B");
            engine.ApplySubtree(b, animate: true);
            Assert.That(b.Drawable.Alpha, Is.EqualTo(0f).Within(0.001f));
            Assert.That(b.Drawable.Scale.X, Is.EqualTo(0.5f).Within(0.001f));

            time = 50;
            engine.Update();
            Assert.That(b.Drawable.Alpha, Is.EqualTo(0.5f).Within(0.01f));

            time = 200;
            engine.Update();
            Assert.That(b.Drawable.Alpha, Is.EqualTo(1f).Within(0.001f));
            Assert.That(b.Drawable.Scale.X, Is.EqualTo(1f).Within(0.001f));
            Assert.That(b.Drawable.X, Is.EqualTo(0f).Within(0.001f));
        }

        [Test]
        public void TestWidthTransitions()
        {
            var engine = createEngine(@"
                B { width: 100px; height: 50px; transition: width 100ms linear; }
                B:hover { width: 200px; }");

            var b = component("B");
            engine.ApplySubtree(b, animate: true);
            Assert.That(b.Drawable.Width, Is.EqualTo(100f));

            b.SetPseudoState(StylePseudoState.Hover, true);
            engine.ApplySubtree(b, animate: true);

            time = 50;
            engine.Update();
            Assert.That(b.Drawable.Width, Is.EqualTo(150f).Within(0.5f));
            Assert.That(b.Drawable.Height, Is.EqualTo(50f));

            time = 200;
            engine.Update();
            Assert.That(b.Drawable.Width, Is.EqualTo(200f));

            // Switching to auto jumps (sizes can't interpolate into auto-sizing).
            engine.SetStylesheets(new[] { CssParser.Parse("B { width: auto; height: 50px; transition: width 100ms linear; }") });
            engine.ApplySubtree(b, animate: true);
            Assert.That(((DeclarativeContainer)b.Drawable).AutoSizeAxes, Is.EqualTo(Axes.X));
        }

        [Test]
        public void TestBorderTransitions()
        {
            var engine = createEngine(@"
                B { border-radius: 10px; border: none; transition: border 500ms linear; }
                B:hover { border: 6px solid #ff0000; }");

            var b = component("B");
            var d = (DeclarativeContainer)b.Drawable;
            engine.ApplySubtree(b, animate: true);
            Assert.That(d.BorderThickness, Is.EqualTo(0f));
            Assert.That(d.CornerRadius, Is.EqualTo(10f));

            b.SetPseudoState(StylePseudoState.Hover, true);
            engine.ApplySubtree(b, animate: true);

            time = 250;
            engine.Update();
            Assert.That(d.BorderThickness, Is.EqualTo(3f).Within(0.01f));
            // Appearing from `none`, the border keeps its visible colour and only grows.
            Assert.That(d.BorderColour.TopLeft.Linear.R, Is.EqualTo(1f).Within(0.01f));
            Assert.That(d.BorderColour.TopLeft.Linear.A, Is.EqualTo(1f).Within(0.01f));
            Assert.That(d.Masking, Is.True);

            time = 600;
            engine.Update();
            Assert.That(d.BorderThickness, Is.EqualTo(6f));

            // Leaving hover shrinks it back in the same colour.
            b.SetPseudoState(StylePseudoState.Hover, false);
            engine.ApplySubtree(b, animate: true);
            time = 850;
            engine.Update();
            Assert.That(d.BorderThickness, Is.EqualTo(3f).Within(0.01f));
            Assert.That(d.BorderColour.TopLeft.Linear.R, Is.EqualTo(1f).Within(0.01f));

            time = 1200;
            engine.Update();
            Assert.That(d.BorderThickness, Is.EqualTo(0f));
        }

        [Test]
        public void TestTransitionsMergePerPropertyAcrossRules()
        {
            // The base stylesheet declares width transitions on more specific selectors; a skin adds a border transition on a
            // less specific one. Merging per property keeps both (plain CSS would drop the skin's `border` entry on hover).
            time = 0;
            var engine = new CssEngine { TimeSource = () => time };
            engine.SetStylesheets(new[]
            {
                CssParser.Parse(@"
                    C::part(bg) { width: 100px; transition: width 500ms out-expo; }
                    C[state=""expanded""]:hover::part(bg) { width: 150px; transition: width 500ms linear; }", "base.css"),
                CssParser.Parse(@"
                    C::part(bg) { border: none; transition: border 500ms linear; }
                    C:hover::part(bg) { border: 6px solid #ff0000; }", "skin.css"),
            });

            var c = component("C");
            c.Attributes["state"] = "expanded";
            var bg = part(c, "bg", new DeclarativeContainer());
            engine.ApplySubtree(c, animate: true);

            c.SetPseudoState(StylePseudoState.Hover, true);
            engine.ApplySubtree(c, animate: true);

            Assert.That(bg.ActiveTransitions.Select(t => t.Property), Is.EquivalentTo(new[] { "width", "border" }));
            Assert.That(bg.ActiveTransitions.Single(t => t.Property == "width").Easing, Is.EqualTo(Easing.None), "the more specific width entry wins");

            time = 250;
            engine.Update();
            var d = (DeclarativeContainer)bg.Drawable;
            Assert.That(d.BorderThickness, Is.EqualTo(3f).Within(0.01f));
            Assert.That(d.Width, Is.EqualTo(125f).Within(0.5f));
        }

        [Test]
        public void TestTransitionNoneClearsMergedEntries()
        {
            var engine = createEngine(@"
                B { transition: opacity 100ms linear, transform 100ms linear; }
                B:hover { transition: none; }");

            var b = component("B");
            b.SetPseudoState(StylePseudoState.Hover, true);
            engine.ApplySubtree(b, animate: false);
            Assert.That(b.ActiveTransitions, Is.Empty);
        }

        [Test]
        public void TestDisplayNoneRestoresAlpha()
        {
            var engine = createEngine("B { display: none; }");
            var b = component("B");
            engine.ApplySubtree(b, animate: false);
            Assert.That(b.Drawable.Alpha, Is.EqualTo(0f));

            engine.SetStylesheets(new[] { CssParser.Parse("B { }") });
            engine.ApplySubtree(b, animate: false);
            Assert.That(b.Drawable.Alpha, Is.EqualTo(1f));
            Assert.That(b.Drawable.BypassAutoSizeAxes, Is.EqualTo(Axes.None));
        }

        [Test]
        public void TestLiveVariablesComposeWithTransitions()
        {
            var engine = createEngine(@"
                B { transform: scale(calc(1 + var(--beat-kick))); transition: transform 100ms linear; }
                B:hover { transform: scale(calc(2 + var(--beat-kick))); }");

            var b = component("B");
            engine.SetLiveEngineVariable("--beat-kick", 0);
            engine.ApplySubtree(b, animate: true);
            Assert.That(b.Drawable.Scale.X, Is.EqualTo(1f).Within(0.001f));

            b.SetPseudoState(StylePseudoState.Hover, true);
            engine.ApplySubtree(b, animate: true);

            time = 50;
            engine.SetLiveEngineVariable("--beat-kick", 1);
            engine.Update();

            // Halfway from 1 towards the *moving* target (2 + 1 = 3).
            Assert.That(b.Drawable.Scale.X, Is.EqualTo(2f).Within(0.01f));

            time = 150;
            engine.Update();
            Assert.That(b.Drawable.Scale.X, Is.EqualTo(3f).Within(0.001f));

            // Live updates alone never start a new transition.
            engine.SetLiveEngineVariable("--beat-kick", 0.5f);
            engine.Update();
            Assert.That(b.Drawable.Scale.X, Is.EqualTo(2.5f).Within(0.001f));
        }

        [Test]
        public void TestLiveVariablesThroughCustomProperties()
        {
            var engine = createEngine(@"
                :root { --pulse: calc(var(--beat-kick) * 0.5); }
                B { transform: scale(calc(1 + var(--pulse))); }");

            var b = component("B");
            engine.SetLiveEngineVariable("--beat-kick", 0);
            engine.ApplySubtree(b, animate: false);
            Assert.That(b.UsesLiveEngineVars, Is.True);

            engine.SetLiveEngineVariable("--beat-kick", 1);
            engine.Update();
            Assert.That(b.Drawable.Scale.X, Is.EqualTo(1.5f).Within(0.001f));
        }

        [Test]
        public void TestKeyframesStopWhenRemoved()
        {
            var engine = createEngine(@"
                @keyframes pulse { from { opacity: 1; } to { opacity: 0; } }
                B { animation: pulse 1s infinite linear; }");

            var b = component("B");
            engine.ApplySubtree(b, animate: true);

            time = 500;
            engine.Update();
            Assert.That(b.Drawable.Alpha, Is.EqualTo(0.5f).Within(0.01f));

            engine.SetStylesheets(new[] { CssParser.Parse("B { }") });
            engine.ApplySubtree(b, animate: true);
            time = 700;
            engine.Update();
            Assert.That(b.Drawable.Alpha, Is.EqualTo(1f).Within(0.001f));
        }

        [Test]
        public void TestPartStatesApplyToThePart()
        {
            var engine = createEngine(@"
                C::part(p):hover { opacity: 0.3; }
                C:hover::part(q) { opacity: 0.6; }");

            var c = component("C");
            var p = part(c, "p");
            var q = part(c, "q");
            engine.ApplySubtree(c, animate: false);

            p.SetPseudoState(StylePseudoState.Hover, true);
            engine.ApplySubtree(c, animate: false);
            Assert.That(p.Drawable.Alpha, Is.EqualTo(0.3f).Within(0.001f));
            Assert.That(q.Drawable.Alpha, Is.EqualTo(1f));

            c.SetPseudoState(StylePseudoState.Hover, true);
            engine.ApplySubtree(c, animate: false);
            Assert.That(q.Drawable.Alpha, Is.EqualTo(0.6f).Within(0.001f));
        }

        [Test]
        public void TestHoverPropagatesToAncestors()
        {
            var c = component("C");
            var inner = part(c, "p");

            ((IDeclarativeDrawable)inner.Drawable).OnClickAction = () => { };
            DeclarativeInteraction.OnHover((IDeclarativeDrawable)inner.Drawable);

            Assert.That(inner.PseudoStates.HasFlagFast(StylePseudoState.Hover), Is.True);
            Assert.That(c.PseudoStates.HasFlagFast(StylePseudoState.Hover), Is.True);

            DeclarativeInteraction.OnHoverLost((IDeclarativeDrawable)inner.Drawable);
            Assert.That(c.PseudoStates.HasFlagFast(StylePseudoState.Hover), Is.False);
        }

        [Test]
        public void TestUnsupportedSelectorsAreDroppedNotWidened()
        {
            var sheet = CssParser.Parse("B:focus-visible { opacity: 0.2; } B::before { opacity: 0.1; }");
            Assert.That(sheet.Rules, Is.Empty);
            Assert.That(sheet.ParseWarnings.Count, Is.EqualTo(2));

            var engine = createEngine("B:focus-visible { opacity: 0.2; }");
            var b = component("B");
            engine.ApplySubtree(b, animate: false);
            Assert.That(b.Drawable.Alpha, Is.EqualTo(1f));
            Assert.That(engine.Warnings, Is.Not.Empty);
        }

        [Test]
        public void TestSiblingAndNegationSelectors()
        {
            var engine = createEngine(@"
                box + box { opacity: 0.5; }
                box:not([part=""a""]):last-child { -osu-tint: #ff0000; background: #00ff00; }");

            var c = component("C");
            var a = part(c, "a");
            var b = part(c, "b");
            var last = part(c, "c");
            engine.ApplySubtree(c, animate: false);

            Assert.That(a.Drawable.Alpha, Is.EqualTo(1f));
            Assert.That(b.Drawable.Alpha, Is.EqualTo(0.5f));
            Assert.That(((DeclarativeBox)last.Drawable).TintColour.TopLeft.Linear.R, Is.LessThan(0.1f), "last non-'a' box is green");
            Assert.That(((DeclarativeBox)b.Drawable).TintColour.TopLeft.Linear.R, Is.EqualTo(1f), "middle box keeps its white fill");
        }

        [Test]
        public void TestNthChildSelectors()
        {
            var engine = createEngine(@"
                box:nth-child(2) { opacity: 0.2; }
                box:nth-last-child(1) { opacity: 0.4; }
                box:nth-child(odd):not(:nth-last-child(1)) { -osu-blending: additive; }
                box:nth-child(-n+2) { -osu-fill-mode: fit; }");

            var c = component("C");
            var boxes = Enumerable.Range(0, 5).Select(i => part(c, $"b{i}")).ToArray();
            engine.ApplySubtree(c, animate: false);

            Assert.That(boxes.Select(b => b.Drawable.Alpha), Is.EqualTo(new[] { 1f, 0.2f, 1f, 1f, 0.4f }));
            Assert.That(boxes.Select(b => b.Drawable.Blending == BlendingParameters.Additive), Is.EqualTo(new[] { true, false, true, false, false }));
            Assert.That(boxes.Select(b => b.Drawable.FillMode == FillMode.Fit), Is.EqualTo(new[] { true, true, false, false, false }));
        }

        [Test]
        public void TestImportantWins()
        {
            var engine = createEngine("C::part(p) { opacity: 0.4 !important; } C::part(p):hover { opacity: 0.9; }");
            var c = component("C");
            var p = part(c, "p");
            p.SetPseudoState(StylePseudoState.Hover, true);
            engine.ApplySubtree(c, animate: false);
            Assert.That(p.Drawable.Alpha, Is.EqualTo(0.4f).Within(0.001f));
        }

        [Test]
        public void TestCustomPropertiesResolveAtDeclarationSite()
        {
            var engine = createEngine(@"
                C { --i: 1; --delay: calc(var(--i) * 10ms); }
                C::part(p) { --i: 5; transition: opacity 100ms; transition-delay: var(--delay); }");

            var c = component("C");
            var p = part(c, "p");
            engine.ApplySubtree(c, animate: false);

            // --delay was computed on C (with --i = 1) and inherited, so the part's own --i doesn't change it.
            Assert.That(p.ActiveTransitions.Single().DelayMs, Is.EqualTo(10));
        }

        [Test]
        public void TestValueParsing()
        {
            Assert.That(CssValueParser.EvaluateMathFunctions("calc(100% - 20px)"), Is.EqualTo("calc(100% - 20px)"), "mixed units must not silently compute");
            Assert.That(CssValueParser.EvaluateMathFunctions("calc(2 * 35ms)"), Is.EqualTo("70ms"));
            Assert.That(CssValueParser.EvaluateMathFunctions("translateX(calc(1.5 * 10px)) scale(max(1, 2))"), Is.EqualTo("translateX(15px) scale(2)"));

            Assert.That(CssValueParser.TryParseColor4("rebeccapurple", out var purple), Is.True);
            Assert.That(purple.R, Is.EqualTo(102 / 255f).Within(0.001f));
            Assert.That(CssValueParser.TryParseColor4("rgb(255 0 0 / 50%)", out var red), Is.True);
            Assert.That(red.A, Is.EqualTo(0.5f).Within(0.001f));
            Assert.That(CssValueParser.TryParseColor4("notacolor", out _), Is.False);

            Assert.That(CssValueParser.TryParseColourInfo("linear-gradient(to left, #ff0000, #0000ff)", out ColourInfo grad), Is.True);
            Assert.That(grad.TopLeft.Linear.B, Is.GreaterThan(grad.TopLeft.Linear.R), "'to left' starts on the right");
            Assert.That(CssValueParser.TryParseColourInfo("linear-gradient(#fff 0%, #000 100%)", out ColourInfo vertical), Is.True);
            Assert.That(vertical.TopLeft.Linear.R, Is.GreaterThan(vertical.BottomLeft.Linear.R));

            var transition = CssValueParser.ParseTransitions("opacity 200ms 100ms").Single();
            Assert.That(transition.DurationMs, Is.EqualTo(200));
            Assert.That(transition.DelayMs, Is.EqualTo(100));
            Assert.That(CssValueParser.TryParseEasing("in-out-expo", out var e) && e == Easing.InOutExpo, Is.True);

            Assert.That(CssValueParser.TryParseBorder("solid 2px red", out float bt, out var bc), Is.True);
            Assert.That(bt, Is.EqualTo(2));
            Assert.That(bc, Is.EqualTo(new Color4(255, 0, 0, 255)));

            Assert.That(CssValueParser.TryParseTransform("rotate(0.25turn) translate(50%, 10px)", out var tf, out _), Is.True);
            Assert.That(tf.RotationDeg, Is.EqualTo(90).Within(0.001f));
            Assert.That(tf.TranslatePercent, Is.EqualTo(new Vector2(0.5f, 0)));
            Assert.That(tf.Translate, Is.EqualTo(new Vector2(0, 10)));
            Assert.That(tf.Scale, Is.EqualTo(Vector2.One));

            Assert.That(CssValueParser.TryParseAnchor("bottom right", out var anchor) && anchor == Anchor.BottomRight, Is.True);
        }

        [Test]
        public void TestFlowChildTranslateAppliesOnTopOfLayout()
        {
            var engine = createEngine("C::part(item) { transform: translateX(-28px); }");
            var c = component("C");
            var flowNode = new DeclarativeNode("flow", new DeclarativeFlow()) { PartName = "flow" };
            c.InsertChild(0, flowNode);

            var item = new DeclarativeNode("box", new DeclarativeBox { Width = 10, Height = 10 }) { PartName = "item" };
            flowNode.InsertChild(0, item);
            ((DeclarativeFlow)flowNode.Drawable).Add(item.Drawable);

            engine.ApplySubtree(c, animate: false);

            // The flow owns Position; the translation must not be written to it directly.
            Assert.That(item.Drawable.X, Is.EqualTo(0f));
        }
    }
}
