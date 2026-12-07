// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Threading;
using NUnit.Framework;
using osu.Framework.Audio.Sample;

namespace osu.Framework.Tests.Audio
{
    [TestFixture]
    public class SampleBassTest
    {
        private BassTestComponents bass;
        private Sample sample;
        private SampleChannel channel;

        [SetUp]
        public void Setup()
        {
            bass = new BassTestComponents();
            sample = bass.GetSample();

            bass.Update();
        }

        [TearDown]
        public void Teardown()
        {
            bass?.Dispose();
        }

        [Test]
        public void TestGetChannelOnDisposed()
        {
            sample.Dispose();

            sample.Update();

            Assert.Throws<ObjectDisposedException>(() => sample.GetChannel());
            Assert.Throws<ObjectDisposedException>(() => sample.Play());
        }

        [Test]
        public void TestStart()
        {
            channel = sample.Play();
            bass.Update();

            Thread.Sleep(50);

            bass.Update();

            Assert.IsTrue(channel.Playing);
        }

        [Test]
        public void TestStop()
        {
            channel = sample.Play();
            bass.Update();

            channel.Stop();
            bass.Update();

            Assert.IsFalse(channel.Playing);
        }

        [Test]
        public void TestStopBeforeLoadFinished()
        {
            channel = sample.Play();
            channel.Stop();

            bass.Update();

            Assert.IsFalse(channel.Playing);
        }

        [Test]
        public void TestStopsWhenFactoryDisposed()
        {
            channel = sample.Play();
            bass.Update();

            bass.SampleStore.Dispose();
            bass.Update();

            Assert.IsFalse(channel.Playing);
        }

        /// <summary>
        /// Tests the case where a play call can be run inline due to already being on the audio thread.
        /// Because it's immediately executed, a `Bass.Update()` call is not required before the channel's state is updated.
        /// </summary>
        [Test]
        public void TestPlayingUpdatedAfterInlinePlay()
        {
            bass.RunOnAudioThread(() => channel = sample.Play());
            Assert.That(channel.Playing, Is.True);
        }

        /// <summary>
        /// Tests the case where a stop call can be run inline due to already being on the audio thread.
        /// Because it's immediately executed, a `Bass.Update()` call is not required before the channel's state is updated.
        /// </summary>
        [Test]
        public void TestPlayingUpdatedAfterInlineStop()
        {
            channel = sample.Play();
            bass.Update();

            bass.RunOnAudioThread(() => channel.Stop());
            Assert.That(channel.Playing, Is.False);
        }

        [Test]
        public void TestFirstPlayRespectsZeroVolumeAndSubsequentPlaysUseFastPath()
        {
            // Mark SampleStore as bound to root AudioManager and mute it (simulating 0% master volume).
            bass.SampleStore.IsBoundToParent = true;
            bass.SampleStore.Volume.Value = 0;

            var freshSample = bass.GetSample();

            // First play happens before factory.AddItem(freshSample) has bound adjustments on AudioThread,
            // yet FastEffectiveVolume includes factory.AggregateVolume so even hit #1 takes the 0.00ms
            // lock-free fast-path while strictly respecting 0% master volume (NEVER blasting 1.0)!
            var firstChannel = (SampleChannelBass)freshSample.Play();
            Assert.That(firstChannel.UsedFastPath, Is.True);
            Assert.That(firstChannel.LastPushedVolume, Is.EqualTo(0f));

            bass.Update();
            Assert.That(firstChannel.LastPushedVolume, Is.EqualTo(0f));

            // Second play on the same now-bound sample also takes the lock-free fast-path with exact 0.0 volume.
            var secondChannel = (SampleChannelBass)freshSample.Play();
            Assert.That(secondChannel.UsedFastPath, Is.True);
            Assert.That(secondChannel.LastPushedVolume, Is.EqualTo(0f));

            // Changing parent volume (e.g. inactive window fade to 0.25) is reflected immediately on fast-path.
            bass.SampleStore.Volume.Value = 0.25;
            var thirdChannel = (SampleChannelBass)freshSample.Play();
            Assert.That(thirdChannel.UsedFastPath, Is.True);
            Assert.That(thirdChannel.LastPushedVolume, Is.EqualTo(0.25f).Within(0.001f));

            // Direct creation on a custom gameplay mixer (like DrawableRuleset.gameplayMixer) also uses fast-path!
            var customMixer = new osu.Framework.Audio.Mixing.Bass.BassAudioMixer(null, bass.Mixer, "gameplay-test");
            bass.RunOnAudioThread(() => customMixer.UpdateDevice(0));
            var gameplayChannel = (SampleChannelBass)((SampleBass)freshSample).GetChannelForMixer(customMixer);
            gameplayChannel.Play();
            Assert.That(gameplayChannel.UsedFastPath, Is.True);
            Assert.That(gameplayChannel.LastPushedVolume, Is.EqualTo(0.25f).Within(0.001f));

            gameplayChannel.Stop();
            firstChannel.Stop();
            secondChannel.Stop();
            thirdChannel.Stop();
            bass.Update();
            customMixer.Dispose();
        }
    }
}
