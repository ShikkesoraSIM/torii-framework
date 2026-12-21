// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Bindables;
using osu.Framework.Input.StateChanges;
using osu.Framework.Platform;
using osu.Framework.Platform.SDL3;
using osu.Framework.Statistics;
using osuTK;

namespace osu.Framework.Input.Handlers.Pen
{
    /// <summary>
    /// SDL3 pen handler
    /// </summary>
    public class PenHandler : InputHandler
    {
        private static readonly GlobalStatistic<ulong> statistic_total_events = GlobalStatistics.Get<ulong>(StatisticGroupFor<PenHandler>(), "Total events");

        public BindableDouble Sensitivity { get; } = new BindableDouble(1)
        {
            MinValue = 0.1,
            MaxValue = 10,
            Precision = 0.01
        };

        public override bool IsActive => true;

        private SDL3Window window = null!;
        private readonly object inputLock = new object();

        public override bool Initialize(GameHost host)
        {
            if (!base.Initialize(host))
                return false;

            if (host.Window is not SDL3Window sdlWindow)
                return false;

            window = sdlWindow;

            Enabled.BindValueChanged(enabled =>
            {
                if (enabled.NewValue)
                {
                    window.PenMove += handlePenMove;
                    window.PenTouch += handlePenTouch;
                    window.PenButton += handlePenButton;
                }
                else
                {
                    window.PenMove -= handlePenMove;
                    window.PenTouch -= handlePenTouch;
                    window.PenButton -= handlePenButton;
                }
            }, true);

            return true;
        }

        public override void Reset()
        {
            Sensitivity.SetDefault();
            base.Reset();
        }

        private void handlePenMove(TabletPenDeviceType deviceType, Vector2 position, bool pressed)
        {
            lock (inputLock)
            {
                if (pressed && deviceType == TabletPenDeviceType.Direct)
                    enqueueInput(new TouchInput(new Input.Touch(TouchSource.PenTouch, position), true));
                else
                    enqueueInput(new MousePositionAbsoluteInputFromPen { DeviceType = deviceType, Position = applySensitivity(position) });
            }
        }

        private void handlePenTouch(TabletPenDeviceType deviceType, bool pressed, Vector2 position)
        {
            lock (inputLock)
            {
                if (deviceType == TabletPenDeviceType.Direct)
                    enqueueInput(new TouchInput(new Input.Touch(TouchSource.PenTouch, position), pressed));
                else
                {
                    // Torii: preserve the exact tap coordinates reported by SDL_PenTouchEvent before pressing/releasing
                    // so fast indirect pen taps register at the true contact point rather than the previous hover sample.
                    enqueueInput(new MousePositionAbsoluteInputFromPen { DeviceType = deviceType, Position = applySensitivity(position) });
                    enqueueInput(new MouseButtonInputFromPen(pressed) { DeviceType = deviceType });
                }
            }
        }

        private void handlePenButton(TabletPenButton button, bool pressed)
        {
            lock (inputLock)
                enqueueInput(new TabletPenButtonInput(button, pressed));
        }

        private void enqueueInput(IInput input)
        {
            PendingInputs.Enqueue(input);
            FrameStatistics.Increment(StatisticsCounterType.TabletEvents);
            statistic_total_events.Value++;
        }

        private Vector2 windowPosition()
        {
            var position = window.Position;
            return new Vector2(position.X, position.Y);
        }

        private Vector2 windowClientSize()
        {
            var size = window.ClientSize;
            return new Vector2(size.Width, size.Height);
        }

        private Vector2 currentDisplayPosition()
        {
            var position = window.CurrentDisplayBindable.Value.Bounds.Location;
            return new Vector2(position.X, position.Y);
        }

        private Vector2 currentDisplaySize()
        {
            var size = window.CurrentDisplayBindable.Value.Bounds.Size;
            return new Vector2(size.Width, size.Height);
        }

        /// <summary>
        /// Converts a position relative to the top-left corner of the window to a position relative to the top-left corner of the current display.
        /// </summary>
        /// <param name="positionInWindow">A position relative to the top-left corner of the window.</param>
        /// <returns>The same position, but relative to the top-left corner of the current display.</returns>
        private Vector2 windowToCurrentDisplay(Vector2 positionInWindow)
        {
            return windowPosition() - currentDisplayPosition() + positionInWindow;
        }

        /// <summary>
        /// Gets the delta needed to apply sensitivity.
        /// </summary>
        /// <param name="position">A position relative to the top-left corner of the rectangle defined by size.</param>
        /// <param name="size">The size of the rectangle.</param>
        /// <returns>A vector that can be added to a position to apply sensitivity.</returns>
        private Vector2 getSensitivityDelta(Vector2 position, Vector2 size, double sensitivity)
        {
            var centre = size * 0.5f;
            var relativeToCentre = position - centre;
            return relativeToCentre * (float)(sensitivity - 1);
        }

        /// <summary>
        /// Applies sensitivity to a pixel position relative to the top-left corner of the window.
        /// </summary>
        /// <param name="position">A pixel position relative to the top-left corner of the window.</param>
        /// <returns>A pixel position relative to the top-left corner of the window with sensitivity applied.</returns>
        private Vector2 applySensitivity(Vector2 position)
        {
            double sensitivity = Sensitivity.Value;
            if (sensitivity == 1)
                return position;

            if (window.PositionAccurate)
            {
                // apply relative to the centre of the current display
                var scale = window.Scale;
                var delta = getSensitivityDelta(windowToCurrentDisplay(position / scale), currentDisplaySize(), sensitivity) * scale;
                return position + delta;
            }
            else
            {
                // apply relative to the centre of the window
                var delta = getSensitivityDelta(position, windowClientSize(), sensitivity);
                return position + delta;
            }
        }
    }
}
