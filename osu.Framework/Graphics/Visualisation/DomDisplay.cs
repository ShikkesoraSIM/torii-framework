// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System.Collections.Generic;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osuTK;
using osuTK.Graphics;

namespace osu.Framework.Graphics.Visualisation
{
    /// <summary>
    /// Inspector tab inside <see cref="DrawableInspector"/> displaying live declarative DOM &amp; CSS details
    /// for any drawable implementing <see cref="IHasDeclarativeDomInfo"/>.
    /// </summary>
    internal partial class DomDisplay : Container
    {
        private readonly FillFlowContainer flow;

        private Bindable<Drawable> inspectedDrawable;
        private double lastRefreshTime;

        protected override Container<Drawable> Content => flow;

        public DomDisplay()
        {
            RelativeSizeAxes = Axes.Both;

            AddRangeInternal(new Drawable[]
            {
                new Box
                {
                    Colour = FrameworkColour.GreenDarker,
                    RelativeSizeAxes = Axes.Both,
                },
                new BasicScrollContainer<Drawable>
                {
                    Padding = new MarginPadding(10),
                    RelativeSizeAxes = Axes.Both,
                    ScrollbarOverlapsContent = false,
                    Child = flow = new FillFlowContainer
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Direction = FillDirection.Vertical,
                        Spacing = new Vector2(0, 3),
                    }
                }
            });
        }

        [BackgroundDependencyLoader]
        private void load(Bindable<Drawable> inspected)
        {
            inspectedDrawable = inspected.GetBoundCopy();
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();
            inspectedDrawable.BindValueChanged(_ => rebuild(), true);
        }

        protected override void Update()
        {
            base.Update();

            if (!IsPresent || inspectedDrawable?.Value == null)
                return;

            // Periodic live refresh (~4Hz) so computed CSS, pseudo-states, and live engine vars stay current.
            if (Time.Current - lastRefreshTime >= 250)
            {
                lastRefreshTime = Time.Current;
                rebuild();
            }
        }

        private void rebuild()
        {
            Clear();

            Drawable target = inspectedDrawable?.Value;
            if (target == null)
                return;

            IHasDeclarativeDomInfo domInfo = target as IHasDeclarativeDomInfo;
            string note = null;

            if (domInfo == null && target.Parent is IHasDeclarativeDomInfo parentDom)
            {
                domInfo = parentDom;
                note = $"(Internal drawable of {parentDom.DomDisplayLabel ?? target.Parent.GetType().Name})";
            }

            if (domInfo == null)
            {
                Add(new SpriteText
                {
                    Text = "Selected drawable is not part of a declarative DOM tree.",
                    Font = FrameworkFont.Regular,
                    Colour = Color4.White,
                });
                Add(new SpriteText
                {
                    Text = "Use the Properties or Transforms tabs to inspect standard osu.Framework drawables.",
                    Font = FrameworkFont.Regular,
                    Colour = FrameworkColour.YellowGreen,
                });
                return;
            }

            if (note != null)
            {
                Add(new SpriteText
                {
                    Text = note,
                    Font = FrameworkFont.Regular,
                    Colour = FrameworkColour.YellowGreen,
                    Margin = new MarginPadding { Bottom = 4 },
                });
            }

            foreach (var (section, entries) in domInfo.GetDomInspectorSections())
            {
                Add(new SpriteText
                {
                    Text = section,
                    Font = FrameworkFont.Regular,
                    Colour = FrameworkColour.YellowGreen,
                    Margin = new MarginPadding { Top = 6, Bottom = 2 },
                });

                bool any = false;
                foreach (var (key, value) in entries)
                {
                    any = true;
                    Add(createRow(key, value));
                }

                if (!any)
                {
                    Add(new SpriteText
                    {
                        Text = "  (none)",
                        Font = FrameworkFont.Regular,
                        Colour = Color4.Gray,
                    });
                }
            }
        }

        private static Drawable createRow(string key, string value)
        {
            if (string.IsNullOrEmpty(key))
            {
                return new SpriteText
                {
                    Text = $"  {value}",
                    Font = FrameworkFont.Regular,
                    Colour = Color4.White,
                };
            }

            return new FillFlowContainer<SpriteText>
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Horizontal,
                Spacing = new Vector2(8f),
                Padding = new MarginPadding { Left = 8 },
                Children = new[]
                {
                    new SpriteText
                    {
                        Text = $"{key}:",
                        Colour = FrameworkColour.Yellow,
                        Font = FrameworkFont.Regular,
                    },
                    new SpriteText
                    {
                        Text = value,
                        Colour = Color4.White,
                        Font = FrameworkFont.Regular,
                    },
                }
            };
        }
    }
}
