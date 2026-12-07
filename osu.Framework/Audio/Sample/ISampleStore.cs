// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

namespace osu.Framework.Audio.Sample
{
    public interface ISampleStore : IAdjustableResourceStore<Sample>
    {
        /// <summary>
        /// How many instances of a single sample should be allowed to playback concurrently before stopping the longest playing.
        /// </summary>
        int PlaybackConcurrency { get; set; }

        /// <summary>
        /// Whether decoded samples created from this store should strip leading digital silence
        /// (e.g. untagged MP3 encoder priming or skin hitsound dead air) for instant-attack playback.
        /// </summary>
        bool TrimLeadingSilence
        {
            get => false;
            set { }
        }

        /// <summary>
        /// Add a file extension to automatically append to any lookups on this store.
        /// </summary>
        void AddExtension(string extension);

        /// <summary>
        /// Invalidates the cache for the sample with the given <paramref name="name"/>.
        /// </summary>
        void Invalidate(string name);
    }
}
