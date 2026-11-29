// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;

namespace osu.Framework.Graphics.Declarative
{
    /// <summary>
    /// CSS-like pseudo-states tracked on each <see cref="DeclarativeNode"/>.
    /// </summary>
    [Flags]
    public enum StylePseudoState : uint
    {
        None     = 0,
        Hover    = 1 << 0,
        Active   = 1 << 1,
        Focus    = 1 << 2,
        Disabled = 1 << 3,
        Selected = 1 << 4,
        Checked  = 1 << 5,
        Expanded = 1 << 6,
        Entering = 1 << 7,
        Exiting  = 1 << 8,
    }
}
