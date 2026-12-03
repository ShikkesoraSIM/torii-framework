// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using osu.Framework.Audio.Mixing;
using osu.Framework.Audio.Mixing.Bass;
using osu.Framework.Audio.Native;
using osu.Framework.Audio.Track;
using osu.Framework.Bindables;
using osu.Framework.Extensions.ObjectExtensions;

namespace osu.Framework.Audio.Sample
{
    internal sealed class SampleChannelBass : SampleChannel, IBassAudioChannel
    {
        private readonly SampleBass sample;
        private readonly BassAudioMixer? initialMixer;
        private int channel;
        private int inFlight;
        private int disposedFlag;
        private int opSeq;
        private volatile bool hasStartedOnce;
        private volatile bool stoppedByUser;
        private volatile bool customMixerPending;

        internal bool UsedFastPath { get; private set; }
        internal float LastPushedVolume { get; private set; } = -1f;

        internal void OnMixerAddRequested(AudioMixer target)
        {
            if (!ReferenceEquals(target, initialMixer))
                customMixerPending = true;
        }

        public override bool Playing
        {
            get
            {
                if (offlineActive)
                {
                    if (Looping && userRequestedPlay)
                        return true;

                    return AudioManager.OfflineSampleIsPlayingHandler?.Invoke(RuntimeHelpers.GetHashCode(this)) ?? false;
                }

                if (Looping && userRequestedPlay && !stoppedByUser)
                    return true;

                return playing || enqueuedPlaybackStart;
            }
        }

        private volatile bool playing;
        private volatile bool userRequestedPlay;
        private volatile bool enqueuedPlaybackStart;
        private volatile bool offlineActive;
        private bool offlineBoundToSample;

        public override bool Looping
        {
            get => base.Looping;
            set
            {
                base.Looping = value;
                if (offlineActive)
                {
                    if (value)
                        attachOfflineLoopingBindings();
                    else
                        detachOfflineLoopingBindings();

                    pushParamsOffline();
                    return;
                }

                EnqueueAction(pushParamsToNative);
            }
        }

        private bool hasChannel => Volatile.Read(ref channel) != 0;

        public override ChannelAmplitudes CurrentAmplitudes => (bassAmplitudeProcessor ??= new BassAmplitudeProcessor(this)).CurrentAmplitudes;

        private BassAmplitudeProcessor? bassAmplitudeProcessor;

        public SampleChannelBass(SampleBass sample, BassAudioMixer? initialMixer = null)
            : base(sample.Name)
        {
            this.sample = sample;
            this.initialMixer = initialMixer;

            // Eager lock-free native voice creation when sample & mixer handles are already live.
            // Falls back to AudioThread creation if either is still loading.
            if (AudioManager.OfflineSamplePlayHandler == null && !tryCreateChannelLockFree())
                ensureChannel();
        }

        protected override void UpdateState()
        {
            int ch = Volatile.Read(ref channel);
            if (ch != 0)
            {
                var state = (TaChannelState)ToriiAudioNative.ta_sample_channel_get_state(ToriiAudioEngine.Handle, ch);
                playing = state == TaChannelState.Playing || (state == TaChannelState.Paused && userRequestedPlay);
            }
            else
            {
                playing = false;
            }

            base.UpdateState();
            bassAmplitudeProcessor?.Update();
        }

        public override void Play()
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);

            if (AudioManager.OfflineSamplePlayHandler is var offlinePlay && offlinePlay != null)
            {
                userRequestedPlay = true;
                enqueuedPlaybackStart = false;
                offlineActive = true;

                MarkPlayedOffline();

                if (Looping)
                    attachOfflineLoopingBindings();

                computeOfflineParams(out double vol, out double bal, out double freq);
                offlinePlay(RuntimeHelpers.GetHashCode(this), Name, sample.RawBytes, vol, bal, freq, Looping);
                return;
            }

            bool isFirstPlay = !Played;
            // Only use the lock-free fast-path once the sample and its parent factory/store are bound
            // all the way up to AudioManager. Otherwise sample.AggregateVolume is still unbound (1.0),
            // which would blast first-play UI/hover sounds at full volume even when master volume is 0%
            // and then hard-step to 0 on AudioThread a few ms later.
            bool allowFastPath = !CanPerformInline
                                 && isFirstPlay
                                 && !Looping
                                 && !customMixerPending
                                 && !stoppedByUser
                                 && sample.CanUseFastPath;

            // Snapshot effective params BEFORE base.Play() (which binds sample adjustments asynchronously
            // on AudioThread). For a fresh non-looping hitsound on the default SampleMixer,
            // channel.Aggregate * sample.Aggregate matches the exact bound value and fires directly
            // without a 1-5ms AudioThread hop or closure allocation.
            float fastVol = 0f;
            float fastBal = 0f;
            double fastFreq = 1.0;

            if (allowFastPath)
            {
                fastVol = (float)Math.Clamp(AggregateVolume.Value * sample.AggregateVolume.Value, 0.0, 1.0);
                fastBal = (float)Math.Clamp(AggregateBalance.Value + sample.AggregateBalance.Value, -1.0, 1.0);
                fastFreq = AggregateFrequency.Value * sample.AggregateFrequency.Value;
            }

            int mySeq = Interlocked.Increment(ref opSeq);
            userRequestedPlay = true;
            enqueuedPlaybackStart = true;

            base.Play();

            if (allowFastPath && tryPlayFastPath(mySeq, fastVol, fastBal, fastFreq))
                return;

            EnqueueAction(() =>
            {
                if (Volatile.Read(ref opSeq) != mySeq || Volatile.Read(ref disposedFlag) != 0)
                {
                    enqueuedPlaybackStart = false;
                    return;
                }

                bool started = playInternal();
                playing = started;
                if (!started)
                    userRequestedPlay = false;

                enqueuedPlaybackStart = false;
            });
        }

        private bool tryPlayFastPath(int mySeq, float vol, float bal, double freq)
        {
            Interlocked.Increment(ref inFlight);
            try
            {
                if (Volatile.Read(ref disposedFlag) != 0)
                {
                    userRequestedPlay = false;
                    enqueuedPlaybackStart = false;
                    return true;
                }

                if (Volatile.Read(ref opSeq) != mySeq || !userRequestedPlay)
                {
                    enqueuedPlaybackStart = false;
                    return true;
                }

                if (Volatile.Read(ref channel) == 0 && !tryCreateChannelLockFree())
                    return false;

                if (Volatile.Read(ref disposedFlag) != 0)
                {
                    userRequestedPlay = false;
                    enqueuedPlaybackStart = false;
                    return true;
                }

                int ch = Volatile.Read(ref channel);
                if (ch == 0)
                    return false;

                IntPtr eng = ToriiAudioEngine.Handle;
                UsedFastPath = true;
                LastPushedVolume = vol;
                ToriiAudioNative.ta_sample_channel_set_params(eng, ch, vol, bal, freq, 0);

                ((IBassAudioChannel)this).MixerChannelPaused = false;
                stoppedByUser = false;
                hasStartedOnce = true;

                bool started = ToriiAudioNative.ta_sample_channel_play(eng, ch) != 0;

                // If a concurrent Stop() arrived while we were invoking native play, stop immediately!
                if (started && (Volatile.Read(ref opSeq) != mySeq || !userRequestedPlay || Volatile.Read(ref disposedFlag) != 0))
                {
                    ToriiAudioNative.ta_sample_channel_stop(eng, ch);
                    started = false;
                }

                playing = started;
                if (!started)
                    userRequestedPlay = false;
                enqueuedPlaybackStart = false;
                return true;
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }

        public override void Stop()
        {
            int stopSeq = Interlocked.Increment(ref opSeq);
            userRequestedPlay = false;
            stoppedByUser = true;

            base.Stop();

            if (offlineActive)
            {
                offlineActive = false;
                playing = false;
                detachOfflineLoopingBindings();
                AudioManager.OfflineSampleStopHandler?.Invoke(RuntimeHelpers.GetHashCode(this));
                return;
            }

            if (AudioManager.OfflineSampleStopHandler != null)
            {
                playing = false;
                return;
            }

            EnqueueAction(() =>
            {
                if (Volatile.Read(ref opSeq) != stopSeq)
                    return;

                stopInternal();
                playing = false;
            });
        }

        internal override void OnStateChanged()
        {
            base.OnStateChanged();
            pushParamsToNative();
        }

        private void pushParamsToNative()
        {
            int ch = Volatile.Read(ref channel);
            if (ch == 0)
                return;

            float vol = (float)Math.Clamp(AggregateVolume.Value, 0.0, 1.0);
            LastPushedVolume = vol;
            ToriiAudioNative.ta_sample_channel_set_params(
                ToriiAudioEngine.Handle,
                ch,
                vol,
                (float)Math.Clamp(AggregateBalance.Value, -1.0, 1.0),
                AggregateFrequency.Value,
                Looping ? 1 : 0);
        }

        private bool playInternal()
        {
            ensureChannelCore();

            int ch = Volatile.Read(ref channel);
            if (ch == 0)
                return false;

            InvalidateState();

            // Do not restart a sample channel that has already played and finished naturally,
            // but DO allow restarting a channel that was explicitly stopped via Stop() (e.g. ManualFree toggle).
            if (hasStartedOnce && !stoppedByUser && (TaChannelState)ToriiAudioNative.ta_sample_channel_get_state(ToriiAudioEngine.Handle, ch) == TaChannelState.Stopped)
                return false;

            pushParamsToNative();

            if (Mixer is BassAudioMixer bm)
                bm.ChannelPlay(this);

            stoppedByUser = false;
            hasStartedOnce = true;
            return ToriiAudioNative.ta_sample_channel_play(ToriiAudioEngine.Handle, ch) != 0;
        }

        private void stopInternal()
        {
            int ch = Volatile.Read(ref channel);
            if (ch != 0)
                ToriiAudioNative.ta_sample_channel_stop(ToriiAudioEngine.Handle, ch);
        }

        private bool tryCreateChannelLockFree()
        {
            Interlocked.Increment(ref inFlight);
            try
            {
                if (Volatile.Read(ref disposedFlag) != 0)
                    return false;

                if (Volatile.Read(ref channel) != 0)
                    return true;

                int sampleId = sample.SampleId;
                if (sampleId == 0)
                    return false;

                var targetMixer = Mixer as BassAudioMixer ?? initialMixer;
                int mixerHandle = targetMixer?.Handle ?? 0;
                if (mixerHandle == 0)
                    return false;

                int created = ToriiAudioNative.ta_sample_channel_create(ToriiAudioEngine.Handle, sampleId, mixerHandle);
                if (created == 0)
                    return false;

                if (Interlocked.CompareExchange(ref channel, created, 0) != 0)
                {
                    // Another thread won the race; retire our extra handle cleanly.
                    ToriiAudioNative.ta_sample_channel_destroy(ToriiAudioEngine.Handle, created);
                    return Volatile.Read(ref channel) != 0;
                }

                // Double-check against concurrent Dispose() after publishing handle.
                if (Volatile.Read(ref disposedFlag) != 0)
                {
                    int leaked = Interlocked.Exchange(ref channel, 0);
                    if (leaked != 0)
                        ToriiAudioNative.ta_sample_channel_destroy(ToriiAudioEngine.Handle, leaked);
                    return false;
                }

                return true;
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }

        private void ensureChannel() => EnqueueAction(ensureChannelCore);

        private void ensureChannelCore()
        {
            Interlocked.Increment(ref inFlight);
            try
            {
                if (Volatile.Read(ref disposedFlag) != 0)
                    return;

                if (Volatile.Read(ref channel) == 0)
                {
                    int sampleId = sample.SampleId;
                    if (sampleId == 0)
                        return;

                    var targetMixer = Mixer as BassAudioMixer ?? initialMixer;
                    int mixerHandle = targetMixer?.Handle ?? 0;
                    int created = ToriiAudioNative.ta_sample_channel_create(ToriiAudioEngine.Handle, sampleId, mixerHandle);
                    if (created == 0)
                        return;

                    if (Interlocked.CompareExchange(ref channel, created, 0) != 0)
                        ToriiAudioNative.ta_sample_channel_destroy(ToriiAudioEngine.Handle, created);

                    if (Volatile.Read(ref disposedFlag) != 0)
                    {
                        int leaked = Interlocked.Exchange(ref channel, 0);
                        if (leaked != 0)
                            ToriiAudioNative.ta_sample_channel_destroy(ToriiAudioEngine.Handle, leaked);
                        return;
                    }
                }

                if (!hasChannel)
                    return;

                pushParamsToNative();

                if (Mixer is BassAudioMixer mixer)
                    mixer.AddChannelToBassMix(this);
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }

        #region Mixing

        private BassAudioMixer bassMixer => (BassAudioMixer)Mixer.AsNonNull();

        bool IBassAudioChannel.IsActive => IsAlive;

        int IBassAudioChannel.Handle => Volatile.Read(ref channel);

        bool IBassAudioChannel.MixerChannelPaused { get; set; } = true;

        BassAudioMixer IBassAudioChannel.Mixer => bassMixer;

        #endregion

        protected override void Dispose(bool disposing)
        {
            if (IsDisposed)
                return;

            detachOfflineLoopingBindings();

            if (Interlocked.Exchange(ref disposedFlag, 1) == 0)
            {
                var spin = new SpinWait();
                while (Volatile.Read(ref inFlight) != 0)
                    spin.SpinOnce();

                int ch = Interlocked.Exchange(ref channel, 0);
                if (ch != 0)
                {
                    if (Mixer is BassAudioMixer bm)
                        bm.StreamFree(this);
                    ToriiAudioNative.ta_sample_channel_destroy(ToriiAudioEngine.Handle, ch);
                }
            }

            userRequestedPlay = false;
            playing = false;

            base.Dispose(disposing);
        }

        private void computeOfflineParams(out double vol, out double bal, out double freq)
        {
            if (offlineBoundToSample)
            {
                vol = AggregateVolume.Value;
                bal = AggregateBalance.Value;
                freq = AggregateFrequency.Value;
            }
            else
            {
                vol = AggregateVolume.Value * sample.AggregateVolume.Value;
                bal = Math.Clamp(AggregateBalance.Value + sample.AggregateBalance.Value, -1.0, 1.0);
                freq = AggregateFrequency.Value * sample.AggregateFrequency.Value;
            }
        }

        private void attachOfflineLoopingBindings()
        {
            if (offlineBoundToSample)
                return;

            BindAdjustments(sample);
            offlineBoundToSample = true;

            AggregateVolume.ValueChanged += onOfflineParamChanged;
            AggregateBalance.ValueChanged += onOfflineParamChanged;
            AggregateFrequency.ValueChanged += onOfflineParamChanged;
        }

        private void detachOfflineLoopingBindings()
        {
            if (!offlineBoundToSample)
                return;

            AggregateVolume.ValueChanged -= onOfflineParamChanged;
            AggregateBalance.ValueChanged -= onOfflineParamChanged;
            AggregateFrequency.ValueChanged -= onOfflineParamChanged;

            UnbindAdjustments(sample);
            offlineBoundToSample = false;
        }

        private void onOfflineParamChanged(ValueChangedEvent<double> _) => pushParamsOffline();

        private void pushParamsOffline()
        {
            if (!offlineActive)
                return;

            computeOfflineParams(out double vol, out double bal, out double freq);
            AudioManager.OfflineSampleUpdateHandler?.Invoke(RuntimeHelpers.GetHashCode(this), vol, bal, freq, Looping);
        }
    }
}
