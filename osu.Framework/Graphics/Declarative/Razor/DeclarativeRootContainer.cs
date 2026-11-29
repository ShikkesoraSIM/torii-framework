// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#pragma warning disable BL0006 // RenderTree types are intentionally used by the native osu.Framework Razor renderer.

using System;
using System.Collections.Generic;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Declarative.Css;
using osu.Framework.Graphics.Declarative.Primitives;
using osu.Framework.Graphics.Declarative.Skins;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Visualisation;
using osu.Framework.Input;
using osu.Framework.Logging;
using osu.Framework.Utils;
using osuTK;

namespace osu.Framework.Graphics.Declarative.Razor
{
    /// <summary>
    /// Simple service provider bridging Razor <c>[Inject]</c> properties with registered application services.
    /// </summary>
    public sealed class SimpleServiceProvider : IServiceProvider
    {
        private readonly Dictionary<Type, object> services = new();

        public void Register<T>(T instance) where T : notnull
            => services[typeof(T)] = instance;

        public void Register(Type type, object instance)
            => services[type] = instance;

        public object? GetService(Type serviceType)
            => services.TryGetValue(serviceType, out object? instance) ? instance : null;
    }

    /// <summary>
    /// Hosts a live Razor component tree inside <see cref="osu.Framework"/>, providing:
    /// - Custom-component-aware CSS styling (<see cref="CssEngine"/>)
    /// - Instant CSS hot-reload WITHOUT recreating components (<see cref="ReloadCss"/>)
    /// - Live Razor component hot-reload WITH state-preserving refresh (<see cref="ReloadRootComponent"/>)
    /// - Folder-scanning declarative UI skinning (<see cref="SkinRuntime"/>)
    /// - Real-time Tier 2 engine CSS variables (<c>--cursor-dx</c>, <c>--cursor-dy</c>, plus custom game vars via <see cref="SetLiveEngineVariable"/>)
    /// </summary>
    public partial class DeclarativeRootContainer : Container, IHasDeclarativeDomInfo
    {
        public string? DomDisplayLabel
        {
            get
            {
                string skin = SkinRuntime.Manifest != null
                    ? (SkinRuntime.IsEnabled ? $" [skin: {SkinRuntime.Manifest.Name}]" : $" [skin: {SkinRuntime.Manifest.Name} OFF]")
                    : string.Empty;
                return $"<DeclarativeRoot ({activeComponentType.Name})>{skin}";
            }
        }

        public IEnumerable<(string Section, IEnumerable<(string Key, string Value)> Entries)> GetDomInspectorSections()
        {
            yield return ("DECLARATIVE ROOT", new[]
            {
                ("Root Component", activeComponentType.FullName ?? activeComponentType.Name),
                ("Active Skin", SkinRuntime.Manifest?.Name ?? "(none)"),
                ("Skin Enabled", SkinRuntime.IsEnabled.ToString()),
                ("Skin Directory", SkinRuntime.SkinDirectory ?? "(none)"),
                ("Skin Patches", SkinRuntime.CompiledPatches.Count.ToString()),
                ("Last Skin Error", SkinRuntime.LastError ?? "(none)"),
            });

            var sheetEntries = new List<(string, string)>();
            for (int i = 0; i < CssEngine.Stylesheets.Count; i++)
            {
                var s = CssEngine.Stylesheets[i];
                sheetEntries.Add(($"#{i + 1}", $"{s.SourceName} ({s.Rules.Count} rules)"));
            }
            yield return ("LOADED STYLESHEETS", sheetEntries);

            if (CssEngine.Warnings.Count > 0)
            {
                var warn = new List<(string, string)>();
                for (int i = 0; i < CssEngine.Warnings.Count; i++)
                    warn.Add(($"#{i + 1}", CssEngine.Warnings[i]));
                yield return ($"STYLE WARNINGS ({CssEngine.Warnings.Count})", warn);
            }

            if (CssEngine.LiveEngineVariables.Count > 0)
            {
                var live = new List<(string, string)>();
                foreach (var (k, v) in CssEngine.LiveEngineVariables)
                    live.Add((k, v));
                yield return ("LIVE ENGINE CSS VARS", live);
            }
        }

        public CssEngine CssEngine { get; } = new();
        public SimpleServiceProvider Services { get; } = new();
        public DeclarativeSkinRuntime SkinRuntime { get; } = new();
        public IDeclarativePrimitiveFactory PrimitiveFactory { get; }
        public DeclarativeRazorRenderer? Renderer { get; private set; }
        public DeclarativeNode? RootNode => Renderer?.RootNode;

        public event Action? TreeChanged;
        public event Action? StylesReloaded;
        public event Action<string?>? ErrorOccurred;

        private readonly Container mountContainer;
        private readonly Type initialComponentType;
        private readonly Dictionary<string, object?>? initialParameters;

        private Type activeComponentType;
        private int updateThreadId;
        private InputManager? inputManager;

        // Live Tier 2 engine animation variables (cursor parallax)
        private float cursorDx;
        private float cursorDy;

        public DeclarativeRootContainer(
            Type rootComponentType,
            Dictionary<string, object?>? parameters = null,
            IDeclarativePrimitiveFactory? primitiveFactory = null,
            Func<float, string?, FontUsage>? fontResolver = null)
        {
            RelativeSizeAxes = Axes.Both;
            initialComponentType = rootComponentType;
            activeComponentType = rootComponentType;
            initialParameters = parameters;
            PrimitiveFactory = primitiveFactory ?? DefaultDeclarativePrimitiveFactory.Instance;

            if (fontResolver != null)
                CssEngine.FontResolver = fontResolver;

            Child = mountContainer = new Container
            {
                RelativeSizeAxes = Axes.Both,
            };
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();
            updateThreadId = Environment.CurrentManagedThreadId;
            inputManager = GetContainingInputManager();

            // Transitions and keyframe animations follow this container's clock (pauses, rate changes, test clocks).
            CssEngine.TimeSource = () => Time.Current;

            Services.Register<Microsoft.AspNetCore.Components.IComponentActivator>(SkinRuntime.Activator);

            Renderer = new DeclarativeRazorRenderer(
                Services,
                Scheduler,
                () => Environment.CurrentManagedThreadId == updateThreadId,
                mountContainer,
                CssEngine,
                PrimitiveFactory)
            {
                SkinRuntime = SkinRuntime,
            };

            Renderer.TreeChanged += () => TreeChanged?.Invoke();
            Renderer.RenderException += ex => ErrorOccurred?.Invoke(ex.Message);

            _ = Renderer.MountRootComponentAsync(initialComponentType, initialParameters);
        }

        /// <summary>
        /// Hot-reloads CSS stylesheets in place WITHOUT refreshing or recreating any components or Drawables!
        /// </summary>
        public void ReloadCss(IEnumerable<CssStylesheet> sheets)
        {
            // Materialise now: the caller may be on another thread and mutate its source afterwards.
            var sheetList = new List<CssStylesheet>(sheets);

            Scheduler.Add(() =>
            {
                CssEngine.SetStylesheets(sheetList);

                if (Renderer != null)
                    CssEngine.ApplySubtree(Renderer.RootNode, animate: true);

                StylesReloaded?.Invoke();
                TreeChanged?.Invoke();
            });
        }

        public void SetCssVariable(string name, string value)
        {
            Scheduler.Add(() =>
            {
                CssEngine.SetRootVariable(name, value);
                if (Renderer != null)
                    CssEngine.ApplySubtree(Renderer.RootNode, animate: false);
            });
        }

        /// <summary>
        /// Updates a per-frame live engine CSS variable (e.g. <c>--beat-kick</c>, <c>--kiai</c>).
        /// </summary>
        public void SetLiveEngineVariable(string name, float value)
            => CssEngine.SetLiveEngineVariable(name, value);

        /// <summary>
        /// Remounts the Razor root component (optionally with a new type, e.g. after a hot-reload compile). Component instances
        /// are recreated, so component-local state is lost; state held by registered services/controllers survives.
        /// </summary>
        public void ReloadRootComponent(Type? newComponentType = null)
        {
            Scheduler.Add(() =>
            {
                if (Renderer == null)
                    return;

                if (newComponentType != null)
                    activeComponentType = newComponentType;

                ErrorOccurred?.Invoke(null);
                _ = Renderer.MountRootComponentAsync(activeComponentType, initialParameters);
            });
        }

        /// <summary>
        /// Override in game-specific subclasses to feed additional per-frame live engine CSS variables
        /// (such as audio beat/kiai telemetry) before live CSS variables are applied.
        /// </summary>
        protected virtual void UpdateLiveEngineVariables(double elapsedMs)
        {
        }

        protected override void Update()
        {
            base.Update();

            if (Renderer == null)
                return;

            double dt = Time.Elapsed;

            // Normalized cursor parallax (-1..+1)
            float targetDx = 0f;
            float targetDy = 0f;

            if (inputManager != null && DrawSize.X > 1 && DrawSize.Y > 1)
            {
                Vector2 localMouse = ToLocalSpace(inputManager.CurrentState.Mouse.Position);
                targetDx = Math.Clamp((localMouse.X / DrawSize.X - 0.5f) * 2f, -1f, 1f);
                targetDy = Math.Clamp((localMouse.Y / DrawSize.Y - 0.5f) * 2f, -1f, 1f);
            }

            cursorDx = (float)Interpolation.Damp(cursorDx, targetDx, 0.015, dt);
            cursorDy = (float)Interpolation.Damp(cursorDy, targetDy, 0.015, dt);

            CssEngine.SetLiveEngineVariable("--cursor-dx", cursorDx);
            CssEngine.SetLiveEngineVariable("--cursor-dy", cursorDy);

            UpdateLiveEngineVariables(dt);

            // Only nodes with running transitions/animations or live-variable bindings are touched.
            CssEngine.Update();
        }

        protected override void Dispose(bool isDisposing)
        {
            try
            {
                if (Renderer?.Dispatcher is FrameworkGameDispatcher d)
                    d.MarkDisposed();

                Renderer?.Dispose();
                SkinRuntime.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Log($"[DeclarativeUI] Error disposing renderer: {ex.Message}");
            }

            base.Dispose(isDisposing);
        }
    }
}
