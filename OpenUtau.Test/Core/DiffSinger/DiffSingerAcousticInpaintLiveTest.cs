using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Render;
using OpenUtau.Core.Util;
using OpenUtau.Core.Ustx;
using Xunit;
using UstxFormat = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.Core {
    /// <summary>
    /// Live check against a voicebank whose acoustic model was exported with
    /// inpainting (`use_inpaint: true`): an edit must leave the mel, and as much of
    /// the audio as the vocoder allows, outside the changed frames untouched.
    ///
    /// Opt-in, because it needs a prepared voicebank on disk:
    /// <code>
    /// OPENUTAU_TEST_INPAINT_SINGERS=E:\temp\Singers dotnet run --project OpenUtau.Test
    /// </code>
    /// Skipped when that variable is unset, so CI is unaffected.
    /// </summary>
    [Collection(RenderSingletonCollection.Name)]
    public class DiffSingerAcousticInpaintLiveTest {
        /// <summary>Room for the vocoder's receptive field around the regenerated frames.</summary>
        const int VocoderGuardSamples = 8192;

        /// <summary>
        /// With the level off the graph still needs its inpainting inputs; they must be
        /// fed as an all-true mask over a zero reference, not omitted.
        /// </summary>
        [Fact]
        public void FullReRenderFeedsTheRequiredInputsWithoutKeepingAnything() {
            using var fixture = new Fixture();
            Preferences.Default.DiffSingerLocalRetakeLevel = (int)DiffSingerLocalRetake.Off;
            var (project, track, part) = BuildPart(fixture.Singer, fixture.Renderer);
            if (!fixture.DsSinger.dsConfig.useSpeedEmbed) {
                Assert.Skip("The velocity edit needs a voicebank with useSpeedEmbed.");
            }
            var velocity = AddCurve(project, part, DiffSingerUtils.VELC, "velocity (curve)", 0, 200, 100);

            var phrase1 = BuildPhrase(project, track, part, 1);
            fixture.PrepareFirstTake(phrase1);
            var samples1 = fixture.Render(phrase1);
            Assert.Empty(fixture.DsSinger.AcousticInpaintStates.Snapshot());

            velocity.ys[velocity.ys.Count / 2] = 160;
            var phrase2 = BuildPhrase(project, track, part, 2);
            fixture.PrepareTake(phrase2);
            var samples2 = fixture.Render(phrase2);

            Assert.Empty(fixture.DsSinger.AcousticInpaintStates.Snapshot());
            Assert.Equal(samples1.Length, samples2.Length);
            Assert.True(samples1.Where((sample, index) => sample != samples2[index]).Any(),
                "A full re-render should sample the phrase again.");
        }

        /// <summary>
        /// A velocity edit changes no pitch, so the vocoder source is identical and the
        /// whole waveform outside the regenerated frames must be bit-identical.
        /// </summary>
        [Fact]
        public void VelocityEditKeepsTheWholeRestOfTheAudio() {
            using var fixture = new Fixture();
            var (project, track, part) = BuildPart(fixture.Singer, fixture.Renderer);
            if (!fixture.DsSinger.dsConfig.useSpeedEmbed) {
                Assert.Skip("The velocity edit needs a voicebank with useSpeedEmbed.");
            }
            var velocity = AddCurve(project, part, DiffSingerUtils.VELC, "velocity (curve)", 0, 200, 100);

            var phrase1 = BuildPhrase(project, track, part, 1);
            fixture.PrepareFirstTake(phrase1);
            var samples1 = fixture.Render(phrase1);
            var state1 = fixture.TakeState();

            velocity.ys[velocity.ys.Count / 2] = 160;
            var phrase2 = BuildPhrase(project, track, part, 2);
            fixture.PrepareTake(phrase2);
            Assert.NotEqual(phrase1.hash, phrase2.hash);
            var samples2 = fixture.Render(phrase2);
            var state2 = fixture.TakeState();

            bool[] mask = CompareMask(state1, state2);
            Assert.Equal(samples1.Length, samples2.Length);
            AssertNoDifferenceOutside(fixture.SamplesPerFrame, mask, samples1, samples2, out bool insideChanged);
            Assert.True(insideChanged, "The edited region should sound different.");
        }

        /// <summary>
        /// A pitch edit changes the vocoder's phase source from the edit onward, so the
        /// waveform after it cannot be sample-identical; everything before it must be,
        /// and the mel outside the mask must be bit-identical.
        /// </summary>
        [Fact]
        public void PitchEditKeepsTheMelAndTheAudioBeforeIt() {
            using var fixture = new Fixture();
            var (project, track, part) = BuildPart(fixture.Singer, fixture.Renderer);
            var pitch = AddCurve(project, part, UstxFormat.PITD, "pitch bend", -1200, 1200, 0);

            var phrase1 = BuildPhrase(project, track, part, 1);
            fixture.PrepareFirstTake(phrase1);
            var samples1 = fixture.Render(phrase1);
            var state1 = fixture.TakeState();

            pitch.ys[pitch.ys.Count / 2] += 200;
            var phrase2 = BuildPhrase(project, track, part, 2);
            fixture.PrepareTake(phrase2);
            Assert.NotEqual(phrase1.hash, phrase2.hash);
            var samples2 = fixture.Render(phrase2);
            var state2 = fixture.TakeState();

            bool[] mask = CompareMask(state1, state2);
            Assert.True(
                DiffSingerAcousticInpaint.VerifyRetainedFrames(
                    state2.Mel, state1.Mel, mask, state1.TotalFrames, state1.Bins, out float maxDifference),
                $"Kept mel frames changed (max difference {maxDifference}).");

            Assert.Equal(samples1.Length, samples2.Length);
            int firstChanged = Array.IndexOf(mask, true);
            int guardStart = (int)Math.Max(0, firstChanged * fixture.SamplesPerFrame - VocoderGuardSamples);
            for (int i = 0; i < guardStart; i++) {
                if (samples1[i] != samples2[i]) {
                    Assert.Fail($"Sample {i} before the edit changed, but nothing before it was regenerated.");
                }
            }
        }

        /// <summary>
        /// A local pitch edit must reuse the previous variance prediction outside the
        /// retaken frames, so the displayed real tension curve changes only there.
        /// </summary>
        [Fact]
        public void PitchEditKeepsVarianceRealCurvesOutsideTheEditedFrames() {
            using var fixture = new Fixture();
            if (!fixture.PredictsTension) {
                Assert.Skip("The real-curve check needs a voicebank that predicts tension.");
            }
            var (project, track, part) = BuildPart(fixture.Singer, fixture.Renderer);
            var pitch = AddCurve(project, part, UstxFormat.PITD, "pitch bend", -1200, 1200, 0);

            var phrase1 = BuildPhrase(project, track, part, 1);
            fixture.PrepareFirstTake(phrase1);
            var tenc1 = fixture.RenderWithRealCurves(phrase1).Single(curve => curve.abbr == UstxFormat.TENC);

            pitch.ys[pitch.ys.Count / 2] += 200;
            var phrase2 = BuildPhrase(project, track, part, 2);
            fixture.PrepareTake(phrase2);
            var tenc2 = fixture.RenderWithRealCurves(phrase2).Single(curve => curve.abbr == UstxFormat.TENC);

            Assert.Equal(tenc1.values.Length, tenc2.values.Length);
            int changed = 0;
            for (int i = 0; i < tenc1.values.Length; i++) {
                if (Math.Abs(tenc1.values[i] - tenc2.values[i]) > 1e-4f) {
                    changed++;
                }
            }
            Assert.True(changed > 0, "The pitch edit should change tension near the edit.");
            Assert.True(changed < tenc1.values.Length / 4,
                $"TENC changed on {changed}/{tenc1.values.Length} frames; the variance state was not reused.");
        }

        /// <summary>
        /// Enabling local retaking after rendering with it off must keep the frames of
        /// the take the user last heard, not those of the take from before it was
        /// disabled.
        /// </summary>
        [Fact]
        public void ReferenceFollowsTheTakeHeardWhileRetakesAreOff() {
            using var fixture = new Fixture();
            var (project, track, part) = BuildPart(fixture.Singer, fixture.Renderer);
            if (!fixture.DsSinger.dsConfig.useSpeedEmbed) {
                Assert.Skip("The velocity edit needs a voicebank with useSpeedEmbed.");
            }
            var velocity = AddCurve(project, part, DiffSingerUtils.VELC, "velocity (curve)", 0, 200, 100);

            // Retakes on: this render is the first reference.
            var phrase1 = BuildPhrase(project, track, part, 1);
            fixture.PrepareFirstTake(phrase1);
            fixture.Render(phrase1);
            var state1 = fixture.TakeState();
            float[] mel1 = state1.Mel.ToArray();

            // Retakes off: a plain full render. The reference must follow that take.
            Preferences.Default.DiffSingerLocalRetakeLevel = (int)DiffSingerLocalRetake.Off;
            velocity.ys[velocity.ys.Count / 3] = 150;
            var phrase2 = BuildPhrase(project, track, part, 2);
            fixture.PrepareTake(phrase2);
            fixture.Render(phrase2);
            var state2 = fixture.TakeState();
            Assert.NotSame(state1, state2);
            Assert.Equal(phrase2.hash, state2.PhraseHash);
            Assert.False(mel1.SequenceEqual(state2.Mel),
                "A render with retaking off should replace the reference with the new take.");

            // Retakes on again: the next edit keeps the frames of take 2.
            Preferences.Default.DiffSingerLocalRetakeLevel = (int)DiffSingerLocalRetake.VarianceAndAcoustic;
            velocity.ys[velocity.ys.Count * 3 / 4] = 170;
            var phrase3 = BuildPhrase(project, track, part, 3);
            fixture.PrepareTake(phrase3);
            fixture.Render(phrase3);
            var state3 = fixture.TakeState();
            Assert.Equal(phrase3.hash, state3.PhraseHash);

            bool[] mask = DiffSingerAcousticInpaint.Expand(
                DiffSingerAcousticInpaint.BuildChangedMask(
                    state2.Conditions, state3.Conditions, state2.TotalFrames),
                DiffSingerAcousticInpaint.MarginFrames);
            Assert.Contains(true, mask);
            Assert.Contains(false, mask);
            Assert.True(
                DiffSingerAcousticInpaint.VerifyRetainedFrames(
                    state3.Mel, state2.Mel, mask, state2.TotalFrames, state2.Bins, out float maxDifference),
                "Kept frames should come from the take rendered while retakes were off " +
                $"(max difference {maxDifference}).");
        }

        /// <summary>
        /// A render pass served from the wav cache must not call the variance model for
        /// phrases whose take did not change; a pitch edit then refreshes that phrase again.
        /// </summary>
        [Fact]
        public void LazyRealCurveRefreshSkipsTheVarianceModelOnAWavCacheHit() {
            using var fixture = new Fixture();
            var (project, track, part) = BuildPart(fixture.Singer, fixture.Renderer);
            var pitch = AddCurve(project, part, UstxFormat.PITD, "pitch bend", -1200, 1200, 0);
            part.renderPhrases.Clear();
            part.renderPhrases.AddRange(RenderPhrase.FromPart(project, track, part));
            foreach (var phrase in part.renderPhrases) {
                fixture.PrepareFirstTake(phrase);
            }

            var previousProject = DocManager.Inst.TakeProjectForTest(project);
            var previousSink = DocManager.Inst.CommandSink;
            var previousPost = DocManager.Inst.PostOnUIThread;
            // A test host has no UI thread; the command sink already intercepts every
            // notification, so running the post inline just replaces the dispatch.
            DocManager.Inst.PostOnUIThread = action => action();
            DocManager.Inst.CommandSink = command => {
                switch (command) {
                    case RealCurvesUpdatedNotification updated when updated.part is UVoicePart voicePart:
                        RealCurveUpdater.Apply(project, voicePart, updated.updates);
                        // Mimic the UI-thread apply handler: only accepted takes get coverage.
                        var currentHashes = voicePart.renderPhrases.Select(phrase => phrase.hash).ToHashSet();
                        RealCurveCoverageStore.RecordApplied(voicePart, currentHashes, updated.publications);
                        break;
                    case RealCurveCoverageNotification coverage when coverage.part is UVoicePart coveragePart:
                        RealCurveUpdater.TrimToCoverage(project, coveragePart, coverage.ranges);
                        break;
                }
            };
            try {
                RealCurveCoverageStore.Clear();
                RealCurveCoverageStore.ResetStatistics();
                DsVariance.ResetProcessCallCount();
                var engine = new RenderEngine(project);

                {
                    var firstCancellation = new CancellationTokenSource();
                    engine.RenderTracks(TaskScheduler.Default, ref firstCancellation, new MixPlanner());
                    firstCancellation.Dispose();
                }
                long firstPassCalls = DsVariance.ProcessCallCount;
                long firstPassSkips = RealCurveCoverageStore.SkippedCount;
                Assert.True(firstPassCalls > 0, "The first pass must predict the variance curves.");
                Assert.Equal(0, firstPassSkips);

                {
                    var secondCancellation = new CancellationTokenSource();
                    engine.RenderTracks(TaskScheduler.Default, ref secondCancellation, new MixPlanner());
                    secondCancellation.Dispose();
                }
                Assert.Equal(firstPassCalls, DsVariance.ProcessCallCount);
                Assert.True(RealCurveCoverageStore.SkippedCount > firstPassSkips,
                    "A phrase served from the wav cache must skip the variance refresh.");

                // A changed take must not stay skipped: the edited phrase refreshes again.
                pitch.ys[pitch.ys.Count / 2] += 200;
                part.renderPhrases.Clear();
                part.renderPhrases.AddRange(RenderPhrase.FromPart(project, track, part));
                foreach (var phrase in part.renderPhrases) {
                    fixture.PrepareTake(phrase);
                }
                {
                    var thirdCancellation = new CancellationTokenSource();
                    engine.RenderTracks(TaskScheduler.Default, ref thirdCancellation, new MixPlanner());
                    thirdCancellation.Dispose();
                }
                Assert.True(DsVariance.ProcessCallCount > firstPassCalls,
                    "A changed take must refresh its real curves.");
            } finally {
                // The coalesced waveform pump posts a little after the pass; let it retire
                // before the command sink goes away.
                Thread.Sleep(300);
                DocManager.Inst.CommandSink = previousSink;
                DocManager.Inst.PostOnUIThread = previousPost;
                DocManager.Inst.TakeProjectForTest(previousProject);
                RealCurveCoverageStore.Clear();
                DsVariance.ResetProcessCallCount();
            }
        }

        /// <summary>
        /// The variance retake state of the heard take must survive a restart (model
        /// sessions and in-memory caches gone, disk kept), so a later pitch edit still
        /// patches instead of re-predicting the whole phrase.
        /// </summary>
        [Fact]
        public void VarianceRetakeStateSurvivesARestart() {
            using var fixture = new Fixture();
            if (!fixture.PredictsTension) {
                Assert.Skip("The real-curve check needs a voicebank that predicts tension.");
            }
            var (project, track, part) = BuildPart(fixture.Singer, fixture.Renderer);
            var pitch = AddCurve(project, part, UstxFormat.PITD, "pitch bend", -1200, 1200, 0);

            var phrase1 = BuildPhrase(project, track, part, 1);
            fixture.PrepareFirstTake(phrase1);
            var tenc1 = fixture.RenderWithRealCurves(phrase1).Single(curve => curve.abbr == UstxFormat.TENC);
            var sidecarDirectory = Path.Combine(
                PathManager.Inst.CachePath, DiffSingerVarianceStateSidecar.DirectoryName);
            Assert.NotEmpty(Directory.GetFiles(sidecarDirectory, "*.bin"));

            // Restart: every model session and in-process cache is dropped, the disk stays.
            fixture.DsSinger.FreeMemory();

            pitch.ys[pitch.ys.Count / 2] += 200;
            var phrase2 = BuildPhrase(project, track, part, 2);
            fixture.PrepareTake(phrase2);
            var tenc2 = fixture.RenderWithRealCurves(phrase2).Single(curve => curve.abbr == UstxFormat.TENC);

            Assert.Equal(tenc1.values.Length, tenc2.values.Length);
            int changed = 0;
            for (int i = 0; i < tenc1.values.Length; i++) {
                if (Math.Abs(tenc1.values[i] - tenc2.values[i]) > 1e-4f) {
                    changed++;
                }
            }
            Assert.True(changed > 0, "The pitch edit should change tension near the edit.");
            Assert.True(changed < tenc1.values.Length / 4,
                $"TENC changed on {changed}/{tenc1.values.Length} frames; the sidecar state was not reused.");
        }

        /// <summary>
        /// The acoustic retake state must survive the same restart: the kept frames come
        /// from the heard take's mel (stored as float16), and only the edited frames are
        /// regenerated.
        /// </summary>
        [Fact]
        public void AcousticRetakeStateSurvivesARestart() {
            using var fixture = new Fixture();
            var (project, track, part) = BuildPart(fixture.Singer, fixture.Renderer);
            var pitch = AddCurve(project, part, UstxFormat.PITD, "pitch bend", -1200, 1200, 0);

            var phrase1 = BuildPhrase(project, track, part, 1);
            fixture.PrepareFirstTake(phrase1);
            fixture.Render(phrase1);
            var state1 = fixture.TakeState();
            float[] mel1 = state1.Mel.ToArray();
            var sidecarDirectory = Path.Combine(
                PathManager.Inst.CachePath, DiffSingerAcousticStateSidecar.DirectoryName);
            Assert.NotEmpty(Directory.GetFiles(sidecarDirectory, "*.bin"));

            fixture.DsSinger.FreeMemory();

            pitch.ys[pitch.ys.Count / 2] += 200;
            var phrase2 = BuildPhrase(project, track, part, 2);
            fixture.PrepareTake(phrase2);
            fixture.Render(phrase2);
            var state2 = fixture.TakeState();

            bool[] mask = DiffSingerAcousticInpaint.Expand(
                DiffSingerAcousticInpaint.BuildChangedMask(
                    state1.Conditions, state2.Conditions, state1.TotalFrames),
                DiffSingerAcousticInpaint.MarginFrames);
            Assert.Contains(true, mask);
            Assert.Contains(false, mask);
            Assert.True(DiffSingerAcousticInpaint.CountChanged(mask) < state1.TotalFrames,
                "The restart must keep the unedited frames.");
            var quantizedMel = mel1.Select(value => (float)(Half)value).ToArray();
            Assert.True(
                DiffSingerAcousticInpaint.VerifyRetainedFrames(
                    state2.Mel, quantizedMel, mask, state1.TotalFrames, state1.Bins, out float maxDifference),
                $"Kept mel frames do not match the heard take (max difference {maxDifference}).");
        }

        /// <summary>
        /// A voicebank without the inpainting graph cannot take <c>ref_mel</c>, so the
        /// renderer stitches the new mel into the previous take in the mel domain. A
        /// condition-neutral edit must reuse the mel without sampling the acoustic model.
        /// </summary>
        [Fact]
        public void MelSpliceReusesTheMelWithoutSamplingForANeutralEdit() {
            using var fixture = new Fixture(requireInpaint: false);
            var (project, track, part) = BuildPart(fixture.Singer, fixture.Renderer);
            var dynamics = AddCurve(project, part, UstxFormat.DYN, "dynamics (curve)", -240, 120, 0);

            var phrase1 = BuildPhrase(project, track, part, 1);
            fixture.PrepareFirstTake(phrase1);
            DiffSingerRenderer.ResetAcousticRunCount();
            fixture.Render(phrase1);
            var state1 = fixture.TakeState();
            Assert.Equal(1, DiffSingerRenderer.AcousticRunCount);
            float[] mel1 = state1.Mel.ToArray();

            // Dynamics only scales the waveform after the models: the acoustic conditions
            // are identical, so the previous mel can be reused as-is.
            dynamics.ys[dynamics.ys.Count / 2] += 100;
            var phrase2 = BuildPhrase(project, track, part, 2);
            fixture.PrepareTake(phrase2);
            fixture.Render(phrase2);

            Assert.Equal(1, DiffSingerRenderer.AcousticRunCount);
            var state2 = fixture.TakeState();
            Assert.Equal((ulong)phrase2.hash, state2.PhraseHash);
            Assert.Equal(mel1, state2.Mel);
        }

        /// <summary>
        /// For a non-inpainting bank, a render with retakes off must still refresh an
        /// existing splice reference: otherwise OnTakeRegistered drops it and a later
        /// local edit falls back to a full-phrase render.
        /// </summary>
        [Fact]
        public void MelSpliceReferenceFollowsTheHeardTakeWhileRetakesAreOff() {
            using var fixture = new Fixture(requireInpaint: false);
            var (project, track, part) = BuildPart(fixture.Singer, fixture.Renderer);
            var pitch = AddCurve(project, part, UstxFormat.PITD, "pitch bend", -1200, 1200, 0);

            var phrase1 = BuildPhrase(project, track, part, 1);
            fixture.PrepareFirstTake(phrase1);
            fixture.Render(phrase1);
            var state1 = fixture.TakeState();
            float[] mel1 = state1.Mel.ToArray();

            // Retakes off: a plain full render. The reference must follow that take.
            Preferences.Default.DiffSingerLocalRetakeLevel = (int)DiffSingerLocalRetake.Off;
            pitch.ys[pitch.ys.Count / 3] += 150;
            var phrase2 = BuildPhrase(project, track, part, 2);
            fixture.PrepareTake(phrase2);
            fixture.Render(phrase2);
            var state2 = fixture.TakeState();
            Assert.NotSame(state1, state2);
            Assert.Equal((ulong)phrase2.hash, state2.PhraseHash);
            Assert.False(mel1.SequenceEqual(state2.Mel),
                "A render with retaking off should replace the reference with the new take.");

            // Retakes on again: the next edit keeps take 2's frames outside the edit.
            Preferences.Default.DiffSingerLocalRetakeLevel = (int)DiffSingerLocalRetake.VarianceAndAcoustic;
            pitch.ys[pitch.ys.Count * 3 / 4] += 150;
            var phrase3 = BuildPhrase(project, track, part, 3);
            fixture.PrepareTake(phrase3);
            fixture.Render(phrase3);
            var state3 = fixture.TakeState();
            Assert.Equal((ulong)phrase3.hash, state3.PhraseHash);

            bool[] mask = DiffSingerAcousticInpaint.Expand(
                DiffSingerAcousticInpaint.BuildChangedMask(
                    state2.Conditions, state3.Conditions, state2.TotalFrames),
                DiffSingerAcousticInpaint.SpliceMarginFrames);
            Assert.Contains(true, mask);
            Assert.Contains(false, mask);
            Assert.Equal(0, CountMelDifferencesOutside(
                state2.Mel.ToArray(), state3.Mel.ToArray(), mask, state2.Bins));
        }

        /// <summary>
        /// The actual goal of the splice path: a partial pitch edit must leave the mel (and
        /// therefore the audio away from the seam) of a non-inpainting voicebank untouched,
        /// where the plain full re-render changes the whole phrase's mel.
        /// </summary>
        [Fact]
        public void MelSpliceKeepsTheUneditedFramesOfANonInpaintingBank() {
            using var fixture = new Fixture(requireInpaint: false);
            var (project, track, part) = BuildPart(fixture.Singer, fixture.Renderer);
            var pitch = AddCurve(project, part, UstxFormat.PITD, "pitch bend", -1200, 1200, 0);

            var phrase1 = BuildPhrase(project, track, part, 1);
            fixture.PrepareFirstTake(phrase1);
            var samples1 = fixture.Render(phrase1);
            var state1 = fixture.TakeState();
            float[] mel1 = state1.Mel.ToArray();

            pitch.ys[pitch.ys.Count / 2] += 200;
            var phrase2 = BuildPhrase(project, track, part, 2);

            // Splice path: previous take available, so only the changed span is new mel.
            fixture.PrepareTake(phrase2);
            var samplesSplice = fixture.Render(phrase2);
            var stateSplice = fixture.TakeState();

            // Baseline: the same take rendered with no previous state (what the old
            // whole-phrase pass produces).
            fixture.DsSinger.ForgetCachedReference(phrase2.position, phrase2.preEffectHash);
            fixture.PrepareTake(phrase2);
            fixture.Render(phrase2);
            var stateFull = fixture.TakeState();

            bool[] changed = DiffSingerAcousticInpaint.Expand(
                DiffSingerAcousticInpaint.BuildChangedMask(
                    state1.Conditions, stateSplice.Conditions, state1.TotalFrames),
                DiffSingerAcousticInpaint.SpliceMarginFrames);
            Assert.Contains(true, changed);
            Assert.Contains(false, changed);

            int spliceOutsideMelDiff = CountMelDifferencesOutside(mel1, stateSplice.Mel, changed, state1.Bins);
            int fullOutsideMelDiff = CountMelDifferencesOutside(mel1, stateFull.Mel, changed, state1.Bins);
            int firstChangedFrame = Array.IndexOf(changed, true);
            int lastChangedFrame = Array.LastIndexOf(changed, true);
            // A pitch edit changes the vocoder's phase from the edit onward even when the
            // mel is identical, so only the audio before the edit can stay sample-exact
            // (the same rule the inpainting pitch test follows).
            int beforeGuardEnd = (int)Math.Max(
                0, firstChangedFrame * fixture.SamplesPerFrame - VocoderGuardSamples);
            int beforeDiff = 0;
            for (int i = 0; i < beforeGuardEnd && i < samples1.Length && i < samplesSplice.Length; i++) {
                if (samples1[i] != samplesSplice[i]) {
                    beforeDiff++;
                }
            }
            int insideDiff = 0;
            for (int i = beforeGuardEnd; i < samples1.Length && i < samplesSplice.Length; i++) {
                if (samples1[i] != samplesSplice[i]) {
                    insideDiff++;
                }
            }
            Console.WriteLine($"MelSplice evaluation: frames={state1.TotalFrames} " +
                $"changed={DiffSingerAcousticInpaint.CountChanged(changed)} " +
                $"changedFrames=[{firstChangedFrame}..{lastChangedFrame}] " +
                $"spliceOutsideDiff={spliceOutsideMelDiff} fullOutsideDiff={fullOutsideMelDiff} " +
                $"beforeEditSamplesDiff={beforeDiff} afterEditSamplesDiff={insideDiff}");
            Assert.Equal(0, spliceOutsideMelDiff);
            Assert.True(fullOutsideMelDiff > 0,
                "The plain full re-render should change mel outside the edit; otherwise the comparison is meaningless.");
            Assert.Equal(0, beforeDiff);
            Assert.True(insideDiff > 0, "The edited region should sound different.");
        }

        static int CountMelDifferencesOutside(
                float[] before, float[] after, bool[] changed, int bins) {
            int differences = 0;
            for (int frame = 0; frame < changed.Length; frame++) {
                if (changed[frame]) {
                    continue;
                }
                for (int bin = 0; bin < bins; bin++) {
                    int index = frame * bins + bin;
                    if (before[index] != after[index]) {
                        differences++;
                    }
                }
            }
            return differences;
        }

        static bool[] CompareMask(AcousticInpaintState previous, AcousticInpaintState current) {
            // The mask the renderer used, rebuilt from the two condition snapshots.
            bool[] mask = DiffSingerAcousticInpaint.Expand(
                DiffSingerAcousticInpaint.BuildChangedMask(
                    previous.Conditions, current.Conditions, previous.TotalFrames),
                DiffSingerAcousticInpaint.MarginFrames);
            Assert.Contains(true, mask);
            Assert.Contains(false, mask);
            Assert.True(DiffSingerAcousticInpaint.CountChanged(mask) < previous.TotalFrames,
                "The edit should not have regenerated the whole phrase.");
            Assert.True(
                DiffSingerAcousticInpaint.VerifyRetainedFrames(
                    current.Mel, previous.Mel, mask, previous.TotalFrames, previous.Bins, out float maxDifference),
                $"Kept mel frames changed (max difference {maxDifference}).");
            return mask;
        }

        static void AssertNoDifferenceOutside(
                double samplesPerFrame, bool[] mask, float[] before, float[] after, out bool insideChanged) {
            int firstChanged = Array.IndexOf(mask, true);
            int lastChanged = Array.LastIndexOf(mask, true);
            int changedStart = (int)Math.Max(0, firstChanged * samplesPerFrame - VocoderGuardSamples);
            int changedEnd = (int)Math.Min(before.Length, (lastChanged + 1) * samplesPerFrame + VocoderGuardSamples);
            insideChanged = false;
            int outsideDifferences = 0;
            for (int i = 0; i < before.Length; i++) {
                if (before[i] == after[i]) {
                    continue;
                }
                if (i >= changedStart && i < changedEnd) {
                    insideChanged = true;
                } else {
                    outsideDifferences++;
                }
            }
            Assert.Equal(0, outsideDifferences);
        }

        static RenderPhrase BuildPhrase(UProject project, UTrack track, UVoicePart part, long generation) {
            var source = PhraseSource.FromPart(project, track, part, generation);
            Assert.True(source != null, "Phrase source should not be empty.");
            return source!.BuildPhrases().Single();
        }

        static UCurve AddCurve(
                UProject project, UVoicePart part, string abbr, string name,
                float min, float max, int defaultValue) {
            var descriptor = new UExpressionDescriptor(name, abbr, min, max, defaultValue) {
                type = UExpressionType.Curve,
            };
            project.RegisterExpression(descriptor);
            var curve = new UCurve(descriptor);
            for (int tick = 0; tick <= 960; tick += 20) {
                curve.xs.Add(tick);
                curve.ys.Add(defaultValue);
            }
            part.curves.Add(curve);
            return curve;
        }

        static (UProject, UTrack, UVoicePart) BuildPart(USinger singer, IRenderer renderer) {
            var project = new UProject();
            project.RegisterExpression(new UExpressionDescriptor("engine", "eng", 0, 100, 0) {
                options = new[] { "" },
            });
            project.RegisterExpression(new UExpressionDescriptor("volume", "vol", 0, 100, 100));
            project.RegisterExpression(new UExpressionDescriptor("velocity", "vel", 0, 100, 100));
            project.RegisterExpression(new UExpressionDescriptor("modulation", "mod", 0, 100, 0));
            project.RegisterExpression(new UExpressionDescriptor("direct", "dir", 0, 100, 0));
            project.RegisterExpression(new UExpressionDescriptor("shift", "shft", 0, 100, 0));
            project.RegisterExpression(new UExpressionDescriptor("attack", "atk", 0, 100, 100));
            project.RegisterExpression(new UExpressionDescriptor("decay", "dec", 0, 100, 100));

            var track = project.tracks[0];
            track.Singer = singer;
            track.RendererSettings.Renderer = renderer;

            var part = new UVoicePart { trackNo = 0, position = 0 };
            project.parts.Add(part);

            var note0 = UNote.Create();
            note0.position = 0;
            note0.duration = 480;
            note0.tone = 60;
            note0.lyric = "a";
            note0.ExtendedDuration = 480;
            var note1 = UNote.Create();
            note1.position = 480;
            note1.duration = 480;
            note1.tone = 62;
            note1.lyric = "a";
            note1.ExtendedDuration = 480;
            note0.Next = note1;
            note1.Prev = note0;
            part.notes.Add(note0);
            part.notes.Add(note1);

            string phonemeName = "zh/A";
            if (singer is DiffSingerSinger ds && ds.phonemes.Count > 0) {
                // The fixture must use a phoneme the voicebank can tokenize. Prefer the
                // usual zh/A, but do not assume it: other banks may be installed.
                phonemeName = ds.phonemes.Contains("zh/A")
                    ? "zh/A"
                    : ds.phonemes.FirstOrDefault(p => p.Contains('/')) ?? ds.phonemes[0];
            }
            var phoneme0 = new UPhoneme { position = 0, phoneme = phonemeName, Parent = note0 };
            var phoneme1 = new UPhoneme { position = note1.position, phoneme = phonemeName, Parent = note1 };
            part.phonemes.AddRange(new[] { phoneme0, phoneme1 });
            phoneme0.Next = phoneme1;
            phoneme1.Prev = phoneme0;
            var options = new ValidateOptions();
            phoneme0.Validate(options, project, track, part, note0);
            phoneme1.Validate(options, project, track, part, note1);
            Assert.False(phoneme0.Error, $"First phoneme errored: {phoneme0.ErrorException?.Message}");
            Assert.False(phoneme1.Error, $"Second phoneme errored: {phoneme1.ErrorException?.Message}");
            return (project, track, part);
        }

        /// <summary>
        /// Finds, loads and restores a DiffSinger voicebank from the environment: an
        /// inpainting bank (OPENUTAU_TEST_INPAINT_SINGERS) by default, or an ordinary bank
        /// (OPENUTAU_TEST_SINGERS) for the mel-splice tests. The fixture uses a phoneme from
        /// that voicebank's acoustic inventory. Tests that edit the velocity curve require
        /// <c>useSpeedEmbed</c>; the real-curve tests require the variance channel they check
        /// and skip otherwise.
        /// </summary>
        sealed class Fixture : IDisposable {
            readonly bool requireInpaint;
            readonly string? previousSingerPath;
            readonly int? previousLevel;
            readonly bool previousCache;
            readonly bool previousStateCache;
            readonly int previousSteps;
            readonly DiffSingerSinger dsSinger;
            bool searchRan;

            public DiffSingerSinger DsSinger => dsSinger;
            public USinger Singer => dsSinger;
            /// <summary>The TENC real curve only exists when the variance predictor produces tension.</summary>
            public bool PredictsTension => dsSinger.getVariancePredictor()?.PredictsTension ?? false;
            public DiffSingerRenderer Renderer { get; } = new DiffSingerRenderer();
            /// <summary>Output samples per mel frame: the renderer resamples every vocoder to 44.1 kHz.</summary>
            public double SamplesPerFrame { get; }

            public Fixture(bool requireInpaint = true) {
                this.requireInpaint = requireInpaint;
                string envName = requireInpaint
                    ? "OPENUTAU_TEST_INPAINT_SINGERS"
                    : "OPENUTAU_TEST_SINGERS";
                string? root = Environment.GetEnvironmentVariable(envName);
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) {
                    Assert.Skip($"Set {envName} to a folder with a DiffSinger voicebank " +
                        (requireInpaint ? "that supports inpainting." : "without inpainting."));
                }
                previousSingerPath = Preferences.Default.AdditionalSingerPath;
                previousLevel = Preferences.Default.DiffSingerLocalRetakeLevel;
                previousCache = Preferences.Default.DiffSingerTensorCache;
                previousStateCache = Preferences.Default.DiffSingerRetakeStateCache;
                previousSteps = Preferences.Default.DiffSingerSteps;

                try {
                    Preferences.Default.AdditionalSingerPath = root!;
                    Preferences.Default.DiffSingerLocalRetakeLevel = (int)DiffSingerLocalRetake.VarianceAndAcoustic;
                    Preferences.Default.DiffSingerTensorCache = false;
                    Preferences.Default.DiffSingerRetakeStateCache = true;
                    Preferences.Default.DiffSingerSteps = 5;
                    // VoicebankLoader opens character.txt with shift_jis; the app registers
                    // this provider in Program.cs, a test host has to do it itself.
                    System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

                    SingerManager.Inst.SearchAllSingers();
                    searchRan = true;
                    var candidates = SingerManager.Inst.Singers.Values
                        .Where(s => s.SingerType == USingerType.DiffSinger)
                        .ToList();
                    if (candidates.Count == 0) {
                        Assert.Fail($"No DiffSinger voicebank found under {root}.");
                        throw new InvalidOperationException();
                    }
                    // The folder may hold ordinary DiffSinger banks too; pick the first one
                    // that matches the requested contract instead of the first one.
                    DiffSingerSinger? selected = null;
                    foreach (var candidate in candidates) {
                        candidate.EnsureLoaded();
                        if (candidate is DiffSingerSinger ds && ds.Loaded
                            && ds.dsConfig.use_inpaint == requireInpaint
                            && (requireInpaint || ds.HasVariancePredictor)) {
                            selected = ds;
                            break;
                        }
                    }
                    if (selected == null) {
                        Assert.Fail(requireInpaint
                            ? $"No DiffSinger voicebank under {root} declares use_inpaint: true."
                            : $"No ordinary DiffSinger voicebank (variance predictor, no inpainting) found under {root}.");
                        throw new InvalidOperationException();
                    }
                    dsSinger = selected;
                    var vocoder = dsSinger.getVocoder();
                    SamplesPerFrame = vocoder.hop_size * 44100.0 / vocoder.sample_rate;
                } catch {
                    // A throwing constructor never reaches Dispose, so restore the
                    // process-wide preferences here before letting the failure through.
                    RestorePreferences();
                    throw;
                }
            }

            public float[] Render(RenderPhrase phrase) {
                using var cancellation = new CancellationTokenSource();
                var result = Renderer.Render(phrase, new Progress(phrase.phones.Length), 0, cancellation, false)
                    .GetAwaiter().GetResult();
                Assert.NotNull(result.samples);
                return result.samples;
            }

            /// <summary>Renders and returns the real curves the renderer reported for that phrase.</summary>
            public System.Collections.Generic.IReadOnlyList<RenderRealCurveResult> RenderWithRealCurves(RenderPhrase phrase) {
                using var cancellation = new CancellationTokenSource();
                System.Collections.Generic.IReadOnlyList<RenderRealCurveResult> curves = null!;
                var events = new RenderPhraseEvents(list => curves = list);
                var result = Renderer.Render(
                    phrase, new Progress(phrase.phones.Length), 0, cancellation, false, events)
                    .GetAwaiter().GetResult();
                Assert.NotNull(result.samples);
                return curves;
            }

            /// <summary>The state the acoustic render just kept, with the phrase identity checked.</summary>
            public AcousticInpaintState TakeState() {
                var states = dsSinger.AcousticInpaintStates.Snapshot();
                Assert.Single(states);
                return states[0];
            }

            /// <summary>
            /// Makes the take start from scratch: its wav is removed (a cached wav would skip
            /// the render and its state) and the occurrence's retake state is forgotten. Only
            /// this take's files are touched, never the developer's whole render cache.
            /// </summary>
            public void PrepareFirstTake(RenderPhrase phrase) {
                DeleteWav(phrase.hash);
                dsSinger.ForgetCachedReference(phrase.position, phrase.preEffectHash);
            }

            /// <summary>Removes an edited take's cached wav so the edit really renders again.</summary>
            public void PrepareTake(RenderPhrase phrase) {
                DeleteWav(phrase.hash);
            }

            void DeleteWav(ulong takeHash) {
                foreach (var file in Directory.EnumerateFiles(
                    PathManager.Inst.CachePath, $"ds-{takeHash:x16}-*.wav", SearchOption.TopDirectoryOnly)) {
                    File.Delete(file);
                }
            }

            public void Dispose() {
                RestorePreferences();
            }

            void RestorePreferences() {
                Preferences.Default.AdditionalSingerPath = previousSingerPath;
                Preferences.Default.DiffSingerLocalRetakeLevel = previousLevel;
                Preferences.Default.DiffSingerTensorCache = previousCache;
                Preferences.Default.DiffSingerRetakeStateCache = previousStateCache;
                Preferences.Default.DiffSingerSteps = previousSteps;
                if (!searchRan) {
                    return;
                }
                // The registry was built from the test path; rebuild it from the
                // restored paths so later tests do not observe the test voicebank.
                try {
                    SingerManager.Inst.SearchAllSingers();
                } catch {
                    // A refresh failure must not mask the test's own result.
                }
            }
        }
    }
}
