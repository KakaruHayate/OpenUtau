using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Core {
    /// <summary>
    /// The lazy real-curve refresh decides whether a rendered phrase should run the
    /// variance model again. It only may when the take changed; these tests pin that
    /// decision so a refactor cannot silently start rewriting curves (or stop
    /// refreshing an edited phrase).
    /// </summary>
    [Collection(RenderSingletonCollection.Name)]
    public class RealCurveCoverageStoreTest : IDisposable {
        readonly bool previousStateCache;

        public RealCurveCoverageStoreTest() {
            previousStateCache = Preferences.Default.DiffSingerRetakeStateCache;
            Preferences.Default.DiffSingerRetakeStateCache = true;
            RealCurveCoverageStore.Clear();
        }

        public void Dispose() {
            Preferences.Default.DiffSingerRetakeStateCache = previousStateCache;
            RealCurveCoverageStore.Clear();
        }

        [Fact]
        public void SameTakeIsReportedAsCovered() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture();
            var phrase = RenderPhrase.FromPart(project, track, part)[0];

            RealCurveCoverageStore.Record(part, phrase, new[] {
                Update("ene", phrase, 10, 20),
            });

            Assert.True(RealCurveCoverageStore.TryGet(part, phrase, out var ranges));
            Assert.Equal(new[] { (10, 20) }, ranges);
            Assert.Equal(1, RealCurveCoverageStore.Count(part));
        }

        [Fact]
        public void RebuiltPhraseWithSameTakeIsStillCovered() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture();
            var first = RenderPhrase.FromPart(project, track, part)[0];
            RealCurveCoverageStore.Record(part, first, new[] {
                Update("ene", first, 10, 20),
            });

            // A render pass rebuilds the phrase objects even when nothing changed.
            var rebuilt = RenderPhrase.FromPart(project, track, part)[0];

            Assert.Equal(first.hash, rebuilt.hash);
            Assert.True(RealCurveCoverageStore.TryGet(part, rebuilt, out _));
        }

        [Fact]
        public void PitchEditChangesTheTakeAndInvalidatesCoverage() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture();
            var before = RenderPhrase.FromPart(project, track, part)[0];
            RealCurveCoverageStore.Record(part, before, new[] {
                Update("ene", before, 10, 20),
            });

            part.notes.First().tuning += 100;
            var after = RenderPhrase.FromPart(project, track, part)[0];

            Assert.NotEqual(before.hash, after.hash);
            Assert.Equal(before.preEffectHash, after.preEffectHash);
            Assert.False(RealCurveCoverageStore.TryGet(part, after, out _));
        }

        [Fact]
        public void MovingThePartInvalidatesCoverageEvenWhenTheTakeHashIsEqual() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture();
            var before = RenderPhrase.FromPart(project, track, part)[0];
            RealCurveCoverageStore.Record(part, before, new[] {
                Update("ene", before, 10, 20),
            });

            part.position += 480;
            var after = RenderPhrase.FromPart(project, track, part)[0];

            Assert.Equal(before.hash, after.hash);
            Assert.NotEqual(before.position, after.position);
            Assert.False(RealCurveCoverageStore.TryGet(part, after, out _));
        }

        [Fact]
        public void CoverageIsMergedAcrossChannels() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture();
            var phrase = RenderPhrase.FromPart(project, track, part)[0];

            RealCurveCoverageStore.Record(part, phrase, new[] {
                Update("ene", phrase, 0, 20),
                Update("tenc", phrase, 10, 40),
                Update("brec", phrase, 50, 60),
            });

            Assert.True(RealCurveCoverageStore.TryGet(part, phrase, out var ranges));
            Assert.Equal(new[] { (0, 40), (50, 60) }, ranges);
        }

        [Fact]
        public void EmptyUpdatesAreNotRecorded() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture();
            var phrase = RenderPhrase.FromPart(project, track, part)[0];

            RealCurveCoverageStore.Record(part, phrase, Array.Empty<RealCurveUpdate>());

            Assert.False(RealCurveCoverageStore.TryGet(part, phrase, out _));
            Assert.Equal(0, RealCurveCoverageStore.Count(part));
        }

        [Fact]
        public void TrimmingRealCurvesDropsThePartCoverage() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture();
            var phrase = RenderPhrase.FromPart(project, track, part)[0];
            var curve = new UCurve(project.expressions["tenc"]);
            curve.xs.AddRange(new[] { 0, 480 });
            curve.ys.AddRange(new[] { 50, 50 });
            curve.realXs.AddRange(new[] { 0, 0, 960, 960 });
            curve.realYs.AddRange(new[] { -1, 500, -1, 500 });
            part.curves.Add(curve);
            RealCurveCoverageStore.Record(part, phrase, new[] {
                Update("tenc", phrase, 0, 480),
            });

            bool changed = RealCurveUpdater.TrimToCoverage(
                project, part, new List<(int start, int end)> { (0, 480) });

            Assert.True(changed);
            Assert.False(RealCurveCoverageStore.TryGet(part, phrase, out _));
        }

        [Fact]
        public void RecordAppliedKeepsOnlyTakesThatAreStillCurrent() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture();
            var phrases = RenderPhrase.FromPart(project, track, part);
            var current = phrases[0];
            var stale = phrases[1];

            RealCurveCoverageStore.RecordApplied(
                part,
                new HashSet<ulong> { current.hash },
                new[] {
                    (current, new[] { Update("ene", current, 0, 20) }),
                    (stale, new[] { Update("ene", stale, 0, 20) }),
                });

            Assert.True(RealCurveCoverageStore.TryGet(part, current, out _));
            Assert.False(RealCurveCoverageStore.TryGet(part, stale, out _));
            Assert.Equal(1, RealCurveCoverageStore.Count(part));
        }

        [Fact]
        public void RecordingANewTakeDropsTheSameSlotsOlderTake() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture();
            var before = RenderPhrase.FromPart(project, track, part)[0];
            RealCurveCoverageStore.Record(part, before, new[] {
                Update("ene", before, 0, 20),
            });

            // A phoneme edit changes the curve-free identity of the same phrase slot.
            part.notes.First().phonemeExpressions.First().value = 50;
            foreach (var phoneme in part.phonemes) {
                phoneme.Validate(new ValidateOptions(), project, track, part, phoneme.Parent);
            }
            var after = RenderPhrase.FromPart(project, track, part)[0];
            Assert.Equal(before.position, after.position);
            Assert.Equal(before.end, after.end);
            Assert.NotEqual(before.preEffectHash, after.preEffectHash);

            RealCurveCoverageStore.Record(part, after, new[] {
                Update("ene", after, 0, 20),
            });

            Assert.False(RealCurveCoverageStore.TryGet(part, before, out _));
            Assert.True(RealCurveCoverageStore.TryGet(part, after, out _));
        }

        [Fact]
        public void RecordingALaterTakeInvalidatesAnEarlierTakeWithADifferentEnd() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture();
            var before = RenderPhrase.FromPart(project, track, part)[0];
            int beforeLocalEnd = before.end - part.position;
            RealCurveCoverageStore.Record(part, before, new[] {
                Update("ene", before, 0, beforeLocalEnd - 10),
            });
            Assert.True(RealCurveCoverageStore.TryGet(part, before, out _));

            // A length edit changes End but keeps Position; the new take overwrites the
            // shared span, so the earlier take must no longer claim it is on screen.
            var note1 = part.notes.ElementAt(1);
            note1.duration = 400;
            note1.ExtendedDuration = note1.duration;
            foreach (var phoneme in part.phonemes) {
                phoneme.Validate(new ValidateOptions(), project, track, part, phoneme.Parent);
            }
            var after = RenderPhrase.FromPart(project, track, part)[0];
            Assert.Equal(before.position, after.position);
            Assert.NotEqual(before.end, after.end);
            int afterLocalEnd = after.end - part.position;
            RealCurveCoverageStore.Record(part, after, new[] {
                Update("ene", after, 0, afterLocalEnd - 10),
            });

            Assert.False(RealCurveCoverageStore.TryGet(part, before, out _));
            Assert.True(RealCurveCoverageStore.TryGet(part, after, out _));
        }

        [Fact]
        public void TogglingTheFeatureOffInvalidatesCoverageThatCouldGoStale() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture();
            var phrase = RenderPhrase.FromPart(project, track, part)[0];
            RealCurveCoverageStore.Record(part, phrase, new[] {
                Update("ene", phrase, 0, 20),
            });
            Assert.True(RealCurveCoverageStore.TryGet(part, phrase, out _));

            // Edits published while the feature is off are not recorded, so the old
            // entries must not survive the disabled period.
            Preferences.Default.DiffSingerRetakeStateCache = false;
            Assert.False(RealCurveCoverageStore.TryGet(part, phrase, out _));
            Preferences.Default.DiffSingerRetakeStateCache = true;
            Assert.False(RealCurveCoverageStore.TryGet(part, phrase, out _));
        }

        [Fact]
        public void FeatureFlagRestoresTheOldAlwaysRefreshBehaviour() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture();
            var phrase = RenderPhrase.FromPart(project, track, part)[0];
            Preferences.Default.DiffSingerRetakeStateCache = false;

            RealCurveCoverageStore.Record(part, phrase, new[] {
                Update("ene", phrase, 10, 20),
            });

            Assert.False(RealCurveCoverageStore.TryGet(part, phrase, out _));
        }

        static RealCurveUpdate Update(string abbr, RenderPhrase phrase, int startTick, int endTick) {
            return new RealCurveUpdate(
                abbr,
                phrase.hash,
                startTick,
                endTick,
                new[] { startTick, endTick },
                new[] { -1, 500 });
        }
    }
}
