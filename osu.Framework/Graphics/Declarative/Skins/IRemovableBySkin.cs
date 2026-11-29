// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

namespace osu.Framework.Graphics.Declarative.Skins
{
    /// <summary>
    /// Implemented by Razor components whose behaviour (not just their drawables) should stop when a skin removes them with
    /// <c>&lt;skin-remove selector="..." /&gt;</c>. Removal only detaches a component's node — the component instance stays
    /// mounted in Blazor — so behaviour-only components (subscriptions, timers) opt into this to switch themselves off.
    /// </summary>
    /// <remarks>
    /// Removal lasts until the component tree is rebuilt (skin toggled, switched or reloaded), which creates a fresh instance.
    /// </remarks>
    public interface IRemovableBySkin
    {
        void OnRemovedBySkin();
    }
}
