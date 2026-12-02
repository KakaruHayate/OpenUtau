using System;
using System.IO;
using System.Linq;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Core {
    /// <summary>
    /// The acoustic retake sidecar must survive a restart with enough of the previous take
    /// to keep the untouched frames, and must never hand back a take the user did not hear.
    /// </summary>
    [Collection(RenderSingletonCollection.Name)]
    public class DiffSingerAcousticStateSidecarTest : IDisposable {
        const ulong AcousticHash = 0x0fed_cba9_8765_4321UL;
        const int Frames = 12;
        const int Bins = 5;
        const float FrameMs = 1000f * 512 / 44100;
        readonly string root;
        readonly bool previousStateCache;

        public DiffSingerAcousticStateSidecarTest() {
            root = Path.Combine(Path.GetTempPath(), "OpenUtau.Test",
                "AcousticSidecar", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            DiffSingerAcousticStateSidecar.SetRootForTests(root);
            previousStateCache = Preferences.Default.DiffSingerRetakeStateCache;
            Preferences.Default.DiffSingerRetakeStateCache = true;
        }

        public void Dispose() {
            Preferences.Default.DiffSingerRetakeStateCache = previousStateCache;
            DiffSingerAcousticStateSidecar.SetRootForTests(null);
            try {
                Directory.Delete(root, recursive: true);
            } catch {
                // Best effort temp cleanup.
            }
        }

        [Fact]
        public void RoundTripsMelAndConditions() {
            var state = MakeState(takeHash: 900, seed: 1);
            DiffSingerAcousticStateSidecar.Save(
                10, AcousticHash, phrasePosition: 960, preEffectHash: 42, takeHash: 900, state);

            Assert.True(DiffSingerAcousticStateSidecar.TryLoad(
                10, AcousticHash, Frames, Bins, FrameMs, CurrentConditions(seed: 1),
                preferredTakeHash: 900, takeHasAudio: null, out var loaded));

            Assert.Equal(900UL, loaded.PhraseHash);
            Assert.Equal(960, loaded.PhrasePosition);
            Assert.Equal(42UL, loaded.PreEffectHash);
            Assert.Equal(Frames, loaded.TotalFrames);
            Assert.Equal(Bins, loaded.Bins);
            Assert.Equal(FrameMs, loaded.FrameMs);
            Assert.Equal(state.Mel.Length, loaded.Mel.Length);
            for (int i = 0; i < state.Mel.Length; i++) {
                Assert.InRange(loaded.Mel[i], state.Mel[i] - 0.01f, state.Mel[i] + 0.01f);
            }
            Assert.Equal("f0", loaded.Conditions[0].Name);
            Assert.Equal(state.Conditions[0].Values, loaded.Conditions[0].Values);
            Assert.Empty(loaded.Conditions[1].Values);
            Assert.NotNull(loaded.Conditions[1].FrameHashes);
            Assert.True(loaded.Conditions[1].SameLayout(CurrentConditions(seed: 1)[1]));
        }

        [Fact]
        public void PrefersTheHeardTakeAndRejectsAnUnknownOne() {
            DiffSingerAcousticStateSidecar.Save(11, AcousticHash, 960, 42, 1, MakeState(1, seed: 1));
            DiffSingerAcousticStateSidecar.Save(11, AcousticHash, 960, 42, 2, MakeState(2, seed: 2));

            Assert.True(DiffSingerAcousticStateSidecar.TryLoad(
                11, AcousticHash, Frames, Bins, FrameMs, CurrentConditions(seed: 1),
                preferredTakeHash: 1, takeHasAudio: null, out var heard));
            Assert.Equal(1UL, heard.PhraseHash);

            Assert.True(DiffSingerAcousticStateSidecar.TryLoad(
                11, AcousticHash, Frames, Bins, FrameMs, CurrentConditions(seed: 2),
                preferredTakeHash: null, takeHasAudio: null, out var newest));
            Assert.Equal(2UL, newest.PhraseHash);

            Assert.False(DiffSingerAcousticStateSidecar.TryLoad(
                11, AcousticHash, Frames, Bins, FrameMs, CurrentConditions(seed: 1),
                preferredTakeHash: 99, takeHasAudio: null, out _));
        }

        [Fact]
        public void LayoutMismatchDiscardsTheFile() {
            DiffSingerAcousticStateSidecar.Save(12, AcousticHash, 960, 42, 1, MakeState(1, seed: 1));
            string path = DiffSingerAcousticStateSidecar.PathFor(12);

            Assert.False(DiffSingerAcousticStateSidecar.TryLoad(
                12, AcousticHash, Frames + 1, Bins, FrameMs, CurrentConditions(seed: 1),
                preferredTakeHash: 1, takeHasAudio: null, out _));
            Assert.False(File.Exists(path));
        }

        [Fact]
        public void OtherModelDiscardsTheFile() {
            DiffSingerAcousticStateSidecar.Save(13, AcousticHash, 960, 42, 1, MakeState(1, seed: 1));
            string path = DiffSingerAcousticStateSidecar.PathFor(13);

            Assert.False(DiffSingerAcousticStateSidecar.TryLoad(
                13, AcousticHash ^ 1, Frames, Bins, FrameMs, CurrentConditions(seed: 1),
                preferredTakeHash: 1, takeHasAudio: null, out _));
            Assert.False(File.Exists(path));
        }

        [Fact]
        public void CorruptFileIsDiscarded() {
            DiffSingerAcousticStateSidecar.Save(14, AcousticHash, 960, 42, 1, MakeState(1, seed: 1));
            string path = DiffSingerAcousticStateSidecar.PathFor(14);
            File.WriteAllBytes(path, new byte[] { 9, 8, 7 });

            Assert.False(DiffSingerAcousticStateSidecar.TryLoad(
                14, AcousticHash, Frames, Bins, FrameMs, CurrentConditions(seed: 1),
                preferredTakeHash: 1, takeHasAudio: null, out _));
            Assert.False(File.Exists(path));
        }

        [Fact]
        public void FeatureFlagTurnsTheDiskLayerOff() {
            Preferences.Default.DiffSingerRetakeStateCache = false;
            DiffSingerAcousticStateSidecar.Save(15, AcousticHash, 960, 42, 1, MakeState(1, seed: 1));

            Assert.False(File.Exists(DiffSingerAcousticStateSidecar.PathFor(15)));
            Assert.False(DiffSingerAcousticStateSidecar.TryLoad(
                15, AcousticHash, Frames, Bins, FrameMs, CurrentConditions(seed: 1),
                preferredTakeHash: 1, takeHasAudio: null, out _));
        }

        [Fact]
        public void DeletingAnOccurrenceRemovesItsManifests() {
            DiffSingerAcousticStateSidecar.Save(16, AcousticHash, 960, 42, 1, MakeState(1, seed: 1));
            DiffSingerAcousticStateSidecar.Save(17, AcousticHash, 2400, 42, 1, MakeState(1, seed: 1));

            DiffSingerAcousticStateSidecar.DeleteOccurrence(960, 42);

            Assert.False(File.Exists(DiffSingerAcousticStateSidecar.PathFor(16)));
            Assert.True(File.Exists(DiffSingerAcousticStateSidecar.PathFor(17)));
        }

        [Fact]
        public void ReloadedStateProducesTheChangedMaskOfTheOriginalTake() {
            var state = MakeState(takeHash: 1, seed: 1);
            DiffSingerAcousticStateSidecar.Save(18, AcousticHash, 960, 42, 1, state);
            Assert.True(DiffSingerAcousticStateSidecar.TryLoad(
                18, AcousticHash, Frames, Bins, FrameMs, state.Conditions, preferredTakeHash: 1, takeHasAudio: null, out var loaded));

            // Recomputing the same conditions must find no changed frame.
            var unchanged = DiffSingerAcousticInpaint.BuildChangedMask(
                loaded.Conditions, CurrentConditions(seed: 1), Frames);
            Assert.DoesNotContain(true, unchanged);

            // A changed wide condition is detected frame by frame.
            var edited = CurrentConditions(seed: 1);
            edited[1].Values[4 * edited[1].ValuesPerFrame] += 1f;
            var changed = DiffSingerAcousticInpaint.BuildChangedMask(loaded.Conditions, edited, Frames);
            Assert.True(changed[4]);
            Assert.Single(Enumerable.Range(0, Frames).Where(frame => changed[frame]));
        }

        [Fact]
        public void ReloadedMelKeepsTheFramesTheModelPins() {
            var state = MakeState(takeHash: 1, seed: 1);
            DiffSingerAcousticStateSidecar.Save(19, AcousticHash, 960, 42, 1, state);
            Assert.True(DiffSingerAcousticStateSidecar.TryLoad(
                19, AcousticHash, Frames, Bins, FrameMs, state.Conditions, preferredTakeHash: 1, takeHasAudio: null, out var loaded));

            var mask = Enumerable.Repeat(false, Frames).ToArray();
            mask[0] = mask[1] = true;
            Assert.True(DiffSingerAcousticInpaint.VerifyRetainedFrames(
                loaded.Mel, loaded.Mel, mask, Frames, Bins, out float maxDifference));
            Assert.Equal(0f, maxDifference);
        }

        [Fact]
        public void NewestTakeWithAudioStandsInWhenNoMarkerExists() {
            DiffSingerAcousticStateSidecar.Save(20, AcousticHash, 960, 42, 1, MakeState(1, seed: 1));
            DiffSingerAcousticStateSidecar.Save(20, AcousticHash, 960, 42, 2, MakeState(2, seed: 2));

            Assert.True(DiffSingerAcousticStateSidecar.TryLoad(
                20, AcousticHash, Frames, Bins, FrameMs, CurrentConditions(seed: 1),
                preferredTakeHash: null, takeHasAudio: takeHash => takeHash == 1,
                out var heard));
            Assert.Equal(1UL, heard.PhraseHash);

            Assert.False(DiffSingerAcousticStateSidecar.TryLoad(
                20, AcousticHash, Frames, Bins, FrameMs, CurrentConditions(seed: 1),
                preferredTakeHash: null, takeHasAudio: _ => false,
                out _));
        }

        static AcousticInpaintState MakeState(ulong takeHash, int seed) {
            var mel = Enumerable.Range(0, Frames * Bins)
                .Select(i => (float)Math.Sin((i + seed) * 0.37))
                .ToArray();
            var f0 = Enumerable.Range(0, Frames)
                .Select(i => 220f + seed * 10 + i)
                .ToArray();
            var spk = Enumerable.Range(0, Frames * 3)
                .Select(i => 0.1f * ((seed + i) % 10))
                .ToArray();
            var conditions = new[] {
                new AcousticCondition("f0", f0),
                new AcousticCondition("spk_embed", spk, 3),
            };
            return new AcousticInpaintState(
                0, AcousticHash, 960, Frames, Bins, FrameMs,
                mel, conditions, 42, takeHash);
        }

        static AcousticCondition[] CurrentConditions(int seed) {
            var f0 = Enumerable.Range(0, Frames)
                .Select(i => 220f + seed * 10 + i)
                .ToArray();
            var spk = Enumerable.Range(0, Frames * 3)
                .Select(i => 0.1f * ((seed + i) % 10))
                .ToArray();
            return new[] {
                new AcousticCondition("f0", f0),
                new AcousticCondition("spk_embed", spk, 3),
            };
        }
    }
}
