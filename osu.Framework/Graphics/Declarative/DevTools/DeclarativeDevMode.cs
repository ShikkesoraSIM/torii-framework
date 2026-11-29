// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.Loader;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using osu.Framework.Logging;
using osu.Framework.Graphics.Declarative.Css;
using osu.Framework.Graphics.Declarative.Razor;
using osu.Framework.Graphics.Declarative.Skins;

[assembly: MetadataUpdateHandler(typeof(osu.Framework.Graphics.Declarative.DevTools.DeclarativeMetadataUpdateHandler))]

namespace osu.Framework.Graphics.Declarative.DevTools
{
    /// <summary>
    /// Receives .NET Hot Reload (<c>dotnet watch</c> / IDE Hot Reload) notifications and forwards them to active declarative roots.
    /// </summary>
    public static class DeclarativeMetadataUpdateHandler
    {
        public static event Action<Type[]?>? ApplicationUpdated;

        public static void ClearCache(Type[]? updatedTypes)
        {
            // Blazor clears its own caches through its handler; nothing is cached per type here.
        }

        public static void UpdateApplication(Type[]? updatedTypes)
        {
            ApplicationUpdated?.Invoke(updatedTypes);
        }
    }

    /// <summary>
    /// Global state &amp; file-watching hot-reload session for Torii's Declarative Skin Dev Mode.
    /// Activated via CLI flag <c>--skin-dev</c>, environment variable <c>TORII_SKIN_DEV=1</c>,
    /// or toggled at runtime with <c>Ctrl+Shift+F9</c>.
    /// </summary>
    public static class DeclarativeDevMode
    {
        public static bool IsEnabled { get; set; } =
            string.Equals(Environment.GetEnvironmentVariable("TORII_SKIN_DEV"), "1", StringComparison.Ordinal)
            || string.Equals(Environment.GetEnvironmentVariable("TORII_SKIN_DEV"), "true", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Optional CLI override (<c>--skin=&lt;name-or-path&gt;</c>) selecting a declarative skin on startup.
        /// When null, the active skin is controlled by the game's normal skin selection (<c>SkinManager</c>).
        /// </summary>
        public static string? ActiveSkinNameOrPath { get; set; }

        public static void ParseCommandLineArgs(string[]? args)
        {
            if (args == null) return;

            foreach (string arg in args)
            {
                if (arg.Equals("--skin-dev", StringComparison.OrdinalIgnoreCase))
                {
                    IsEnabled = true;
                }
                else if (arg.StartsWith("--skin=", StringComparison.OrdinalIgnoreCase))
                {
                    string skinVal = arg["--skin=".Length..].Trim();
                    if (!string.IsNullOrEmpty(skinVal))
                        ActiveSkinNameOrPath = skinVal;
                }
            }
        }

        /// <summary>
        /// Attempts to locate a live source directory by walking up from the current working directory and base directory.
        /// </summary>
        public static string? LocateSourceDirectory(string? envVarName, params string[] relativeCandidates)
        {
            if (!string.IsNullOrEmpty(envVarName))
            {
                string? envOverride = Environment.GetEnvironmentVariable(envVarName);
                if (!string.IsNullOrEmpty(envOverride) && Directory.Exists(envOverride))
                    return envOverride;
            }

            string[] startPoints =
            {
                Environment.CurrentDirectory,
                AppContext.BaseDirectory,
            };

            foreach (string start in startPoints)
            {
                var dir = new DirectoryInfo(start);
                for (int depth = 0; depth < 8 && dir != null; depth++, dir = dir.Parent)
                {
                    foreach (string rel in relativeCandidates)
                    {
                        string path = Path.Combine(dir.FullName, rel);
                        if (Directory.Exists(path))
                            return path;
                    }
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Manages live CSS hot-reloading (without component refresh) and live <c>.razor</c> component
    /// hot-reloading (via ephemeral Razor compilation into a collectible <see cref="AssemblyLoadContext"/>
    /// plus .NET Hot Reload hooks).
    /// </summary>
    public sealed class DeclarativeHotReloadSession : IDisposable
    {
        public string? SourceDirectory { get; }
        public string StylesDirectory => SourceDirectory != null ? Path.Combine(SourceDirectory, "Styles") : string.Empty;
        public string? SkinDirectory { get; private set; }

        public int CssReloadCount { get; private set; }
        public int ComponentReloadCount { get; private set; }
        public int SkinReloadCount { get; private set; }
        public string StatusMessage { get; private set; } = "Ready";
        public string? LastError { get; private set; }
        public bool IsCompilingRazor { get; private set; }
        public bool IsSkinEnabled => rootContainer.SkinRuntime.IsEnabled;
        public string ActiveSkinDisplayName => rootContainer.SkinRuntime.Manifest?.Name ?? "(none)";

        public event Action? StatusChanged;

        private readonly DeclarativeRootContainer rootContainer;
        private readonly string rootComponentTypeName;
        private readonly Func<string, string> embeddedCssLoader;
        private readonly Func<string, string, string>? hotReloadImportsRewriter;

        private FileSystemWatcher? cssWatcher;
        private FileSystemWatcher? razorWatcher;
        private FileSystemWatcher? skinWatcher;

        private CancellationTokenSource? cssDebounceCts;
        private CancellationTokenSource? razorDebounceCts;
        private CancellationTokenSource? skinDebounceCts;
        private AssemblyLoadContext? currentHotReloadAlc;
        private bool isWatching;
        private bool disposed;

        public DeclarativeHotReloadSession(
            DeclarativeRootContainer rootContainer,
            string rootComponentTypeName,
            Func<string, string> embeddedCssLoader,
            string? sourceDirectory = null,
            string? skinDirectory = null,
            Func<string, string, string>? hotReloadImportsRewriter = null)
        {
            this.rootContainer = rootContainer;
            this.rootComponentTypeName = rootComponentTypeName;
            this.embeddedCssLoader = embeddedCssLoader;
            this.hotReloadImportsRewriter = hotReloadImportsRewriter;

            SourceDirectory = sourceDirectory;
            SkinDirectory = skinDirectory;

            DeclarativeMetadataUpdateHandler.ApplicationUpdated += onDotnetHotReload;
        }

        /// <summary>
        /// Switches the active declarative skin directory at runtime (e.g. when selecting a skin in Settings).
        /// Pass <c>null</c> to deactivate declarative skinning (when a non-declarative skin is selected).
        /// </summary>
        public Task SetSkinDirectoryAsync(string? skinDirectory, CancellationToken ct = default)
        {
            if (disposed)
                return Task.CompletedTask;

            string? normalizedNew = string.IsNullOrWhiteSpace(skinDirectory) ? null : Path.GetFullPath(skinDirectory);
            string? normalizedCur = string.IsNullOrWhiteSpace(SkinDirectory) ? null : Path.GetFullPath(SkinDirectory);

            if (string.Equals(normalizedNew, normalizedCur, StringComparison.OrdinalIgnoreCase)
                && (normalizedNew == null || rootContainer.SkinRuntime.SkinDirectory != null))
            {
                return Task.CompletedTask;
            }

            disposeSkinWatcher();
            SkinDirectory = normalizedNew;

            if (normalizedNew == null)
            {
                rootContainer.SkinRuntime.UnloadSkin();
                ReloadCssFromSourceOrEmbedded();
                rootContainer.ReloadRootComponent();
                StatusMessage = "No declarative skin active";
                StatusChanged?.Invoke();
                return Task.CompletedTask;
            }

            if (isWatching)
                attachSkinWatcher(normalizedNew);

            return reloadSkinInternalAsync(forceRecompileRazor: false, ct);
        }

        /// <summary>
        /// Loads the active declarative skin (manifest, stylesheets, component overrides, DOM patches)
        /// and refreshes the component tree once ready.
        /// </summary>
        public Task LoadActiveSkinAsync(bool forceRecompileRazor = false, CancellationToken ct = default)
        {
            if (SkinDirectory == null)
                return Task.CompletedTask;

            return reloadSkinInternalAsync(forceRecompileRazor, ct);
        }

        public void ToggleSkinEnabled()
        {
            bool next = !rootContainer.SkinRuntime.IsEnabled;
            rootContainer.SkinRuntime.SetEnabled(next);
            ReloadCssFromSourceOrEmbedded();
            rootContainer.ReloadRootComponent();
            StatusMessage = next
                ? $"Skin enabled: {ActiveSkinDisplayName}"
                : $"Skin disabled ({ActiveSkinDisplayName})";
            StatusChanged?.Invoke();
        }

        public void TriggerSkinReload()
        {
            if (SkinDirectory == null)
                return;

            _ = reloadSkinInternalAsync(forceRecompileRazor: true, CancellationToken.None);
        }

        private CancellationTokenSource? skinLoadCts;

        private async Task reloadSkinInternalAsync(bool forceRecompileRazor, CancellationToken ct)
        {
            if (SkinDirectory == null || disposed)
                return;

            // A newer reload (e.g. switching skins quickly) supersedes any in-flight one.
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Interlocked.Exchange(ref skinLoadCts, cts)?.Cancel();
            ct = cts.Token;

            try
            {
                StatusMessage = $"Loading skin '{Path.GetFileName(SkinDirectory)}'...";
                StatusChanged?.Invoke();

                string dir = SkinDirectory;
                bool structuralChange = await rootContainer.SkinRuntime
                    .LoadOrReloadSkinAsync(dir, forceRecompileRazor, ct)
                    .ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();

                SkinReloadCount++;
                LastError = rootContainer.SkinRuntime.LastError;

                ReloadCssFromSourceOrEmbedded();

                if (structuralChange)
                    rootContainer.ReloadRootComponent();

                StatusMessage = LastError == null
                    ? $"Skin loaded: {ActiveSkinDisplayName} (#{SkinReloadCount}) @ {DateTime.Now:HH:mm:ss}"
                    : $"Skin loaded with errors: {ActiveSkinDisplayName} (#{SkinReloadCount}) @ {DateTime.Now:HH:mm:ss}";
                StatusChanged?.Invoke();
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer reload.
            }
            catch (Exception ex)
            {
                Logger.Log($"[DeclarativeSkin] Skin reload failed: {ex.Message}", LoggingTarget.Runtime, LogLevel.Important);
                LastError = ex.Message;
                StatusMessage = "Skin reload error (see details)";
                StatusChanged?.Invoke();
            }
        }

        public void StartWatching()
        {
            isWatching = true;

            if (SourceDirectory != null)
            {
                if (Directory.Exists(StylesDirectory) && cssWatcher == null)
                {
                    cssWatcher = new FileSystemWatcher(StylesDirectory, "*.css")
                    {
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                        EnableRaisingEvents = true,
                    };
                    cssWatcher.Changed += onCssFileChanged;
                    cssWatcher.Created += onCssFileChanged;
                    cssWatcher.Renamed += onCssFileChanged;
                }

                if (razorWatcher == null)
                {
                    razorWatcher = new FileSystemWatcher(SourceDirectory, "*.razor")
                    {
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                        IncludeSubdirectories = false,
                        EnableRaisingEvents = true,
                    };
                    razorWatcher.Changed += onRazorFileChanged;
                    razorWatcher.Created += onRazorFileChanged;
                    razorWatcher.Renamed += onRazorFileChanged;
                }
            }

            if (SkinDirectory != null)
                attachSkinWatcher(SkinDirectory);

            string skinLabel = SkinDirectory != null ? $" + skin '{Path.GetFileName(SkinDirectory)}'" : string.Empty;
            StatusMessage = $"Skin Dev Mode watching (*.css, *.razor{skinLabel})";
            StatusChanged?.Invoke();
        }

        private void attachSkinWatcher(string dir)
        {
            if (skinWatcher != null || !Directory.Exists(dir))
                return;

            skinWatcher = new FileSystemWatcher(dir)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                IncludeSubdirectories = true,
                EnableRaisingEvents = true,
            };
            skinWatcher.Changed += onSkinFileChanged;
            skinWatcher.Created += onSkinFileChanged;
            skinWatcher.Deleted += onSkinFileChanged;
            skinWatcher.Renamed += onSkinFileChanged;
        }

        private void disposeSkinWatcher()
        {
            if (skinWatcher == null)
                return;

            skinWatcher.EnableRaisingEvents = false;
            skinWatcher.Changed -= onSkinFileChanged;
            skinWatcher.Created -= onSkinFileChanged;
            skinWatcher.Deleted -= onSkinFileChanged;
            skinWatcher.Renamed -= onSkinFileChanged;
            skinWatcher.Dispose();
            skinWatcher = null;
        }

        private void onSkinFileChanged(object sender, FileSystemEventArgs e)
        {
            if (disposed) return;

            string ext = Path.GetExtension(e.FullPath);

            // CSS edits/additions/deletions inside the skin hot-reload instantaneously WITHOUT refreshing components!
            if (ext.Equals(".css", StringComparison.OrdinalIgnoreCase))
            {
                onCssFileChanged(sender, e);
                return;
            }

            if (!ext.Equals(".razor", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            skinDebounceCts?.Cancel();
            skinDebounceCts = new CancellationTokenSource();
            var ct = skinDebounceCts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(220, ct).ConfigureAwait(false);
                    if (!ct.IsCancellationRequested && !disposed)
                    {
                        // Let DeclarativeSkinRuntime's SHA-256 fingerprint decide whether dotnet build is needed
                        // (so editing pure <skin-insert>/<skin-remove> patch files hot-reloads instantaneously!).
                        await reloadSkinInternalAsync(forceRecompileRazor: false, ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                }
            }, ct);
        }

        /// <summary>
        /// Reloads base.css + the active skin's stylesheets immediately WITHOUT refreshing/recreating any components!
        /// </summary>
        public void ReloadCssFromSourceOrEmbedded()
        {
            try
            {
                string baseCss = readCssFile("base.css");

                var baseSheet = CssParser.Parse(baseCss, "base.css");
                var allSheets = new List<CssStylesheet> { baseSheet };

                // Layer active skin stylesheets on top (hot-reloaded without refreshing components!)
                var skinSheets = rootContainer.SkinRuntime.LoadSkinStylesheets();
                allSheets.AddRange(skinSheets);

                var warnings = new List<string>();
                foreach (var s in allSheets)
                    warnings.AddRange(s.ParseWarnings);

                LastError = warnings.Count > 0 ? string.Join(" | ", warnings) : null;
                CssReloadCount++;
                string skinSuffix = skinSheets.Count > 0 ? $" + {ActiveSkinDisplayName}" : string.Empty;
                StatusMessage = $"CSS hot-reloaded (base{skinSuffix}) @ {DateTime.Now:HH:mm:ss} [no refresh]";

                rootContainer.ReloadCss(allSheets);
                StatusChanged?.Invoke();
            }
            catch (Exception ex)
            {
                LastError = $"CSS reload error: {ex.Message}";
                StatusChanged?.Invoke();
            }
        }

        /// <summary>
        /// Recompiles the <c>.razor</c> files from disk into a fresh collectible assembly and refreshes
        /// the mounted root component tree while keeping <see cref="DeclarativeRootContainer.Services"/> state intact.
        /// </summary>
        public void TriggerRazorReload()
        {
            if (SourceDirectory == null)
            {
                // Still allow refreshing the currently compiled component type
                ComponentReloadCount++;
                StatusMessage = $"Refreshed component @ {DateTime.Now:HH:mm:ss}";
                rootContainer.ReloadRootComponent();
                StatusChanged?.Invoke();
                return;
            }

            _ = compileAndSwapRazorAsync(CancellationToken.None);
        }

        private string readCssFile(string fileName)
        {
            if (SourceDirectory != null)
            {
                string diskPath = Path.Combine(StylesDirectory, fileName);
                if (File.Exists(diskPath))
                {
                    using var stream = new FileStream(diskPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    return reader.ReadToEnd();
                }
            }

            return embeddedCssLoader(fileName);
        }

        private void onCssFileChanged(object sender, FileSystemEventArgs e)
        {
            if (disposed) return;

            cssDebounceCts?.Cancel();
            cssDebounceCts = new CancellationTokenSource();
            var ct = cssDebounceCts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(80, ct).ConfigureAwait(false);
                    if (!ct.IsCancellationRequested && !disposed)
                        ReloadCssFromSourceOrEmbedded();
                }
                catch (OperationCanceledException)
                {
                }
            }, ct);
        }

        private void onRazorFileChanged(object sender, FileSystemEventArgs e)
        {
            if (disposed) return;

            razorDebounceCts?.Cancel();
            razorDebounceCts = new CancellationTokenSource();
            var ct = razorDebounceCts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    if (!ct.IsCancellationRequested && !disposed)
                        await compileAndSwapRazorAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }, ct);
        }

        private void onDotnetHotReload(Type[]? updatedTypes)
        {
            if (disposed) return;

            ComponentReloadCount++;
            StatusMessage = $".NET Hot Reload refresh @ {DateTime.Now:HH:mm:ss}";
            LastError = null;
            rootContainer.ReloadRootComponent();
            StatusChanged?.Invoke();
        }

        private async Task compileAndSwapRazorAsync(CancellationToken ct)
        {
            if (SourceDirectory == null)
                return;

            // Coalesce: if a compile is already running, remember that another one is needed once it finishes
            // (instead of silently dropping edits made during a multi-second build).
            if (Interlocked.Exchange(ref compileRunning, 1) == 1)
            {
                Interlocked.Exchange(ref compileRequested, 1);
                return;
            }

            try
            {
                do
                {
                    Interlocked.Exchange(ref compileRequested, 0);
                    await compileOnceAsync(ct).ConfigureAwait(false);
                }
                while (Interlocked.CompareExchange(ref compileRequested, 0, 1) == 1 && !disposed && !ct.IsCancellationRequested);
            }
            finally
            {
                Interlocked.Exchange(ref compileRunning, 0);
            }
        }

        private int compileRunning;
        private int compileRequested;

        private async Task compileOnceAsync(CancellationToken ct)
        {
            IsCompilingRazor = true;
            StatusMessage = "Compiling .razor components...";
            StatusChanged?.Invoke();

            try
            {
                // Only compile root menu .razor files (exclude Skins/ which are compiled separately by DeclarativeSkinRuntime)
                string[] razorFiles = Directory.GetFiles(SourceDirectory!, "*.razor", SearchOption.TopDirectoryOnly);
                if (razorFiles.Length == 0)
                    throw new InvalidOperationException($"No .razor files found in {SourceDirectory}");

                string nonce = Guid.NewGuid().ToString("N")[..6];
                string assemblyName = $"ToriiHotReload_{nonce}";
                string hotNamespace = $"Torii.HotReload.R{nonce}";

                // Apply any app-specific _Imports.razor namespace rewriter so hot-reloaded components resolve each other
                // from `hotNamespace` without tag collisions.
                var files = new List<RazorAssemblyCompiler.SourceFile>();
                foreach (string rf in razorFiles)
                {
                    string rel = Path.GetRelativePath(SourceDirectory!, rf);
                    string content = await File.ReadAllTextAsync(rf, ct).ConfigureAwait(false);
                    if (Path.GetFileName(rf).Equals("_Imports.razor", StringComparison.OrdinalIgnoreCase) && hotReloadImportsRewriter != null)
                        content = hotReloadImportsRewriter(content, hotNamespace);

                    files.Add(new RazorAssemblyCompiler.SourceFile(rel, content));
                }

                byte[] dllBytes = await RazorAssemblyCompiler.CompileAsync(assemblyName, hotNamespace, files, ct).ConfigureAwait(false);

                var newAlc = new CollectibleHotReloadContext();
                using var ms = new MemoryStream(dllBytes);
                Assembly reloadedAsm = newAlc.LoadFromStream(ms);

                Type? updatedRoot = reloadedAsm.GetTypes()
                    .FirstOrDefault(t => typeof(IComponent).IsAssignableFrom(t)
                                         && t.Name.Equals(rootComponentTypeName, StringComparison.Ordinal));

                if (updatedRoot == null)
                {
                    newAlc.Unload();
                    throw new InvalidOperationException($"Could not locate component '{rootComponentTypeName}' in hot-reloaded assembly.");
                }

                var oldAlc = currentHotReloadAlc;
                currentHotReloadAlc = newAlc;

                LastError = null;
                ComponentReloadCount++;
                StatusMessage = $"Razor hot-reloaded (#{ComponentReloadCount}) @ {DateTime.Now:HH:mm:ss}";

                rootContainer.ReloadRootComponent(updatedRoot);
                StatusChanged?.Invoke();

                if (oldAlc != null)
                {
                    RazorAssemblyCompiler.ClearBlazorTypeCaches();
                    oldAlc.Unload();
                }
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "Razor compile cancelled";
                StatusChanged?.Invoke();
            }
            catch (Exception ex)
            {
                Logger.Log($"[DeclarativeUI] Razor hot-reload failed: {ex.Message}", LoggingTarget.Runtime, LogLevel.Important);
                LastError = ex.Message;
                StatusMessage = "Razor compile error (see details)";
                StatusChanged?.Invoke();
            }
            finally
            {
                IsCompilingRazor = false;
            }
        }

        public void Dispose()
        {
            disposed = true;
            DeclarativeMetadataUpdateHandler.ApplicationUpdated -= onDotnetHotReload;
            skinLoadCts?.Cancel();
            cssDebounceCts?.Cancel();
            razorDebounceCts?.Cancel();
            skinDebounceCts?.Cancel();

            disposeSkinWatcher();

            if (cssWatcher != null)
            {
                cssWatcher.EnableRaisingEvents = false;
                cssWatcher.Changed -= onCssFileChanged;
                cssWatcher.Created -= onCssFileChanged;
                cssWatcher.Renamed -= onCssFileChanged;
                cssWatcher.Dispose();
                cssWatcher = null;
            }

            if (razorWatcher != null)
            {
                razorWatcher.EnableRaisingEvents = false;
                razorWatcher.Changed -= onRazorFileChanged;
                razorWatcher.Created -= onRazorFileChanged;
                razorWatcher.Renamed -= onRazorFileChanged;
                razorWatcher.Dispose();
                razorWatcher = null;
            }

            if (currentHotReloadAlc != null)
            {
                RazorAssemblyCompiler.ClearBlazorTypeCaches();
                currentHotReloadAlc.Unload();
                currentHotReloadAlc = null;
            }
        }

        private sealed class CollectibleHotReloadContext : AssemblyLoadContext
        {
            public CollectibleHotReloadContext()
                : base(isCollectible: true)
            {
            }

            protected override Assembly? Load(AssemblyName assemblyName) => null;
        }
    }
}
