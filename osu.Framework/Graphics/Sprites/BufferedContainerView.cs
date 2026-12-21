// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using osu.Framework.Allocation;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Utils;
using osuTK;

namespace osu.Framework.Graphics.Sprites
{
    /// <summary>
    /// A view that displays the contents of a <see cref="BufferedContainer{T}"/>.
    /// </summary>
    public partial class BufferedContainerView<T> : Drawable, ITexturedShaderDrawable
        where T : Drawable
    {
        public IShader TextureShader { get; private set; }

        private BufferedContainer<T> container;
        private BufferedDrawNodeSharedData sharedData;

        internal BufferedContainerView(BufferedContainer<T> container, BufferedDrawNodeSharedData sharedData)
        {
            this.container = container;
            this.sharedData = sharedData;

            container.OnDispose += removeContainer;
        }

        [BackgroundDependencyLoader]
        private void load(ShaderManager shaders)
        {
            TextureShader = shaders?.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);
        }

        protected override DrawNode CreateDrawNode() => new BufferSpriteDrawNode(this);

        private bool synchronisedDrawQuad;

        /// <summary>
        /// Whether this <see cref="BufferedContainerView{T}"/> should be drawn using the original <see cref="BufferedContainer{T}"/>'s draw quad.
        /// </summary>
        /// <remarks>
        /// This can be useful to display the <see cref="BufferedContainer{T}"/> as an overlay on top of itself.
        /// </remarks>
        public bool SynchronisedDrawQuad
        {
            get => synchronisedDrawQuad;
            set
            {
                if (value == synchronisedDrawQuad)
                    return;

                synchronisedDrawQuad = value;

                Invalidate(Invalidation.DrawNode);
            }
        }

        private bool displayOriginalEffects;

        /// <summary>
        /// Whether the effects drawn by the <see cref="BufferedContainer{T}"/> should also be drawn for this view.
        /// </summary>
        public bool DisplayOriginalEffects
        {
            get => displayOriginalEffects;
            set
            {
                if (displayOriginalEffects == value)
                    return;

                displayOriginalEffects = value;

                Invalidate(Invalidation.DrawNode);
            }
        }

        private void removeContainer()
        {
            if (container == null)
                return;

            container.OnDispose -= removeContainer;

            container = null;
            sharedData = null;

            Invalidate(Invalidation.DrawNode);
        }

        protected override void Dispose(bool isDisposing)
        {
            base.Dispose(isDisposing);

            removeContainer();
        }

        private class BufferSpriteDrawNode : TexturedShaderDrawNode
        {
            protected new BufferedContainerView<T> Source => (BufferedContainerView<T>)base.Source;

            private Quad screenSpaceDrawQuad;
            private RectangleF normalizedTextureRect;
            private bool useSubRect;
            private bool isEmpty;
            private BufferedDrawNodeSharedData shared;
            private bool displayOriginalEffects;

            private bool sourceDrawsOriginal;
            private ColourInfo sourceEffectColour;
            private BlendingParameters sourceEffectBlending;
            private EffectPlacement sourceEffectPlacement;

            public BufferSpriteDrawNode(BufferedContainerView<T> source)
                : base(source)
            {
            }

            public override void ApplyState()
            {
                base.ApplyState();

                shared = Source.sharedData;

                if (Source.container == null || shared == null)
                {
                    isEmpty = true;
                    return;
                }

                isEmpty = false;
                useSubRect = false;

                if (Source.synchronisedDrawQuad)
                {
                    Quad containerQuad = Source.container.ScreenSpaceDrawQuad;
                    bool hasOwnBounds = Source.RelativeSizeAxes != Axes.None || Source.Size != Vector2.Zero;
                    bool containerAxisAligned = Precision.AlmostEquals(containerQuad.TopLeft.Y, containerQuad.TopRight.Y, 0.01f)
                                                && Precision.AlmostEquals(containerQuad.TopLeft.X, containerQuad.BottomLeft.X, 0.01f);

                    if (hasOwnBounds && containerAxisAligned)
                    {
                        // Torii: crop SynchronisedDrawQuad to the intersection of the view's own bounds and the
                        // source framebuffer's bounds with exact sub-UVs. Avoids submitting a full-screen quad
                        // for every small glass panel, wedge, footer, or toolbar.
                        RectangleF containerRect = containerQuad.AABBFloat;
                        RectangleF viewRect = Source.ScreenSpaceDrawQuad.AABBFloat;

                        if (containerRect.Width <= 0 || containerRect.Height <= 0)
                        {
                            isEmpty = true;
                            return;
                        }

                        RectangleF clipped = RectangleF.Intersect(containerRect, viewRect);

                        if (clipped.Width <= 0 || clipped.Height <= 0)
                        {
                            isEmpty = true;
                            return;
                        }

                        screenSpaceDrawQuad = clipped;
                        normalizedTextureRect = new RectangleF(
                            (clipped.Left - containerRect.Left) / containerRect.Width,
                            (clipped.Top - containerRect.Top) / containerRect.Height,
                            clipped.Width / containerRect.Width,
                            clipped.Height / containerRect.Height);
                        useSubRect = true;
                    }
                    else
                    {
                        screenSpaceDrawQuad = containerQuad;
                    }
                }
                else
                {
                    screenSpaceDrawQuad = Source.ScreenSpaceDrawQuad;
                }

                displayOriginalEffects = Source.displayOriginalEffects;
                sourceDrawsOriginal = Source.container.DrawOriginal;
                sourceEffectColour = Source.container.EffectColour;
                sourceEffectBlending = Source.container.DrawEffectBlending;
                sourceEffectPlacement = Source.container.EffectPlacement;
            }

            protected override void Draw(IRenderer renderer)
            {
                base.Draw(renderer);

                // Check IsInitialised / IsDisposed / DrawVersion BEFORE touching shared.MainBuffer,
                // because MainBuffer lazily calls renderer.CreateFrameBuffer(...) and throws NRE if
                // the source BufferedContainer has not been initialised yet (e.g. bypassed or mounted
                // on the same frame as a view) or would re-allocate a released buffer.
                if (isEmpty || shared == null || !shared.IsInitialised || shared.IsDisposed || shared.DrawVersion == -1 || shared.MainBuffer?.Texture?.Available != true)
                    return;

                if (DrawColourInfo.Colour.MaxAlpha <= 0 && DrawColourInfo.Blending.Source == BlendingType.SrcAlpha)
                    return;

                BindTextureShader(renderer);

                if (sourceEffectPlacement == EffectPlacement.InFront)
                    drawMainBuffer(renderer);

                drawEffectBuffer(renderer);

                if (sourceEffectPlacement == EffectPlacement.Behind)
                    drawMainBuffer(renderer);

                UnbindTextureShader(renderer);
            }

            private void drawBuffer(IRenderer renderer, IFrameBuffer buffer, ColourInfo colour)
            {
                var tex = buffer?.Texture;
                if (tex == null || !tex.Available)
                    return;

                if (useSubRect)
                {
                    var texCoords = new RectangleF(
                        normalizedTextureRect.X * tex.DisplayWidth,
                        normalizedTextureRect.Y * tex.DisplayHeight,
                        normalizedTextureRect.Width * tex.DisplayWidth,
                        normalizedTextureRect.Height * tex.DisplayHeight);
                    renderer.DrawQuad(tex, screenSpaceDrawQuad, colour, textureCoords: texCoords);
                }
                else
                {
                    renderer.DrawFrameBuffer(buffer, screenSpaceDrawQuad, colour);
                }
            }

            private void drawMainBuffer(IRenderer renderer)
            {
                // If the original was drawn, draw it.
                // Otherwise, if an effect will also not be drawn then we still need to display something - the original.
                // Keep in mind that the effect MAY be the original itself, but is drawn through drawEffectBuffer().
                if (!sourceDrawsOriginal && shouldDrawEffectBuffer)
                    return;

                renderer.SetBlend(DrawColourInfo.Blending);
                drawBuffer(renderer, shared.MainBuffer, DrawColourInfo.Colour);
            }

            private void drawEffectBuffer(IRenderer renderer)
            {
                if (!shouldDrawEffectBuffer)
                    return;

                renderer.SetBlend(sourceEffectBlending);
                ColourInfo finalEffectColour = DrawColourInfo.Colour;
                finalEffectColour.ApplyChild(sourceEffectColour);

                drawBuffer(renderer, shared.CurrentEffectBuffer, DrawColourInfo.Colour);
            }

            /// <summary>
            /// Whether the source's current effect buffer should be drawn.
            /// This is true if we explicitly want to draw it or if no effects were drawn by the source. In the case that no effects were drawn by the source,
            /// the current effect buffer will be the main buffer, and what will be drawn is the main buffer with the effect blending applied.
            /// </summary>
            private bool shouldDrawEffectBuffer => displayOriginalEffects || shared.CurrentEffectBuffer == shared.MainBuffer;
        }
    }
}
