// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;

namespace osu.Framework.Graphics.Declarative.Primitives
{
    /// <summary>
    /// Formats declarative DOM node labels and structured DOM/CSS inspector sections
    /// for <c>osu.Framework</c>'s built-in <c>DrawVisualiser</c> (<c>Ctrl+F1</c>).
    /// </summary>
    public static class DeclarativeDomInspectorHelper
    {
        public static string? FormatLabel(DeclarativeNode? node)
        {
            if (node == null)
                return null;

            string skinTag = node.IsRemovedBySkin
                ? " [REMOVED]"
                : (node.SkinExtensionOrigin != null
                    ? $" [+SKIN:{node.SkinExtensionOrigin}]"
                    : (node.IsSkinOverride ? " [OVERRIDE]" : string.Empty));

            string textSnippet = !string.IsNullOrEmpty(node.TextContent)
                ? $" \"{truncate(node.TextContent, 24)}\""
                : string.Empty;

            string states = node.PseudoStates != StylePseudoState.None
                ? $" [{node.PseudoStates}]"
                : string.Empty;

            return $"{node.GetDisplayLabel()}{skinTag}{textSnippet}{states}";
        }

        public static IEnumerable<(string Section, IEnumerable<(string Key, string Value)> Entries)> GetSections(DeclarativeNode? node)
        {
            if (node == null)
                yield break;

            var d = node.Drawable;

            // 1. DOM NODE
            var domEntries = new List<(string, string)>
            {
                ("Tag / ID", $"<{node.TagName}>  (#{node.NodeId})"),
                ("Kind", node.IsCustomComponent
                    ? $"Custom Razor Component ({node.ComponentInstance?.GetType().FullName})"
                    : "Framework Primitive"),
                ("Part / Owner", $"{(node.PartName ?? "(none)")}  ·  Owner: {(node.OwnerComponent?.TagName ?? "(root)")}"),
                ("Drawable", d.GetType().Name),
                ("Pseudo-States", node.PseudoStates == StylePseudoState.None ? "None" : node.PseudoStates.ToString()),
            };

            if (node.IsSkinOverride || node.SkinExtensionOrigin != null || node.IsRemovedBySkin)
            {
                string skinRole = node.IsRemovedBySkin
                    ? "Removed by active skin patch"
                    : (node.SkinExtensionOrigin != null
                        ? $"Injected by skin ({node.SkinExtensionOrigin})"
                        : "Overridden by skin component");
                domEntries.Add(("Skin Status", skinRole));
            }

            if (!string.IsNullOrEmpty(node.TextContent))
                domEntries.Add(("Text", $"\"{node.TextContent}\""));

            yield return ("DOM NODE", domEntries);

            // 2. ATTRIBUTES / PROPS
            var attrEntries = node.Attributes
                .Where(kv => !kv.Key.StartsWith("__", StringComparison.Ordinal))
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => (kv.Key, kv.Value))
                .ToList();

            if (attrEntries.Count > 0)
                yield return ("ATTRIBUTES / PROPS", attrEntries);

            // 3. INLINE STYLE
            if (node.InlineStyles.Count > 0)
            {
                yield return ("INLINE STYLE", node.InlineStyles
                    .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(kv => (kv.Key, kv.Value))
                    .ToList());
            }

            // 4. MATCHED CSS RULES
            yield return ($"MATCHED CSS RULES ({node.MatchedSelectors.Count})",
                node.MatchedSelectors.Select(sel => (string.Empty, sel)).ToList());

            // 5. COMPUTED CSS
            yield return ($"COMPUTED CSS ({node.ComputedDeclarations.Count})",
                node.ComputedDeclarations
                    .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(kv => (kv.Key, kv.Value))
                    .ToList());

            // 6. STYLE WARNINGS
            if (node.StyleWarnings.Count > 0)
                yield return ($"STYLE WARNINGS ({node.StyleWarnings.Count})", node.StyleWarnings.Select(w => ("⚠", w)).ToList());

            // 7. TRANSITIONS
            if (node.ActiveTransitions.Count > 0)
            {
                yield return ("TRANSITIONS", node.ActiveTransitions
                    .Select(t => (t.Property, $"{t.DurationMs:0}ms {t.Easing} delay {t.DelayMs:0}ms"))
                    .ToList());
            }

            // 8. OUTER (TAG) STYLES
            if (node.OuterInlineStyles.Count > 0)
            {
                yield return ("STYLE FROM COMPONENT TAG", node.OuterInlineStyles
                    .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(kv => (kv.Key, kv.Value))
                    .ToList());
            }

            // 9. LIVE ENGINE CSS VARS
            var cssEngine = node.FindCssEngine();
            if (cssEngine != null && cssEngine.LiveEngineVariables.Count > 0)
            {
                yield return ("LIVE ENGINE CSS VARS", cssEngine.LiveEngineVariables
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => (kv.Key, kv.Value))
                    .ToList());
            }
        }

        private static string truncate(string s, int max)
            => s.Length <= max ? s : s[..max] + "…";
    }
}
