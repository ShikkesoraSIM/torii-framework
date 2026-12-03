// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Audio.Mixing.Bass;

namespace osu.Framework.Audio.Sample
{
    internal sealed class SampleBass : Sample
    {
        public int SampleId => factory.SampleId;

        internal byte[]? RawBytes => factory.OfflineRawBytes;

        public override bool IsLoaded => factory.IsLoaded;

        public override double Length => factory.Length;

        internal volatile bool IsBoundToFactory;

        internal bool CanUseFastPath => IsBoundToFactory && factory.HasRootAdjustments;

        private readonly SampleBassFactory factory;
        private readonly BassAudioMixer mixer;

        internal SampleBass(SampleBassFactory factory, BassAudioMixer mixer)
            : base(factory.Name)
        {
            this.factory = factory;
            this.mixer = mixer;

            PlaybackConcurrency.BindTo(factory.PlaybackConcurrency);
        }

        protected override SampleChannel CreateChannel()
        {
            var channel = new SampleChannelBass(this, mixer);
            if (AudioManager.OfflineSamplePlayHandler == null)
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
