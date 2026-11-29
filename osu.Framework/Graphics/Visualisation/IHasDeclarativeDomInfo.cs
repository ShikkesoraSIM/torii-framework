// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;

namespace osu.Framework.Graphics.Visualisation
{
    /// <summary>
    /// Optional interface implemented by drawables participating in a declarative UI DOM tree
    /// so <see cref="DrawVisualiser"/> (<c>Ctrl+F1</c>) displays their DOM tags, parts, skin overrides/extensions,
    /// and exposes a live <c>DOM / CSS</c> inspector tab.
    /// </summary>
    public interface IHasDeclarativeDomInfo
    {
        /// <summary>
        /// Concise DOM label shown in <see cref="DrawVisualiser"/>'s tree (e.g. <c>&lt;MenuButton variant="play"&gt; [OVERRIDE]</c>).
        /// </summary>
        string? DomDisplayLabel { get; }

        /// <summary>
        /// Structured inspector sections (Section Header -&gt; Key/Value rows) shown in <see cref="DrawVisualiser"/>'s <c>Dom</c> tab.
        /// </summary>
        IEnumerable<(string Section, IEnumerable<(string Key, string Value)> Entries)> GetDomInspectorSections();
    }
}
