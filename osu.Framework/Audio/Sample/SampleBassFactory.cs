// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Diagnostics;
using System.Threading;
using osu.Framework.Audio.Mixing.Bass;
using osu.Framework.Audio.Native;
using osu.Framework.Bindables;
using osu.Framework.Platform;

namespace osu.Framework.Audio.Sample
{
    /// <summary>
    /// A factory for <see cref="SampleBass"/> objects sharing a pre-decoded native PCM sample asset
    /// (and thus playback concurrency).
    /// </summary>
    internal class SampleBassFactory : AudioCollectionManager<AdjustableAudioComponent>
    {
        public string Name { get; }

        private volatile int sampleId;

        public int SampleId => sampleId;

        public override bool IsLoaded => sampleId != 0;

        public double Length { get; private set; }

        internal readonly Bindable<int> PlaybackConcurrency = new Bindable<int>(Sample.DEFAULT_CONCURRENCY);

        private readonly BassAudioMixer mixer;
        private readonly SampleStore? store;
        private readonly object loadLock = new object();
        private bool disposed;

        internal volatile bool IsBoundToStore;

        internal bool HasRootAdjustments => IsBoundToStore && (store?.HasRootAdjustments ?? false);

        private NativeMemoryTracker.NativeMemoryLease? memoryLease;
        private byte[]? data;
        internal byte[]? OfflineRawBytes { get; private set; }

        public SampleBassFactory(byte[] data, string name, BassAudioMixer mixer, SampleStore? store = null)
        {
            this.data = data;
            this.mixer = mixer;
            this.store = store;

            Name = name;

            if (AudioManager.KeepSampleRawBytes || AudioManager.OfflineSamplePlayHandler != null)
                OfflineRawBytes = data;

            // Torii: ta_sample_create is lock-free and thread-safe in torii_audio.
            // Decode immediately on the calling (background loader) thread once the engine device
            // is initialised so loading dozens/hundreds of beatmap hitsounds or mania keysounds
            // never stalls AudioThread! If called before device init, UpdateDevice loads it.
            if (ToriiAudioEngine.CurrentDevice != ToriiAudioEngine.UNINITIALISED_DEVICE)
                loadSample();

            PlaybackConcurrency.BindValueChanged(updatePlaybackConcurrency);
        }

        private void updatePlaybackConcurrency(ValueChangedEvent<int> concurrency)
        {
            EnqueueAction(() =>
            {
                int id = sampleId;
                if (id == 0)
                    return;

                ToriiAudioNative.ta_sample_set_concurrency(ToriiAudioEngine.Handle, id, concurrency.NewValue);
            });
        }

        internal override void UpdateDevice(int deviceIndex)
        {
            if (!IsLoaded)
                loadSample();
        }

        private unsafe void loadSample()
        {
            byte[]? raw;
            int concurrency;

            lock (loadLock)
            {
                if (disposed || IsDisposed || sampleId != 0 || data == null)
                    return;

                if (ToriiAudioEngine.CurrentDevice == ToriiAudioEngine.UNINITIALISED_DEVICE)
                    return;

                if (data.Length < 4)
                {
                    data = null;
                    return;
                }

                raw = data;
                data = null;
                concurrency = PlaybackConcurrency.Value;
                if (AudioManager.KeepSampleRawBytes || AudioManager.OfflineSamplePlayHandler != null)
                    OfflineRawBytes = raw;
            }

            int createdId;
            TaSampleInfo info;

            fixed (byte* ptr = raw)
                createdId = ToriiAudioNative.ta_sample_create(ToriiAudioEngine.Handle, ptr, (nuint)raw.Length, concurrency, out info);

            if (createdId == 0)
            {
                lock (loadLock)
                {
                    if (!disposed && !IsDisposed && sampleId == 0)
                        data = raw;
                }
                return;
            }

            lock (loadLock)
            {
                if (disposed || IsDisposed)
                {
                    ToriiAudioNative.ta_sample_destroy(ToriiAudioEngine.Handle, createdId);
                    return;
                }

                Length = info.LengthMs;
                if (info.PcmBytes > 0)
                    memoryLease = NativeMemoryTracker.AddMemory(this, info.PcmBytes);
                sampleId = createdId;
            }
        }

        public Sample CreateSample() => new SampleBass(this, mixer) { OnPlay = onPlay };

        private void onPlay(Sample sample)
        {
            if (AudioManager.OfflineSamplePlayHandler != null)
                return;

            AddItem(sample);
        }

        protected override void ItemAdded(AdjustableAudioComponent item)
        {
            base.ItemAdded(item);

            if (item is SampleBass s)
                s.IsBoundToFactory = true;
        }

        ~SampleBassFactory()
        {
            Dispose(false);
        }

        protected override void Dispose(bool disposing)
        {
            int idToDestroy;
            NativeMemoryTracker.NativeMemoryLease? leaseToDispose;

            lock (loadLock)
            {
                if (disposed)
                    return;

                disposed = true;
                IsBoundToStore = false;
                data = null;
                idToDestroy = Interlocked.Exchange(ref sampleId, 0);
                leaseToDispose = memoryLease;
                memoryLease = null;
            }

            if (idToDestroy != 0)
                ToriiAudioNative.ta_sample_destroy(ToriiAudioEngine.Handle, idToDestroy);

            leaseToDispose?.Dispose();

            base.Dispose(disposing);
        }
    }
}
