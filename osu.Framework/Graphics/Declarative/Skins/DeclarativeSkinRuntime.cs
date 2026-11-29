// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Newtonsoft.Json;
using osu.Framework.Logging;
using osu.Framework.Graphics.Declarative.Css;
using osu.Framework.Graphics.Declarative.DevTools;

namespace osu.Framework.Graphics.Declarative.Skins
{
    /// <summary>
    /// Parsed skin directives discovered inside a single <c>.razor</c> file in a skin folder.
    /// </summary>
    public sealed class ParsedSkinRazorFile
    {
        public string FullPath { get; init; } = string.Empty;
        public string RelativePath { get; init; } = string.Empty;
        public string ComponentName { get; init; } = string.Empty;

        /// <summary>
        /// Non-null when the file declares <c>&lt;host override="TargetTag"&gt;</c>.
        /// </summary>
        public string? OverrideTargetTag { get; set; }

        /// <summary>
        /// Non-null when the file declares <c>&lt;host insert="outside-after" selector="..."&gt;</c>.
        /// </summary>
        public (SkinInsertPosition Position, string Selector)? HostInsertDirective { get; set; }

        /// <summary>
        /// Inline <c>&lt;skin-insert&gt;</c>, <c>&lt;skin-remove&gt;</c>, or <c>&lt;host remove selector="..." /&gt;</c>
        /// patches declared in this file.
        /// </summary>
        public List<ParsedInlinePatch> InlinePatches { get; } = new();

        /// <summary>
        /// True when this <c>.razor</c> file defines a component that should be compiled by the Razor SDK
        /// (as opposed to a pure <c>&lt;skin-insert&gt;</c>/<c>&lt;skin-remove&gt;</c> patch file).
        /// </summary>
        public bool RequiresRazorCompilation { get; set; }
    }

    public sealed class ParsedInlinePatch
    {
        public SkinPatchAction Action { get; init; }
        public SkinInsertPosition Position { get; init; }
        public string Selector { get; init; } = string.Empty;
        public string? Markup { get; init; }
        public IReadOnlyDictionary<string, string>? Parameters { get; init; }
    }

    /// <summary>
    /// Scans <c>.razor</c> files in a skin folder for declarative skin directives on <c>&lt;host&gt;</c>
    /// and special <c>&lt;skin-insert&gt;</c> / <c>&lt;skin-remove&gt;</c> tags — eliminating JSON patch wiring!
    /// </summary>
    public static class SkinRazorDirectiveParser
    {
        private static readonly Regex razorCommentRegex = new(@"@\*[\s\S]*?\*@", RegexOptions.Compiled);
        private static readonly Regex htmlCommentRegex = new(@"<!--[\s\S]*?-->", RegexOptions.Compiled);
        private static readonly Regex hostOpenTagRegex = new(@"<host\b(?<attrs>[^>]*?)(?<selfClose>/?)>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex skinInsertRegex = new(@"<skin-insert\b(?<attrs>[^>]*?)>(?<body>[\s\S]*?)</skin-insert>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex skinSetRegex = new(@"<skin-set\b(?<attrs>[^>]*?)(?:/\s*>|>\s*</skin-set>)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex skinRemoveRegex = new(@"<skin-remove\b(?<attrs>[^>]*?)(?:/\s*>|>\s*</skin-remove>)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex attributeRegex = new(
            @"(?<name>[a-zA-Z_:][a-zA-Z0-9_:\-]*)(?:\s*=\s*(?:""(?<dq>[^""]*)""|'(?<sq>[^']*)'|(?<bare>[^\s/>]+)))?",
            RegexOptions.Compiled);

        public static ParsedSkinRazorFile Parse(string fullPath, string relativePath, string content)
        {
            string componentName = Path.GetFileNameWithoutExtension(fullPath);
            // Both Razor (@* *@) and HTML (<!-- -->) comments disable whatever they contain.
            string stripped = htmlCommentRegex.Replace(razorCommentRegex.Replace(content, string.Empty), string.Empty);

            var result = new ParsedSkinRazorFile
            {
                FullPath = fullPath,
                RelativePath = relativePath,
                ComponentName = componentName,
            };

            // 1. Scan special <skin-insert selector="..." position="...">...</skin-insert> tags
            bool hasPatchTags = false;
            foreach (Match m in skinInsertRegex.Matches(stripped))
            {
                hasPatchTags = true;
                var attrs = parseAttributes(m.Groups["attrs"].Value);
                if (!attrs.TryGetValue("selector", out string? selector) || string.IsNullOrWhiteSpace(selector))
                    continue;

                string? posStr = attrs.TryGetValue("position", out string? p) ? p
                    : (attrs.TryGetValue("insert", out string? ins) ? ins : null);

                string body = m.Groups["body"].Value.Trim();
                if (string.IsNullOrEmpty(body))
                    continue;

                result.InlinePatches.Add(new ParsedInlinePatch
                {
                    Action = SkinPatchAction.Insert,
                    Position = CompiledSkinPatch.ParsePosition(posStr),
                    Selector = selector.Trim(),
                    Markup = body,
                });
            }

            // 2. Scan special <skin-remove selector="..." /> tags
            foreach (Match m in skinRemoveRegex.Matches(stripped))
            {
                hasPatchTags = true;
                var attrs = parseAttributes(m.Groups["attrs"].Value);
                if (!attrs.TryGetValue("selector", out string? selector) || string.IsNullOrWhiteSpace(selector))
                    continue;

                result.InlinePatches.Add(new ParsedInlinePatch
                {
                    Action = SkinPatchAction.Remove,
                    Selector = selector.Trim(),
                });
            }

            // 2b. Scan <skin-set selector="..." Param="value" ... /> tags (component parameter changes)
            foreach (Match m in skinSetRegex.Matches(stripped))
            {
                hasPatchTags = true;
                var attrs = parseAttributes(m.Groups["attrs"].Value);
                if (!attrs.Remove("selector", out string? selector) || string.IsNullOrWhiteSpace(selector))
                    continue;

                if (attrs.Count == 0)
                    continue;

                result.InlinePatches.Add(new ParsedInlinePatch
                {
                    Action = SkinPatchAction.Set,
                    Selector = selector.Trim(),
                    Parameters = attrs,
                });
            }

            // 3. Scan <host ...> tag directives (override / insert / remove)
            var hostMatch = hostOpenTagRegex.Match(stripped);
            if (hostMatch.Success)
            {
                var attrs = parseAttributes(hostMatch.Groups["attrs"].Value);

                bool isHostRemove = attrs.ContainsKey("remove")
                                    || (attrs.TryGetValue("action", out string? act) && act.Equals("remove", StringComparison.OrdinalIgnoreCase));

                if (isHostRemove && attrs.TryGetValue("selector", out string? remSel) && !string.IsNullOrWhiteSpace(remSel))
                {
                    result.InlinePatches.Add(new ParsedInlinePatch
                    {
                        Action = SkinPatchAction.Remove,
                        Selector = remSel.Trim(),
                    });
                    result.RequiresRazorCompilation = false;
                    return result;
                }

                if (attrs.TryGetValue("override", out string? overrideTarget))
                {
                    result.OverrideTargetTag = string.IsNullOrWhiteSpace(overrideTarget) ? componentName : overrideTarget.Trim();
                }

                bool hasInsert = attrs.TryGetValue("insert", out string? insertPos)
                                 || (attrs.TryGetValue("action", out string? insAct) && insAct.Equals("insert", StringComparison.OrdinalIgnoreCase));

                if (hasInsert && attrs.TryGetValue("selector", out string? insSel) && !string.IsNullOrWhiteSpace(insSel))
                {
                    string? posRaw = !string.IsNullOrWhiteSpace(insertPos)
                        ? insertPos
                        : (attrs.TryGetValue("position", out string? p) ? p : null);

                    result.HostInsertDirective = (CompiledSkinPatch.ParsePosition(posRaw), insSel.Trim());
                }

                result.RequiresRazorCompilation = true;
                return result;
            }

            // Pure patch file (<skin-insert>/<skin-remove> with no <host>) needs zero C# compilation!
            result.RequiresRazorCompilation = !hasPatchTags;
            return result;
        }

        private static Dictionary<string, string> parseAttributes(string raw)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in attributeRegex.Matches(raw))
            {
                string name = m.Groups["name"].Value;
                if (string.IsNullOrEmpty(name)) continue;

                string val = m.Groups["dq"].Success ? WebUtility.HtmlDecode(m.Groups["dq"].Value)
                    : (m.Groups["sq"].Success ? WebUtility.HtmlDecode(m.Groups["sq"].Value)
                        : (m.Groups["bare"].Success ? m.Groups["bare"].Value : string.Empty));

                dict[name] = val;
            }
            return dict;
        }
    }

    /// <summary>
    /// Custom <see cref="IComponentActivator"/> that transparently swaps any overridden component
    /// (such as <c>MenuButton</c>) with the active declarative skin's compiled <c>.razor</c> component!
    /// </summary>
    public sealed class SkinComponentActivator : IComponentActivator
    {
        // Swapped atomically so skin reloads on background threads never race with component instantiation.
        private volatile Dictionary<string, Type> overridesByTag = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<(Type Original, Type Override), bool> compatibility = new();

        public void SetOverrides(IReadOnlyDictionary<string, Type> overrides)
        {
            var next = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in overrides)
                next[k] = v;

            overridesByTag = next;
            compatibility.Clear();
        }

        public bool IsOverridden(Type componentType) => resolveOverride(componentType) != null;

        public IComponent CreateInstance(Type componentType)
        {
            Type targetType = resolveOverride(componentType) ?? componentType;

            return (IComponent)(System.Activator.CreateInstance(targetType)
                                ?? throw new InvalidOperationException($"Failed to instantiate component {targetType.FullName}"));
        }

        /// <summary>
        /// Overrides are matched by full type name first, then by simple name (the tag name used in <c>&lt;host override="..."&gt;</c>).
        /// An override that cannot accept every parameter of the original component is rejected (Blazor would throw while
        /// setting parameters), and the original component is used instead.
        /// </summary>
        private Type? resolveOverride(Type componentType)
        {
            var map = overridesByTag;

            if (!map.TryGetValue(componentType.FullName ?? componentType.Name, out var overrideType)
                && !map.TryGetValue(componentType.Name, out overrideType))
                return null;

            if (overrideType == componentType)
                return null;

            bool ok = compatibility.GetOrAdd((componentType, overrideType), key =>
            {
                string? problem = findIncompatibility(key.Original, key.Override);
                if (problem != null)
                    Logger.Log($"[DeclarativeSkin] Ignoring override {key.Override.Name} for {key.Original.Name}: {problem}", LoggingTarget.Runtime, LogLevel.Important);
                return problem == null;
            });

            return ok ? overrideType : null;
        }

        private static string? findIncompatibility(Type original, Type replacement)
        {
            if (!typeof(IComponent).IsAssignableFrom(replacement))
                return "it is not a component";

            if (replacement.GetConstructor(Type.EmptyTypes) == null)
                return "it has no parameterless constructor";

            var replacementParams = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);
            bool replacementCapturesUnmatched = false;

            foreach (var p in replacement.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                var attr = p.GetCustomAttribute<ParameterAttribute>();
                if (attr == null) continue;

                replacementParams[p.Name] = p;
                replacementCapturesUnmatched |= attr.CaptureUnmatchedValues;
            }

            foreach (var p in original.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                var attr = p.GetCustomAttribute<ParameterAttribute>();
                if (attr == null) continue;

                if (attr.CaptureUnmatchedValues)
                {
                    if (!replacementCapturesUnmatched)
                        return $"the original captures unmatched attributes ({p.Name}) but the override doesn't";
                    continue;
                }

                if (!replacementParams.TryGetValue(p.Name, out var rp))
                {
                    if (!replacementCapturesUnmatched)
                        return $"missing [Parameter] {p.Name}";
                    continue;
                }

                if (!rp.PropertyType.IsAssignableFrom(p.PropertyType))
                    return $"[Parameter] {p.Name} is {rp.PropertyType.Name}, expected {p.PropertyType.Name}";
            }

            return null;
        }
    }

    /// <summary>
    /// Folder-scanning declarative UI skin runtime:
    /// - Scans all <c>*.css</c> files in the skin folder (hot-reloaded without component refresh)
    /// - Scans all <c>*.razor</c> files for:
    ///   - Component overrides (<c>&lt;host override="MenuButton"&gt;</c>)
    ///   - Component extensions (<c>&lt;host insert="inside-before|inside-after|outside-before|outside-after" selector="..."&gt;</c>)
    ///   - Inline DOM patches (<c>&lt;skin-insert selector="..." position="..."&gt;</c> &amp; <c>&lt;skin-remove selector="..." /&gt;</c>)
    /// - Optional <c>skin.json</c> holds only metadata (<c>name</c>, <c>author</c>, <c>version</c>, <c>enabled</c>).
    /// </summary>
    public sealed class DeclarativeSkinRuntime : IDisposable
    {
        public string? SkinDirectory { get; private set; }
        public SkinManifest? Manifest { get; private set; }
        /// <summary>
        /// Whether the skin is active: enabled in <c>skin.json</c> and not toggled off at runtime (<see cref="SetEnabled"/>).
        /// </summary>
        public bool IsEnabled
        {
            get => manifestEnabled && !userDisabled;
            set => SetEnabled(value);
        }

        public string? LastError { get; private set; }

        public SkinComponentActivator Activator { get; } = new();

        /// <summary>
        /// Current patch list. The list instance is immutable and replaced atomically on reload, so readers on the update thread
        /// can iterate it safely while a reload runs in the background.
        /// </summary>
        public IReadOnlyList<CompiledSkinPatch> CompiledPatches => compiledPatches;

        private volatile IReadOnlyList<CompiledSkinPatch> compiledPatches = Array.Empty<CompiledSkinPatch>();
        private volatile bool manifestEnabled = true;
        private volatile bool userDisabled;
        private readonly SemaphoreSlim loadLock = new(1, 1);

        /// <summary>
        /// Additional <c>@using ...</c> directives automatically included when compiling skin <c>.razor</c> files
        /// (e.g. game-specific controllers and namespaces).
        /// </summary>
        public List<string> ExtraRazorImports { get; } = new();

        private volatile Dictionary<string, Type> compiledTypesByRelPath = new(StringComparer.OrdinalIgnoreCase);
        private volatile Dictionary<string, string> activeOverridePathsByTag = new(StringComparer.OrdinalIgnoreCase);
        private AssemblyLoadContext? skinAlc;
        private string? lastRazorFingerprint;
        private string? lastFailedFingerprint;
        private string? lastCompileError;
        private string? lastStructureSignature;

        /// <summary>
        /// Locates a named skin directory (preferring live source checkout in dev mode, falling back to output dir).
        /// </summary>
        public static string? LocateSkinDirectory(string skinName = "demo-skin", params string[] extraRelativeRoots)
        {
            string? envOverride = Environment.GetEnvironmentVariable("TORII_SKIN_DIR");
            if (!string.IsNullOrEmpty(envOverride) && Directory.Exists(envOverride))
                return envOverride;

            if (Directory.Exists(skinName))
                return skinName;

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
                    foreach (string relRoot in extraRelativeRoots)
                    {
                        string candidate = Path.Combine(dir.FullName, relRoot, skinName);
                        if (Directory.Exists(candidate))
                            return candidate;
                    }

                    string directSkins = Path.Combine(dir.FullName, "Skins", skinName);
                    if (Directory.Exists(directSkins))
                        return directSkins;
                }
            }

            return null;
        }

        /// <summary>
        /// Scans the skin folder for optional metadata (<c>skin.json</c>) and all <c>*.razor</c> files,
        /// compiling any component files whose contents changed and building the active override &amp; patch tables.
        /// Returns <c>true</c> if component overrides or DOM patches changed (requiring a component tree refresh).
        /// </summary>
        public async Task<bool> LoadOrReloadSkinAsync(string skinDir, bool forceRecompileRazor = false, CancellationToken ct = default)
        {
            // Loads are serialised; everything is computed into locals and published at the end with atomic swaps.
            await loadLock.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                return await loadInternalAsync(skinDir, forceRecompileRazor, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LastError = ex.Message;
                throw;
            }
            finally
            {
                loadLock.Release();
            }
        }

        private async Task<bool> loadInternalAsync(string skinDir, bool forceRecompileRazor, CancellationToken ct)
        {
            if (!string.Equals(SkinDirectory, skinDir, StringComparison.Ordinal))
                userDisabled = false;

            SkinDirectory = skinDir;

            if (!Directory.Exists(skinDir))
            {
                LastError = $"Skin directory not found: {skinDir}";
                return false;
            }

            // Optional metadata-only skin.json (if absent, derive defaults from directory name)
            string manifestPath = Path.Combine(skinDir, "skin.json");
            SkinManifest manifest;
            if (File.Exists(manifestPath))
            {
                string json = await readTextSharedAsync(manifestPath, ct).ConfigureAwait(false);
                manifest = JsonConvert.DeserializeObject<SkinManifest>(json)
                           ?? new SkinManifest { Name = Path.GetFileName(skinDir) };
            }
            else
            {
                manifest = new SkinManifest { Name = Path.GetFileName(skinDir), Enabled = true };
            }

            Manifest = manifest;
            manifestEnabled = manifest.Enabled;

            if (!manifest.Enabled)
            {
                Activator.SetOverrides(new Dictionary<string, Type>());
                compiledPatches = Array.Empty<CompiledSkinPatch>();
                LastError = null;
                return true;
            }

            // Scan all .razor files in the skin folder
            string[] allRazorFiles = Directory.GetFiles(skinDir, "*.razor", SearchOption.AllDirectories);
            Array.Sort(allRazorFiles, StringComparer.OrdinalIgnoreCase);

            var parsedFiles = new List<ParsedSkinRazorFile>();
            var compilableFiles = new List<string>();
            string? customImportsPath = null;

            foreach (string rf in allRazorFiles)
            {
                if (Path.GetFileName(rf).Equals("_Imports.razor", StringComparison.OrdinalIgnoreCase))
                {
                    customImportsPath = rf;
                    continue;
                }

                string rel = normalizeRelPath(Path.GetRelativePath(skinDir, rf));
                string text = await readTextSharedAsync(rf, ct).ConfigureAwait(false);
                var parsed = SkinRazorDirectiveParser.Parse(rf, rel, text);
                parsedFiles.Add(parsed);

                if (parsed.RequiresRazorCompilation)
                    compilableFiles.Add(rf);
            }

            if (customImportsPath != null && compilableFiles.Count > 0)
                compilableFiles.Insert(0, customImportsPath);

            // Only invoke dotnet build if compilable .razor components actually exist AND changed
            bool razorRecompiled = false;
            string? compileError = null;
            var typesByRelPath = compiledTypesByRelPath;

            if (compilableFiles.Count == 0)
            {
                typesByRelPath = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
                lastRazorFingerprint = null;
                lastFailedFingerprint = null;
            }
            else
            {
                string fingerprint = await computeFingerprintAsync(compilableFiles, ct).ConfigureAwait(false);

                if (forceRecompileRazor || !string.Equals(fingerprint, lastRazorFingerprint, StringComparison.Ordinal))
                {
                    if (!forceRecompileRazor && string.Equals(fingerprint, lastFailedFingerprint, StringComparison.Ordinal))
                    {
                        // Same sources that failed last time: don't rebuild on every CSS/patch save, keep reporting the error.
                        compileError = lastCompileError;
                    }
                    else
                    {
                        try
                        {
                            typesByRelPath = await compileSkinRazorAssemblyAsync(skinDir, compilableFiles, ct).ConfigureAwait(false);
                            lastRazorFingerprint = fingerprint;
                            lastFailedFingerprint = null;
                            lastCompileError = null;
                            razorRecompiled = true;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // A broken component must not take the rest of the skin down: stylesheets and patches still load,
                            // and components keep their last successfully compiled version (if any).
                            compileError = lastCompileError = ex.Message;
                            lastFailedFingerprint = fingerprint;
                            Logger.Log($"[DeclarativeSkin] Component compile failed; keeping previously compiled components. {ex.Message}", LoggingTarget.Runtime, LogLevel.Important);
                        }
                    }
                }
            }

            // Build overrides & patches discovered from scanned .razor files
            var overridePaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var overrideMap = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
            var patches = new List<CompiledSkinPatch>();
            int patchIdx = 0;

            foreach (var pf in parsedFiles)
            {
                // 1. Component override (<host override="MenuButton">)
                if (!string.IsNullOrWhiteSpace(pf.OverrideTargetTag))
                {
                    if (typesByRelPath.TryGetValue(pf.RelativePath, out var compiledType))
                    {
                        overridePaths[pf.OverrideTargetTag] = pf.RelativePath;
                        overrideMap[pf.OverrideTargetTag] = compiledType;
                    }
                    else
                    {
                        Logger.Log($"[DeclarativeSkin] Override '{pf.OverrideTargetTag}' in '{pf.RelativePath}' failed to resolve compiled type.", LoggingTarget.Runtime, LogLevel.Important);
                    }
                }

                // 2. Component extension (<host insert="..." selector="...">)
                if (pf.HostInsertDirective is { } insertDir)
                {
                    var selector = CssParser.parseSelector(insertDir.Selector);
                    if (!selector.IsValid)
                        Logger.Log($"[DeclarativeSkin] '{pf.RelativePath}': invalid selector '{insertDir.Selector}' ({selector.Error})", LoggingTarget.Runtime, LogLevel.Important);
                    else if (typesByRelPath.TryGetValue(pf.RelativePath, out var compType))
                    {
                        patches.Add(new CompiledSkinPatch
                        {
                            PatchIndex = patchIdx++,
                            Action = SkinPatchAction.Insert,
                            Position = insertDir.Position,
                            Selector = selector,
                            RawSelector = insertDir.Selector,
                            ComponentType = compType,
                            SourceFile = pf.RelativePath,
                        });
                    }
                }

                // 3. Inline patches (<skin-insert>, <skin-remove>, <host remove>)
                foreach (var inline in pf.InlinePatches)
                {
                    var selector = CssParser.parseSelector(inline.Selector);
                    if (!selector.IsValid)
                    {
                        Logger.Log($"[DeclarativeSkin] '{pf.RelativePath}': invalid selector '{inline.Selector}' ({selector.Error})", LoggingTarget.Runtime, LogLevel.Important);
                        continue;
                    }

                    patches.Add(new CompiledSkinPatch
                    {
                        PatchIndex = patchIdx++,
                        Action = inline.Action,
                        Position = inline.Position,
                        Selector = selector,
                        RawSelector = inline.Selector,
                        Markup = inline.Markup,
                        Parameters = inline.Parameters,
                        SourceFile = pf.RelativePath,
                    });
                }
            }

            // Publish atomically.
            compiledTypesByRelPath = typesByRelPath;
            activeOverridePathsByTag = overridePaths;
            compiledPatches = patches.AsReadOnly();
            Activator.SetOverrides(IsEnabled ? overrideMap : new Dictionary<string, Type>());

            if (compilableFiles.Count == 0 && skinAlc != null)
            {
                var old = skinAlc;
                skinAlc = null;
                RazorAssemblyCompiler.ClearBlazorTypeCaches();
                old.Unload();
            }

            LastError = compileError;

            // Rebuild the component tree when anything structural changed (including patches being removed or commented out),
            // so patches that no longer exist are undone.
            var signature = new StringBuilder();
            foreach (var (tag, type) in overrideMap.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                signature.Append("override:").Append(tag).Append('=').Append(type.AssemblyQualifiedName).Append('\n');
            foreach (var patch in patches)
                signature.Append("patch:").Append(patch.Action).Append('|').Append(patch.Position).Append('|').Append(patch.RawSelector)
                         .Append('|').Append(patch.ComponentType?.AssemblyQualifiedName).Append('|').Append(patch.Markup).Append('\n');

            string structure = signature.ToString();
            bool structureChanged = !string.Equals(structure, lastStructureSignature, StringComparison.Ordinal);
            lastStructureSignature = structure;

            return razorRecompiled || structureChanged;
        }

        /// <summary>
        /// Scans and parses all <c>*.css</c> stylesheets anywhere in the active skin folder (fast — zero component refresh!).
        /// </summary>
        public List<CssStylesheet> LoadSkinStylesheets()
        {
            var sheets = new List<CssStylesheet>();
            if (!IsEnabled || SkinDirectory == null || !Directory.Exists(SkinDirectory))
                return sheets;

            string[] cssFiles = Directory.GetFiles(SkinDirectory, "*.css", SearchOption.AllDirectories);
            Array.Sort(cssFiles, StringComparer.OrdinalIgnoreCase);

            foreach (string fullPath in cssFiles)
            {
                if (!File.Exists(fullPath)) continue;

                string relPath = normalizeRelPath(Path.GetRelativePath(SkinDirectory, fullPath));
                using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                string css = reader.ReadToEnd();
                sheets.Add(CssParser.Parse(css, $"skin/{relPath}"));
            }

            return sheets;
        }

        public void UnloadSkin()
        {
            SkinDirectory = null;
            Manifest = null;
            manifestEnabled = false;
            userDisabled = false;
            LastError = null;
            Activator.SetOverrides(new Dictionary<string, Type>());
            compiledPatches = Array.Empty<CompiledSkinPatch>();
            compiledTypesByRelPath = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
            activeOverridePathsByTag = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            lastRazorFingerprint = null;
            lastFailedFingerprint = null;
            lastCompileError = null;
            lastStructureSignature = null;

            if (skinAlc != null)
            {
                var old = skinAlc;
                skinAlc = null;
                RazorAssemblyCompiler.ClearBlazorTypeCaches();
                old.Unload();
            }
        }

        /// <summary>
        /// Toggles the skin at runtime (e.g. <c>Ctrl+Shift+S</c>). The choice survives reloads of the same skin folder.
        /// </summary>
        public void SetEnabled(bool enabled)
        {
            userDisabled = !enabled;

            if (!IsEnabled)
            {
                Activator.SetOverrides(new Dictionary<string, Type>());
                return;
            }

            var types = compiledTypesByRelPath;
            var overrideMap = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
            foreach (var (tag, relPath) in activeOverridePathsByTag)
            {
                if (types.TryGetValue(relPath, out var t))
                    overrideMap[tag] = t;
            }

            Activator.SetOverrides(overrideMap);
        }

        private async Task<Dictionary<string, Type>> compileSkinRazorAssemblyAsync(string skinDir, List<string> razorFiles, CancellationToken ct)
        {
            string nonce = Guid.NewGuid().ToString("N")[..6];
            string assemblyName = $"ToriiSkin_{nonce}";
            string skinNamespace = $"Torii.Skin.S{nonce}";

            var files = new List<RazorAssemblyCompiler.SourceFile>();
            bool hasCustomImports = razorFiles.Any(f => Path.GetFileName(f).Equals("_Imports.razor", StringComparison.OrdinalIgnoreCase));

            if (!hasCustomImports)
            {
                var importsBuilder = new StringBuilder();
                importsBuilder.AppendLine("@using System");
                importsBuilder.AppendLine("@using System.Collections.Generic");
                importsBuilder.AppendLine("@using Microsoft.AspNetCore.Components");
                importsBuilder.AppendLine("@using osu.Framework.Extensions.Color4Extensions");
                importsBuilder.AppendLine("@using osu.Framework.Graphics");
                importsBuilder.AppendLine("@using osu.Framework.Graphics.Containers");
                importsBuilder.AppendLine("@using osu.Framework.Graphics.Sprites");
                importsBuilder.AppendLine("@using osu.Framework.Graphics.Declarative.Primitives");
                importsBuilder.AppendLine("@using osu.Framework.Graphics.Declarative.Razor");
                importsBuilder.AppendLine("@using osuTK");
                importsBuilder.AppendLine("@using osuTK.Graphics");
                foreach (string extra in ExtraRazorImports)
                    importsBuilder.AppendLine(extra);
                importsBuilder.AppendLine($"@using {skinNamespace}");
                files.Add(new RazorAssemblyCompiler.SourceFile("_Imports.razor", importsBuilder.ToString()));
            }

            var nameToRelPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (string rf in razorFiles)
            {
                string rel = Path.GetRelativePath(skinDir, rf);
                string content = await readTextSharedAsync(rf, ct).ConfigureAwait(false);
                files.Add(new RazorAssemblyCompiler.SourceFile(rel, content));
                nameToRelPath[Path.GetFileNameWithoutExtension(rf)] = normalizeRelPath(rel);
            }

            byte[] bytes = await RazorAssemblyCompiler.CompileAsync(assemblyName, skinNamespace, files, ct).ConfigureAwait(false);

            var newAlc = new CollectibleSkinContext();
            using var ms = new MemoryStream(bytes);
            Assembly asmLoaded = newAlc.LoadFromStream(ms);

            var types = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in asmLoaded.GetTypes())
            {
                if (!typeof(IComponent).IsAssignableFrom(t) || t.IsAbstract)
                    continue;

                if (nameToRelPath.TryGetValue(t.Name, out string? relPath))
                    types[relPath] = t;
            }

            var oldAlc = skinAlc;
            skinAlc = newAlc;

            if (oldAlc != null)
            {
                RazorAssemblyCompiler.ClearBlazorTypeCaches();
                oldAlc.Unload();
            }

            return types;
        }

        private static async Task<string> computeFingerprintAsync(IEnumerable<string> files, CancellationToken ct)
        {
            var sb = new StringBuilder();

            foreach (string f in files)
            {
                sb.Append(f).Append(':');
                sb.Append(await readTextSharedAsync(f, ct).ConfigureAwait(false));
                sb.Append('\n');
            }

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexString(hash);
        }

        private static async Task<string> readTextSharedAsync(string path, CancellationToken ct)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        }

        private static string normalizeRelPath(string path)
            => path.Replace('\\', '/').TrimStart('/');

        public void Dispose()
        {
            if (skinAlc != null)
            {
                RazorAssemblyCompiler.ClearBlazorTypeCaches();
                skinAlc.Unload();
                skinAlc = null;
            }

            loadLock.Dispose();
        }

        private sealed class CollectibleSkinContext : AssemblyLoadContext
        {
            public CollectibleSkinContext()
                : base(isCollectible: true)
            {
            }

            protected override Assembly? Load(AssemblyName assemblyName) => null;
        }
    }
}
