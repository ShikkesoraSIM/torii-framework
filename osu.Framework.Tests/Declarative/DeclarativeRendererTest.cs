// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#pragma warning disable BL0006

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using NUnit.Framework;
using osu.Framework.Extensions.EnumExtensions;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Declarative;
using osu.Framework.Graphics.Declarative.Css;
using osu.Framework.Graphics.Declarative.Primitives;
using osu.Framework.Graphics.Declarative.Razor;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Threading;
using osu.Framework.Timing;

namespace osu.Framework.Tests.Declarative
{
    /// <summary>
    /// Exercises the Razor → Drawable reconciler with hand-built render trees (so the exact Razor frame shapes are under test).
    /// </summary>
    [TestFixture]
    public class DeclarativeRendererTest
    {
        public sealed class TestState
        {
            public bool Flag;
            public string Text = "0";
            public List<string> Keys = new();
            public event Action? Changed;

            public void Notify() => Changed?.Invoke();
        }

        public abstract class StatefulComponent : ComponentBase, IDisposable
        {
            [Inject]
            public TestState State { get; set; } = null!;

            protected override void OnInitialized() => State.Changed += onChanged;

            private void onChanged() => InvokeAsync(StateHasChanged);

            public void Dispose() => State.Changed -= onChanged;
        }

        private sealed class Harness : IDisposable
        {
            public readonly ManualClock Clock = new ManualClock();
            public readonly Scheduler Scheduler;
            public readonly CssEngine Engine = new CssEngine();
            public readonly Container Host = new Container();
            public readonly TestState State = new TestState();
            public readonly DeclarativeRazorRenderer Renderer;

            public Harness(string css)
            {
                Scheduler = new Scheduler(() => true, Clock);
                Engine.TimeSource = () => Clock.CurrentTime;
                Engine.SetStylesheets(new[] { CssParser.Parse(css, "test.css") });

                var services = new SimpleServiceProvider();
                services.Register(State);

                Renderer = new DeclarativeRazorRenderer(services, Scheduler, () => true, Host, Engine);
            }

            public void Mount<T>() where T : IComponent => Renderer.MountRootComponentAsync(typeof(T)).WaitSafely();

            public void Change(Action<TestState> change)
            {
                change(State);
                State.Notify();
                Scheduler.Update();
            }

            public void Advance(double ms)
            {
                Clock.CurrentTime += ms;
                Scheduler.Update();
                Engine.Update();
            }

            public IEnumerable<DeclarativeNode> All(DeclarativeNode? from = null)
            {
                from ??= Renderer.RootNode;
                yield return from;

                foreach (var c in from.Children)
                {
                    foreach (var n in All(c))
                        yield return n;
                }
            }

            public DeclarativeNode? Part(string part) => All().FirstOrDefault(n => n.PartName == part);
            public DeclarativeNode? Tag(string tag) => All().FirstOrDefault(n => n.TagName == tag);

            public void Dispose() => Renderer.Dispose();
        }

        #region Components

        /// <summary>
        /// <c>&lt;host state:expanded="@State.Flag"&gt;&lt;box part="bar" /&gt;&lt;/host&gt;</c>
        /// </summary>
        public class StateHost : StatefulComponent
        {
            protected override void BuildRenderTree(RenderTreeBuilder b)
            {
                b.OpenElement(0, "host");
                b.AddAttribute(1, "state:expanded", State.Flag);
                b.OpenElement(2, "box");
                b.AddAttribute(3, "part", "bar");
                b.CloseElement();
                b.CloseElement();
            }
        }

        /// <summary>
        /// <c>&lt;span part="label"&gt;Score: @State.Text&lt;/span&gt;</c>
        /// </summary>
        public class TextHost : StatefulComponent
        {
            protected override void BuildRenderTree(RenderTreeBuilder b)
            {
                b.OpenElement(0, "span");
                b.AddAttribute(1, "part", "label");
                b.AddContent(2, "Score: ");
                b.AddContent(3, State.Text);
                b.CloseElement();
            }
        }

        /// <summary>
        /// A flow whose middle child is conditional.
        /// </summary>
        public class ConditionalFlow : StatefulComponent
        {
            protected override void BuildRenderTree(RenderTreeBuilder b)
            {
                b.OpenElement(0, "flow");
                b.AddAttribute(1, "part", "list");

                b.OpenElement(2, "box");
                b.AddAttribute(3, "part", "first");
                b.CloseElement();

                if (State.Flag)
                {
                    b.OpenElement(4, "box");
                    b.AddAttribute(5, "part", "middle");
                    b.CloseElement();
                }

                b.OpenElement(6, "box");
                b.AddAttribute(7, "part", "last");
                b.CloseElement();

                b.CloseElement();
            }
        }

        public class KeyedFlow : StatefulComponent
        {
            protected override void BuildRenderTree(RenderTreeBuilder b)
            {
                b.OpenElement(0, "flow");
                b.AddAttribute(1, "part", "list");

                foreach (string key in State.Keys)
                {
                    b.OpenElement(2, "box");
                    b.SetKey(key);
                    b.AddAttribute(3, "part", key);
                    b.CloseElement();
                }

                b.CloseElement();
            }
        }

        /// <summary>
        /// Static markup (one frame, two elements, plus a whitespace text frame) followed by dynamic siblings.
        /// </summary>
        public class MarkupThenDynamic : StatefulComponent
        {
            protected override void BuildRenderTree(RenderTreeBuilder b)
            {
                b.OpenElement(0, "container");
                b.AddAttribute(1, "part", "root");
                b.AddMarkupContent(2, "<box part=\"a\"></box><box part=\"b\" /><input placeholder=\"x\">");
                b.AddContent(3, "  ");
                b.OpenElement(4, "span");
                b.AddAttribute(5, "part", "dyn");
                b.AddContent(6, State.Text);
                b.CloseElement();
                b.OpenElement(7, "box");
                b.AddAttribute(8, "part", "tail");
                b.AddAttribute(9, "data-value", State.Text);
                b.CloseElement();
                b.CloseElement();
            }
        }

        public class ExitHost : StatefulComponent
        {
            protected override void BuildRenderTree(RenderTreeBuilder b)
            {
                b.OpenElement(0, "host");

                if (State.Flag)
                {
                    b.OpenElement(1, "box");
                    b.AddAttribute(2, "part", "bar");
                    b.CloseElement();
                }

                b.CloseElement();
            }
        }

        public class PassthroughChild : DeclarativeComponent
        {
            protected override void BuildRenderTree(RenderTreeBuilder b)
            {
                b.OpenElement(0, "host");
                b.AddAttribute(1, "style", "--own: 1");
                b.CloseElement();
            }
        }

        public class PassthroughParent : StatefulComponent
        {
            protected override void BuildRenderTree(RenderTreeBuilder b)
            {
                b.OpenComponent<PassthroughChild>(0);
                b.AddAttribute(1, "style", $"--i: {State.Text}");
                b.AddAttribute(2, "part", "child");
                b.CloseComponent();
            }
        }

        public class ClickHost : StatefulComponent
        {
            protected override void BuildRenderTree(RenderTreeBuilder b)
            {
                b.OpenElement(0, "host");
                if (State.Flag)
                    b.AddAttribute(1, "onclick", (Action)(() => State.Text = "clicked"));
                b.CloseElement();
            }
        }

        public class BehaviourOnly : ComponentBase, osu.Framework.Graphics.Declarative.Skins.IRemovableBySkin
        {
            public static int RemovedCount;

            public void OnRemovedBySkin() => RemovedCount++;
        }

        public class BehaviourHost : StatefulComponent
        {
            protected override void BuildRenderTree(RenderTreeBuilder b)
            {
                b.OpenElement(0, "host");
                b.OpenComponent<BehaviourOnly>(1);
                b.CloseComponent();
                b.CloseElement();
            }
        }

        public class ObjectAttributeHost : StatefulComponent
        {
            public static readonly Container HOSTED = new Container();

            protected override void BuildRenderTree(RenderTreeBuilder b)
            {
                b.OpenElement(0, "container");
                b.OpenElement(1, "icon");
                b.AddAttribute(2, "part", "icon");
                b.AddAttribute(3, "glyph", DeclarativeValue.Of(FontAwesome.Solid.Play));
                b.CloseElement();
                b.OpenElement(4, "procedural");
                b.AddAttribute(5, "part", "proc");
                b.AddAttribute(6, "drawable", DeclarativeValue.Of(HOSTED));
                b.CloseElement();
                b.CloseElement();
            }
        }

        #endregion

        [Test]
        public void TestObjectAttributesSurviveBlazorStringification()
        {
            using var h = new Harness(string.Empty);
            h.Mount<ObjectAttributeHost>();

            Assert.That(((SpriteIcon)h.Part("icon")!.Drawable).Icon, Is.EqualTo(FontAwesome.Solid.Play));
            Assert.That(((DeclarativeProceduralHost)h.Part("proc")!.Drawable).HostedDrawable, Is.SameAs(ObjectAttributeHost.HOSTED));
        }

        [Test]
        public void TestSkinRemoveDisablesBehaviourComponents()
        {
            string skinDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "torii-renderer-skin-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(skinDir);

            try
            {
                System.IO.File.WriteAllText(System.IO.Path.Combine(skinDir, "Patches.razor"), "<skin-remove selector=\"BehaviourOnly\" />");

                var runtime = new osu.Framework.Graphics.Declarative.Skins.DeclarativeSkinRuntime();
                runtime.LoadOrReloadSkinAsync(skinDir).WaitSafely();

                using var h = new Harness(string.Empty);
                h.Renderer.SkinRuntime = runtime;
                BehaviourOnly.RemovedCount = 0;

                h.Mount<BehaviourHost>();

                var node = h.Tag(nameof(BehaviourOnly))!;
                Assert.That(node.IsRemovedBySkin, Is.True);
                Assert.That(BehaviourOnly.RemovedCount, Is.EqualTo(1));
            }
            finally
            {
                System.IO.Directory.Delete(skinDir, true);
            }
        }

        [Test]
        public void TestStateAttributeClearsWhenFalse()
        {
            using var h = new Harness("StateHost { opacity: 0.5; } StateHost:expanded { opacity: 1; }");
            h.Mount<StateHost>();

            var host = h.Tag(nameof(StateHost))!;
            Assert.That(host.PseudoStates.HasFlagFast(StylePseudoState.Expanded), Is.False);
            Assert.That(host.Drawable.Alpha, Is.EqualTo(0.5f).Within(0.001f));

            h.Change(s => s.Flag = true);
            Assert.That(host.PseudoStates.HasFlagFast(StylePseudoState.Expanded), Is.True);
            Assert.That(host.Drawable.Alpha, Is.EqualTo(1f).Within(0.001f));

            // Blazor omits `false` bool attributes => RemoveAttribute edit; the pseudo-state must clear.
            h.Change(s => s.Flag = false);
            Assert.That(host.PseudoStates.HasFlagFast(StylePseudoState.Expanded), Is.False);
            Assert.That(host.Drawable.Alpha, Is.EqualTo(0.5f).Within(0.001f));
        }

        [Test]
        public void TestTextFramesConcatenate()
        {
            using var h = new Harness(string.Empty);
            h.Mount<TextHost>();

            var label = h.Part("label")!;
            Assert.That(((SpriteText)label.Drawable).Text.ToString(), Is.EqualTo("Score: 0"));

            h.Change(s => s.Text = "42");
            Assert.That(((SpriteText)label.Drawable).Text.ToString(), Is.EqualTo("Score: 42"));
        }

        [Test]
        public void TestConditionalInsertKeepsDomAndFlowOrder()
        {
            using var h = new Harness(string.Empty);
            h.Mount<ConditionalFlow>();

            h.Change(s => s.Flag = true);

            var list = h.Part("list")!;
            Assert.That(list.Children.Select(c => c.PartName), Is.EqualTo(new[] { "first", "middle", "last" }));

            var flow = (FillFlowContainer)list.Drawable;
            float pos(string part) => flow.GetLayoutPosition(h.Part(part)!.Drawable);
            Assert.That(pos("first"), Is.LessThan(pos("middle")));
            Assert.That(pos("middle"), Is.LessThan(pos("last")));

            h.Change(s => s.Flag = false);
            Assert.That(list.Children.Select(c => c.PartName), Is.EqualTo(new[] { "first", "last" }));
        }

        [Test]
        public void TestKeyedReorderUpdatesDomAndFlowOrder()
        {
            using var h = new Harness(string.Empty);
            h.State.Keys = new List<string> { "a", "b", "c", "d" };
            h.Mount<KeyedFlow>();

            var drawables = h.State.Keys.ToDictionary(k => k, k => h.Part(k)!.Drawable);

            h.Change(s => s.Keys = new List<string> { "d", "b", "a", "c" });

            var list = h.Part("list")!;
            Assert.That(list.Children.Select(c => c.PartName), Is.EqualTo(new[] { "d", "b", "a", "c" }));

            // Same drawables (moved, not recreated), now laid out in the new order.
            var flow = (FillFlowContainer)list.Drawable;
            var ordered = new[] { "d", "b", "a", "c" }.Select(k => flow.GetLayoutPosition(drawables[k])).ToArray();
            Assert.That(ordered, Is.Ordered);
            Assert.That(h.Part("a")!.Drawable, Is.SameAs(drawables["a"]));
        }

        [Test]
        public void TestEditsAfterMultiElementMarkupTargetTheRightNode()
        {
            using var h = new Harness(string.Empty);
            h.Mount<MarkupThenDynamic>();

            var root = h.Part("root")!;
            Assert.That(root.Children.Select(c => c.PartName ?? c.TagName), Is.EqualTo(new[] { "a", "b", "input", "dyn", "tail" }));

            h.Change(s => s.Text = "7");

            Assert.That(((SpriteText)h.Part("dyn")!.Drawable).Text.ToString(), Is.EqualTo("7"));
            Assert.That(h.Part("tail")!.Attributes["data-value"], Is.EqualTo("7"));
            Assert.That(h.Part("b")!.Attributes.ContainsKey("data-value"), Is.False);
        }

        [Test]
        public void TestExitAnimationMatchesPartStateAndDelaysRemoval()
        {
            using var h = new Harness(@"
                ExitHost::part(bar) { opacity: 1; transition: opacity 200ms linear; }
                ExitHost::part(bar):exiting { opacity: 0; }");

            h.State.Flag = true;
            h.Mount<ExitHost>();

            var bar = h.Part("bar")!;
            Assert.That(bar.Drawable.Alpha, Is.EqualTo(1f).Within(0.001f));

            h.Change(s => s.Flag = false);

            // Still in the DOM (with its ancestors), playing the :exiting transition.
            Assert.That(bar.IsExiting, Is.True);
            Assert.That(bar.Parent, Is.Not.Null);
            Assert.That(bar.MatchedSelectors.Any(s => s.Contains(":exiting")), Is.True);

            h.Advance(100);
            Assert.That(bar.Drawable.Alpha, Is.EqualTo(0.5f).Within(0.02f));

            h.Advance(150);
            Assert.That(bar.Parent, Is.Null);
            Assert.That(h.Part("bar"), Is.Null);
        }

        [Test]
        public void TestComponentTagStyleUpdates()
        {
            using var h = new Harness(string.Empty);
            h.State.Text = "1";
            h.Mount<PassthroughParent>();

            var child = h.Tag(nameof(PassthroughChild))!;
            Assert.That(child.PartName, Is.EqualTo("child"));
            Assert.That(child.OuterInlineStyles["--i"], Is.EqualTo("1"));
            Assert.That(child.InlineStyles["--own"], Is.EqualTo("1"));
            Assert.That(child.CustomProperties["--i"], Is.EqualTo("1"));

            h.Change(s => s.Text = "3");
            Assert.That(child.OuterInlineStyles["--i"], Is.EqualTo("3"));
            Assert.That(child.CustomProperties["--i"], Is.EqualTo("3"));
        }

        [Test]
        public void TestRemovedEventHandlerIsCleared()
        {
            using var h = new Harness(string.Empty);
            h.State.Flag = true;
            h.Mount<ClickHost>();

            var host = (IDeclarativeDrawable)h.Tag(nameof(ClickHost))!.Drawable;
            Assert.That(host.OnClickAction, Is.Not.Null);

            h.Change(s => s.Flag = false);
            Assert.That(host.OnClickAction, Is.Null);
        }

        [Test]
        public void TestDisposedDispatcherDropsWork()
        {
            var dispatcher = new FrameworkGameDispatcher(new Scheduler(), () => false);
            dispatcher.MarkDisposed();

            bool ran = false;
            dispatcher.InvokeAsync(() =>
            {
                ran = true;
                return Task.CompletedTask;
            });
            dispatcher.InvokeAsync(() => ran = true);

            Assert.That(ran, Is.False);
        }
    }
}
