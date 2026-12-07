// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Audio.Mixing.Bass;

namespace osu.Framework.Audio.Sample
{
    internal sealed class SampleBass : Sample
    {
        public int SampleId => factory.SampleId;

        public override bool IsLoaded => factory.IsLoaded;

        public override double Length => factory.Length;

        internal volatile bool IsBoundToFactory;

        internal bool CanUseFastPath => factory.HasRootAdjustments;

        internal double FastEffectiveVolume => IsBoundToFactory
            ? AggregateVolume.Value
            : AggregateVolume.Value * factory.AggregateVolume.Value;

        internal double FastEffectiveBalance => IsBoundToFactory
            ? AggregateBalance.Value
            : AggregateBalance.Value + factory.AggregateBalance.Value;

        internal double FastEffectiveFrequency => IsBoundToFactory
            ? AggregateFrequency.Value
            : AggregateFrequency.Value * factory.AggregateFrequency.Value;

        private readonly SampleBassFactory factory;
        private readonly BassAudioMixer mixer;

        internal SampleBass(SampleBassFactory factory, BassAudioMixer mixer)
            : base(factory.Name)
        {
            this.factory = factory;
            this.mixer = mixer;

            PlaybackConcurrency.BindTo(factory.PlaybackConcurrency);
        }

        internal SampleChannel GetChannelForMixer(BassAudioMixer targetMixer)
        {
            System.ObjectDisposedException.ThrowIf(IsDisposed, this);

            var channel = new SampleChannelBass(this, targetMixer);
            targetMixer.Add(channel);
            AttachChannelOnPlay(channel);
            return channel;
        }

        protected override SampleChannel CreateChannel()
        {
            var channel = new SampleChannelBass(this, mixer);
            mixer.Add(channel);
            return channel;
        }

        protected override void Dispose(bool disposing)
        {
            IsBoundToFactory = false;
            base.Dispose(disposing);
        }
    }
}
