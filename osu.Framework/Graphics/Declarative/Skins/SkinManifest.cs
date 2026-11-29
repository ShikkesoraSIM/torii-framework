// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using osu.Framework.Graphics.Declarative.Css;

namespace osu.Framework.Graphics.Declarative.Skins
{
    public enum SkinPatchAction
    {
        Insert,
        Remove,

        /// <summary><c>&lt;skin-set selector="..." Param="value" /&gt;</c>: changes parameters of the matched component.</summary>
        Set,
    }

    public enum SkinInsertPosition
    {
        InsideBefore,
        InsideAfter,
        OutsideBefore,
        OutsideAfter,
    }

    /// <summary>
    /// Optional metadata loaded from <c>skin.json</c> inside a declarative UI skin folder.
    /// Stylesheets (<c>*.css</c>), component overrides (<c>&lt;host override="..."&gt;</c>),
    /// component extensions (<c>&lt;host insert="..." selector="..."&gt;</c>), and DOM patches
    /// (<c>&lt;skin-insert&gt;</c> / <c>&lt;skin-remove&gt;</c>) are discovered automatically by scanning the skin folder.
    /// </summary>
    public sealed class SkinManifest
    {
        [JsonProperty("name")]
        public string Name { get; set; } = "Unnamed Skin";

        [JsonProperty("author")]
        public string Author { get; set; } = "Unknown";

        [JsonProperty("version")]
        public string Version { get; set; } = "1.0.0";

        [JsonProperty("enabled")]
        public bool Enabled { get; set; } = true;
    }

    public sealed class CompiledSkinPatch
    {
        public int PatchIndex { get; init; }
        public SkinPatchAction Action { get; init; }
        public SkinInsertPosition Position { get; init; }
        public CssSelector Selector { get; init; } = null!;
        public string RawSelector { get; init; } = string.Empty;
        public Type? ComponentType { get; init; }
        public string? Markup { get; init; }
        public string? SourceFile { get; init; }

        /// <summary>For <see cref="SkinPatchAction.Set"/>: parameter name → raw value.</summary>
        public IReadOnlyDictionary<string, string>? Parameters { get; init; }

        public static SkinInsertPosition ParsePosition(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "inside-before" or "prepend" => SkinInsertPosition.InsideBefore,
            "outside-before" or "before" => SkinInsertPosition.OutsideBefore,
            "outside-after" or "after"   => SkinInsertPosition.OutsideAfter,
            _                            => SkinInsertPosition.InsideAfter,
        };
    }
}
