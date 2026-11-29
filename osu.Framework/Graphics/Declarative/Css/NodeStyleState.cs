// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Effects;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Declarative.Primitives;
using osuTK;

namespace osu.Framework.Graphics.Declarative.Css
{
    /// <summary>
    /// Values a drawable had before CSS first touched it. When a property stops being declared (state change,
    /// hot reload, theme switch) it is reset to these values, mirroring CSS initial values.
    /// </summary>
    internal sealed class InitialDrawableValues
    {
        public Anchor Anchor;
        public Anchor Origin;
        public MarginPadding Margin;
        public MarginPadding Padding;
        public bool Masking;
        public float CornerRadius;
        public float CornerExponent;
        public float BorderThickness;
        public ColourInfo BorderColour;
        public EdgeEffectParameters EdgeEffect;
        public Axes RelativeSizeAxes;
        public Axes AutoSizeAxes;
        public Vector2 Size;
        public FillMode FillMode;
        public BlendingParameters Blending;
        public float Alpha;
        public ColourInfo Colour;
        public Vector2 Position;
        public Axes RelativePositionAxes;
        public Vector2 Scale;
        public float Rotation;
        public Vector2 Shear;
        public FontUsage Font;
        public bool Shadow;
        public FillDirection Direction;
        public Vector2 Spacing;
        public Axes BypassAutoSizeAxes;

        public static InitialDrawableValues Capture(Drawable d)
        {
            var v = new InitialDrawableValues
            {
                Anchor = d.Anchor,
                Origin = d.Origin,
                Margin = d.Margin,
                RelativeSizeAxes = d.RelativeSizeAxes,
                Size = d.Size,
                FillMode = d.FillMode,
                Blending = d.Blending,
                Alpha = d.Alpha,
                Colour = d is DeclarativeBox box ? box.TintColour : d.Colour,
                Position = d.Position,
                RelativePositionAxes = d.RelativePositionAxes,
                Scale = d.Scale,
                Rotation = d.Rotation,
                Shear = d.Shear,
                BypassAutoSizeAxes = d.BypassAutoSizeAxes,
            };

            if (d is CompositeDrawable cd)
            {
                v.Masking = cd.Masking;
                v.CornerRadius = cd.CornerRadius;
                v.CornerExponent = cd.CornerExponent;
                v.BorderThickness = cd.BorderThickness;
                v.BorderColour = cd.BorderColour;
                v.EdgeEffect = cd.EdgeEffect;
                v.Padding = cd.Padding;
                v.AutoSizeAxes = cd.AutoSizeAxes;
            }

            if (d is SpriteText st)
            {
                v.Font = st.Font;
                v.Shadow = st.Shadow;
            }

            if (d is SpriteIcon icon)
                v.Shadow = icon.Shadow;

            if (d is FillFlowContainer flow)
            {
                v.Direction = flow.Direction;
                v.Spacing = flow.Spacing;
            }

            return v;
        }
    }

    internal sealed class TransitionState<T>
    {
        public T From = default!;
        public double StartTime;
        public double Duration;
        public Easing Easing;
    }

    /// <summary>
    /// One animatable CSS output (opacity, colour or transform) owned by the engine. The engine computes the value
    /// each frame from (keyframe animation ?? transition ?? target) and only writes it when it changes, so Tier 3 C#
    /// transforms on properties CSS doesn't declare are never stomped.
    /// </summary>
    internal sealed class StyleChannel<T>
    {
        private readonly Func<T, T, float, T> lerp;

        public StyleChannel(Func<T, T, float, T> lerp)
        {
            this.lerp = lerp;
        }

        /// <summary>
        /// Whether CSS currently declares (or previously declared) this channel.
        /// </summary>
        public bool Owned;

        public T Target = default!;

        /// <summary>
        /// The target's expression (before live variable substitution) — used to tell a real style change (which may
        /// start a transition) apart from a per-frame live variable update (which only moves the target).
        /// </summary>
        public string? TargetExpression;

        public T Current = default!;
        public TransitionState<T>? Transition;

        public bool HasWritten;
        public T LastWritten = default!;

        /// <summary>
        /// Set by a running keyframe animation for the current frame.
        /// </summary>
        public bool HasAnimationOverride;
        public T AnimationOverride = default!;

        public bool IsTransitioning => Transition != null;

        public void StartTransition(double now, double delay, double duration, Easing easing)
        {
            Transition = new TransitionState<T>
            {
                From = Current,
                StartTime = now + delay,
                Duration = Math.Max(0, duration),
                Easing = easing,
            };
        }

        public void Jump()
        {
            Transition = null;
            Current = Target;
        }

        /// <summary>
        /// Advances transitions and returns the value that should be displayed.
        /// </summary>
        public T Evaluate(double now)
        {
            if (Transition is { } tr)
            {
                if (now < tr.StartTime)
                    Current = tr.From;
                else if (tr.Duration <= 0 || now >= tr.StartTime + tr.Duration)
                {
                    Current = Target;
                    Transition = null;
                }
                else
                {
                    float p = (float)osu.Framework.Utils.Interpolation.ApplyEasing(tr.Easing, (now - tr.StartTime) / tr.Duration);
                    Current = lerp(tr.From, Target, p);
                }
            }
            else
                Current = Target;

            return HasAnimationOverride ? AnimationOverride : Current;
        }

        public double RemainingMs(double now) => Transition is { } tr ? Math.Max(0, tr.StartTime + tr.Duration - now) : 0;
    }

    internal sealed class KeyframeTrack
    {
        public readonly List<(float Offset, string Value)> Stops = new();
    }

    internal sealed class AnimationState
    {
        public string Signature = string.Empty;
        public CssAnimationSpec Spec;
        public CssKeyframes Keyframes = null!;
        public double StartTime;
        public bool Finished;

        public readonly Dictionary<string, KeyframeTrack> Tracks = new(StringComparer.OrdinalIgnoreCase);

        public double TotalMs => double.IsPositiveInfinity(Spec.IterationCount) ? double.PositiveInfinity : Spec.DelayMs + Spec.DurationMs * Spec.IterationCount;
    }

    internal sealed class NodeStyleState
    {
        public InitialDrawableValues Initial = null!;

        /// <summary>
        /// Non-custom properties declared on the last cascade (resolved, live expressions included verbatim).
        /// </summary>
        public Dictionary<string, string> Expressions = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Properties CSS has written at least once (and must therefore reset when they stop being declared).
        /// </summary>
        public readonly HashSet<string> Owned = new(StringComparer.OrdinalIgnoreCase);

        public readonly HashSet<string> LiveProperties = new(StringComparer.OrdinalIgnoreCase);

        public List<CssTransitionSpec> Transitions = new();

        public readonly StyleChannel<float> Opacity = new((a, b, t) => a + (b - a) * t);
        public readonly StyleChannel<ColourInfo> Colour = new(lerpColourInfo);
        public readonly StyleChannel<CssTransformValue> Transform = new(CssTransformValue.Lerp);

        /// <summary>
        /// Width / height (absolute or relative, never auto-sized) — animatable with <c>transition: width ...</c>.
        /// </summary>
        public readonly StyleChannel<float> Width = new((a, b, t) => a + (b - a) * t);

        public readonly StyleChannel<float> Height = new((a, b, t) => a + (b - a) * t);

        public bool WidthRelative;
        public bool HeightRelative;

        /// <summary>
        /// Border / corner channels — animatable with <c>transition: border ...</c> / <c>transition: border-radius ...</c>.
        /// </summary>
        public readonly StyleChannel<float> BorderThickness = new((a, b, t) => a + (b - a) * t);

        public readonly StyleChannel<ColourInfo> BorderColour = new(lerpColourInfo);
        public readonly StyleChannel<float> CornerRadius = new((a, b, t) => a + (b - a) * t);

        /// <summary>Explicit <c>-osu-masking</c> value, if declared.</summary>
        public bool? MaskingOverride;

        public bool ShadowNeedsMasking;

        public AnimationState? Animation;

        public bool DisplayNone;
        public Vector2 BasePosition;
        public Axes BaseRelativePositionAxes;
        public bool PositionOwned;

        public bool IsActive(double now)
            => LiveProperties.Count > 0
               || Opacity.IsTransitioning || Colour.IsTransitioning || Transform.IsTransitioning
               || Width.IsTransitioning || Height.IsTransitioning
               || BorderThickness.IsTransitioning || BorderColour.IsTransitioning || CornerRadius.IsTransitioning
               || (Animation != null && !Animation.Finished);

        private static ColourInfo lerpColourInfo(ColourInfo a, ColourInfo b, float t)
            => osu.Framework.Utils.Interpolation.ValueAt(t, a, b, 0, 1);
    }
}
