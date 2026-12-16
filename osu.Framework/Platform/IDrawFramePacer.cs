// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

namespace osu.Framework.Platform
{
    public enum FramePacingPhase
    {
        SimulationStart = 0,
        SimulationEnd = 1,
        RenderSubmitStart = 2,
        RenderSubmitEnd = 3,
        PresentStart = 4,
        PresentEnd = 5,
    }

    /// <summary>
    /// Optional low-latency draw-thread pacing and lifecycle marker hook attached to a <see cref="GameHost"/>.
    /// </summary>
    public interface IDrawFramePacer
    {
        /// <summary>
        /// Synchronizes frame pacing state on the active render thread and returns whether custom pacing and phase markers are enabled for this frame.
        /// </summary>
        bool SyncFrameState(bool windowVisible, bool windowFocused, bool isSingleThreaded);

        /// <summary>
        /// Performs any just-in-time pacing sleep on the render thread before latching the newest scene snapshot.
        /// </summary>
        void SleepBeforeLatch();

        /// <summary>
        /// Records a frame lifecycle phase marker for the given monotonically incrementing presented frame ID.
        /// </summary>
        void MarkPhase(ulong presentFrameId, FramePacingPhase phase);
    }
}
