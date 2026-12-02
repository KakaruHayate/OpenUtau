using System;
using System.IO;
using System.Linq;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Core {
    /// <summary>
    /// The variance retake sidecar is what lets a local retake survive a restart (and a
    /// song longer than the in-memory working set). Its manifest must hand back the take
    /// that was actually heard, and must stay silent on anything it cannot vouch for.
    /// </summary>
    [Collection(RenderSingletonCollection.Name)]
    public class DiffSingerVarianceStateSidecarTest : IDisposable {
        const ulong ModelHash = 0x1234_5678_9abc_def0UL;
        readonly string root;
        readonly bool previousStateCache;

        public DiffSingerVarianceStateSidecarTest() {
            root = Path.Combine(Path.GetTempPath(), "OpenUtau.Test",
                "VarianceSidecar", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            DiffSingerVarianceStateSidecar.SetRootForTests(root);
            previousStateCache = Preferences.Default.DiffSingerRetakeStateCache;
            Preferences.Default.DiffSingerRetakeStateCache = true;
        }

        public void Dispose() {
            Preferences.Default.DiffSingerRetakeStateCache = previousStateCache;
            DiffSingerVarianceStateSidecar.SetRootForTests(null);
            try {
                Directory.Delete(root, recursive: true);
            } catch {
                // Best effort temp cleanup.
            }
        }

        [Fact]
        public void RoundTripsTheVarianceStateOfATake() {
            var state = MakeState(seed: 1, totalFrames: 8);
            DiffSingerVarianceStateSidecar.Save(50, ModelHash, Snapshot(50, takeHash: 900, state));

            Assert.True(DiffSingerVarianceStateSidecar.TryLoad(
                50, ModelHash, 8, preferredTakeHash: 900, takeHasAudio: null, out ulong takeHash, out var loaded));

            Assert.Equal(900UL, takeHash);
            Assert.Equal(state.pitch, loaded.pitch);
            AssertClose(state.speakerEmbed!, loaded.speakerEmbed!);
            Assert.True(loaded.SpeakerEmbedQuantized);
            // The predictor outputs drive the real curves and the acoustic conditions, so
            // they are stored losslessly rather than as float16.
            Assert.Equal(state.result.breathiness!, loaded.result.breathiness!);
            Assert.Equal(state.result.voicing!, loaded.result.voicing!);
            Assert.Equal(state.result.tension!, loaded.result.tension!);
            Assert.Null(loaded.result.energy);
            Assert.Equal(state.result.totalFrames, loaded.result.totalFrames);
            Assert.Equal(state.result.frameMs, loaded.result.frameMs);
        }

        [Fact]
        public void PrefersTheTakeThatWasHeardOverTheNewestOne() {
            DiffSingerVarianceStateSidecar.Save(51, ModelHash, Snapshot(51, 1, MakeState(seed: 1, totalFrames: 6)));
            DiffSingerVarianceStateSidecar.Save(51, ModelHash, Snapshot(51, 2, MakeState(seed: 2, totalFrames: 6)));

            Assert.True(DiffSingerVarianceStateSidecar.TryLoad(51, ModelHash, 6, preferredTakeHash: 1, takeHasAudio: null, out ulong takeHash, out var heard));
            Assert.Equal(1UL, takeHash);
            Assert.Equal(MakeState(seed: 1, totalFrames: 6).pitch, heard.pitch);

            Assert.True(DiffSingerVarianceStateSidecar.TryLoad(51, ModelHash, 6, preferredTakeHash: null, takeHasAudio: null, out takeHash, out var newest));
            Assert.Equal(2UL, takeHash);
            Assert.Equal(MakeState(seed: 2, totalFrames: 6).pitch, newest.pitch);
        }

        [Fact]
        public void UnknownPreferredTakeIsRejected() {
            DiffSingerVarianceStateSidecar.Save(52, ModelHash, Snapshot(52, 7, MakeState(seed: 7, totalFrames: 5)));

            // A retake may only patch against a take it can name; falling back to an
            // arbitrary entry of the same structure could patch against a reverted take.
            Assert.False(DiffSingerVarianceStateSidecar.TryLoad(52, ModelHash, 5, preferredTakeHash: 99, takeHasAudio: null, out _, out _));
            Assert.True(DiffSingerVarianceStateSidecar.TryLoad(52, ModelHash, 5, preferredTakeHash: null, takeHasAudio: null, out ulong takeHash, out _));
            Assert.Equal(7UL, takeHash);
        }

        [Fact]
        public void OnlyTheNewestTakesAreKept() {
            for (ulong take = 1; take <= 6; take++) {
                DiffSingerVarianceStateSidecar.Save(53, ModelHash, Snapshot(53, take, MakeState(seed: (int)take, totalFrames: 4)));
            }

            string path = DiffSingerVarianceStateSidecar.PathFor(53);
            Assert.True(File.Exists(path));
            Assert.False(DiffSingerVarianceStateSidecar.TryLoad(53, ModelHash, 4, preferredTakeHash: 1, takeHasAudio: null, out _, out _));
            Assert.True(DiffSingerVarianceStateSidecar.TryLoad(53, ModelHash, 4, preferredTakeHash: 6, takeHasAudio: null, out ulong takeHash, out _));
            Assert.Equal(6UL, takeHash);
        }

        [Fact]
        public void ModelHashMismatchDiscardsTheFile() {
            DiffSingerVarianceStateSidecar.Save(54, ModelHash, Snapshot(54, 1, MakeState(seed: 1, totalFrames: 4)));
            string path = DiffSingerVarianceStateSidecar.PathFor(54);
            Assert.True(File.Exists(path));

            Assert.False(DiffSingerVarianceStateSidecar.TryLoad(54, ModelHash ^ 1, 4, preferredTakeHash: 1, takeHasAudio: null, out _, out _));
            Assert.False(File.Exists(path), "A state of another model must not be reused, and must not linger.");
        }

        [Fact]
        public void CorruptFileIsDiscarded() {
            DiffSingerVarianceStateSidecar.Save(55, ModelHash, Snapshot(55, 1, MakeState(seed: 1, totalFrames: 4)));
            string path = DiffSingerVarianceStateSidecar.PathFor(55);
            File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4, 5 });

            Assert.False(DiffSingerVarianceStateSidecar.TryLoad(55, ModelHash, 4, preferredTakeHash: 1, takeHasAudio: null, out _, out _));
            Assert.False(File.Exists(path));
        }

        [Fact]
        public void FeatureFlagTurnsTheDiskLayerOff() {
            Preferences.Default.DiffSingerRetakeStateCache = false;
            DiffSingerVarianceStateSidecar.Save(56, ModelHash, Snapshot(56, 1, MakeState(seed: 1, totalFrames: 4)));

            Assert.False(File.Exists(DiffSingerVarianceStateSidecar.PathFor(56)));
            Assert.False(DiffSingerVarianceStateSidecar.TryLoad(56, ModelHash, 4, preferredTakeHash: 1, takeHasAudio: null, out _, out _));
        }

        [Fact]
        public void DeletingAnOccurrenceRemovesOnlyItsManifests() {
            DiffSingerVarianceStateSidecar.Save(57, ModelHash, Snapshot(57, 1, MakeState(seed: 1, totalFrames: 4), phrasePosition: 960));
            DiffSingerVarianceStateSidecar.Save(58, ModelHash, Snapshot(58, 1, MakeState(seed: 1, totalFrames: 4), phrasePosition: 2400));

            DiffSingerVarianceStateSidecar.DeleteOccurrence(960, preEffectHash: 42);

            Assert.False(File.Exists(DiffSingerVarianceStateSidecar.PathFor(57)));
            Assert.True(File.Exists(DiffSingerVarianceStateSidecar.PathFor(58)));
        }

        [Fact]
        public void SidecarRoundingIsNotAnEdit() {
            var state = MakeState(seed: 3, totalFrames: 5);
            DiffSingerVarianceStateSidecar.Save(59, ModelHash, Snapshot(59, 1, state));
            Assert.True(DiffSingerVarianceStateSidecar.TryLoad(59, ModelHash, 5, preferredTakeHash: 1, takeHasAudio: null, out _, out var loaded));

            // A fresh prediction of the same conditions must compare equal once quantized.
            var fresh = DiffSingerVariancePatch.QuantizeFloat16(state.speakerEmbed!);
            var mask = DiffSingerVariancePatch.BuildChangedFrameMask(
                loaded.speakerEmbed!, fresh, loaded.result.totalFrames, 1e-4f);

            Assert.DoesNotContain(true, mask);
        }

        [Fact]
        public void NewestTakeWithAudioStandsInWhenNoMarkerExists() {
            DiffSingerVarianceStateSidecar.Save(60, ModelHash, Snapshot(60, 1, MakeState(seed: 1, totalFrames: 4)));
            DiffSingerVarianceStateSidecar.Save(60, ModelHash, Snapshot(60, 2, MakeState(seed: 2, totalFrames: 4)));

            // The newest take has no wav on disk, so a fresh process must not use it.
            Assert.True(DiffSingerVarianceStateSidecar.TryLoad(
                60, ModelHash, 4, preferredTakeHash: null,
                takeHasAudio: takeHash => takeHash == 1,
                out ulong takeHash, out _));
            Assert.Equal(1UL, takeHash);

            Assert.False(DiffSingerVarianceStateSidecar.TryLoad(
                60, ModelHash, 4, preferredTakeHash: null,
                takeHasAudio: _ => false,
                out _, out _));
        }

        [Fact]
        public void TruncatedSpeakerPayloadIsRejected() {
            var state = MakeState(seed: 4, totalFrames: 20);
            DiffSingerVarianceStateSidecar.Save(61, ModelHash, Snapshot(61, 1, state));
            string path = DiffSingerVarianceStateSidecar.PathFor(61);
            var bytes = File.ReadAllBytes(path);
            // 48 byte header + 18 byte take header + 20 float32 pitch = 146; cut 40 bytes
            // into the 20 * 4 value float16 speaker payload.
            File.WriteAllBytes(path, bytes.Take(146 + 40).ToArray());

            Assert.False(DiffSingerVarianceStateSidecar.TryLoad(
                61, ModelHash, 20, preferredTakeHash: 1, takeHasAudio: null, out _, out _));
            Assert.False(File.Exists(path));
        }

        static VarianceRetakeSnapshot Snapshot(
                ulong key, ulong takeHash, VariancePatchState state, int phrasePosition = 960) {
            return new VarianceRetakeSnapshot(key, takeHash, state, phrasePosition, preEffectHash: 42);
        }

        static VariancePatchState MakeState(int seed, int totalFrames) {
            var pitch = Enumerable.Range(0, totalFrames).Select(i => 60f + seed + i * 0.1f).ToArray();
            var speaker = Enumerable.Range(0, totalFrames * 4).Select(i => 0.01f * ((seed + i) % 100)).ToArray();
            var result = new VarianceResult {
                breathiness = Enumerable.Range(0, totalFrames).Select(i => 0.5f + seed * 0.01f + i * 0.001f).ToArray(),
                voicing = Enumerable.Range(0, totalFrames).Select(i => 0.25f + seed * 0.02f).ToArray(),
                tension = Enumerable.Range(0, totalFrames).Select(i => -0.5f + seed * 0.03f).ToArray(),
                frameMs = 1000f * 512 / 44100,
                headFrames = 1,
                tailFrames = 2,
                totalFrames = totalFrames,
            };
            return new VariancePatchState(pitch, speaker, result);
        }

        static void AssertClose(float[] expected, float[] actual) {
            Assert.Equal(expected.Length, actual.Length);
            for (int i = 0; i < expected.Length; i++) {
                Assert.InRange(actual[i], expected[i] - 0.01f, expected[i] + 0.01f);
            }
        }
    }
}
