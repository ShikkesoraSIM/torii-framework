// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using Microsoft.AspNetCore.Components;

namespace osu.Framework.Graphics.Declarative.Razor
{
    /// <summary>
    /// Optional base class for declarative <c>.razor</c> components (<c>@inherits DeclarativeComponent</c>) that lets callers pass
    /// DOM attributes on the component tag — <c>&lt;MenuButton part="play" style="--i: 2" class="wide" /&gt;</c> — without
    /// declaring them as parameters. The renderer applies <c>part</c>, <c>style</c> and <c>class</c> to the component's node
    /// (outer <c>style</c> overrides the component's own <c>&lt;host style&gt;</c>).
    /// </summary>
    public abstract class DeclarativeComponent : ComponentBase
    {
        [Parameter(CaptureUnmatchedValues = true)]
        public IReadOnlyDictionary<string, object>? HostAttributes { get; set; }
    }
}
