// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;

namespace osu.Framework.Graphics.Declarative.Razor
{
    /// <summary>
    /// Passes a non-string value (an <c>IconUsage</c>, a <c>Drawable</c>, ...) to a primitive element attribute.
    /// </summary>
    /// <remarks>
    /// Blazor converts element attribute values to strings unless they are delegates (or bools/event callbacks), so
    /// <c>glyph="@icon"</c> would arrive as the icon's <c>ToString()</c>. Wrapping the value in a delegate preserves it:
    /// <code>&lt;icon glyph="@DeclarativeValue.Of(Descriptor.Icon)" /&gt;</code>
    /// <code>&lt;procedural drawable="@DeclarativeValue.Of(visualiser)" /&gt;</code>
    /// Any parameterless delegate returning a value (e.g. <c>Func&lt;IconUsage&gt;</c>) works the same way.
    /// </remarks>
    public static class DeclarativeValue
    {
        public static Func<object?> Of(object? value) => () => value;
    }
}
