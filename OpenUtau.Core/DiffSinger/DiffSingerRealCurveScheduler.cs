using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.DiffSinger {
    internal static class DiffSingerRealCurveScheduler {
        // Coalesce drag-generated curve commands without adding pointer-level preview logic.
        const int DebounceMs = 200;
        static readonly object lockObj = new object();
        static readonly Dictionary<UVoicePart, CancellationTokenSource> pending = new Dictionary<UVoicePart, CancellationTokenSource>();

        public static void TrySchedule(UProject project, UVoicePart part, UCommand command) {
            if (command is not ExpCommand expCommand ||
                !IsCurveEditCommand(command) ||
                string.IsNullOrEmpty(expCommand.Key) ||
                expCommand.Part != part ||
                !CanRefresh(project, part, expCommand.Key)) {
                return;
            }
            Schedule(project, part);
        }

        static bool IsCurveEditCommand(UCommand command) {
            return command is SetCurveCommand ||
                command is MergedSetCurveCommand ||
                command is PasteCurveCommand ||
                command is ClearCurveCommand;
        }

        static bool CanRefresh(UProject project, UVoicePart part, string abbr) {
            if (!DiffSingerRenderer.ShouldRefreshRealCurvesOnCurveEdit(abbr) ||
                !project.parts.Contains(part) ||
                part.trackNo < 0 ||
                part.trackNo >= project.tracks.Count) {
                return false;
            }
            return project.tracks[part.trackNo].RendererSettings.Renderer is DiffSingerRenderer;
        }

        static void Schedule(UProject project, UVoicePart part) {
            var cancellation = new CancellationTokenSource();
            lock (lockObj) {
                if (pending.TryGetValue(part, out var previous)) {
                    previous.Cancel();
                }
                pending[part] = cancellation;
            }
            _ = Task.Run(() => RefreshAsync(project, part, cancellation));
        }

        static async Task RefreshAsync(UProject project, UVoicePart part, CancellationTokenSource cancellation) {
            try {
                await Task.Delay(DebounceMs, cancellation.Token);
                var published = LoadPartUpdates(project, part, cancellation.Token);
                var updates = published.SelectMany(entry => entry.updates).ToList();
                if (updates.Count > 0 && !cancellation.IsCancellationRequested) {
                    DocManager.Inst.ExecuteCmd(new RealCurvesUpdatedNotification(part, updates));
                    // Record only once the batch was published: a cancelled or failed batch
                    // leaves the coverage untouched so the next refresh does not skip it.
                    foreach (var (phrase, phraseUpdates) in published) {
                        RealCurveCoverageStore.Record(part, phrase, phraseUpdates);
                    }
                }
            } catch (OperationCanceledException) {
            } catch (Exception e) {
                Log.Debug(e, "Failed to refresh DiffSinger real curves after curve edit.");
            } finally {
                lock (lockObj) {
                    if (pending.TryGetValue(part, out var current) && current == cancellation) {
                        pending.Remove(part);
                    }
                }
                cancellation.Dispose();
            }
        }

        static IReadOnlyList<(RenderPhrase phrase, RealCurveUpdate[] updates)> LoadPartUpdates(
            UProject project,
            UVoicePart part,
            CancellationToken cancellationToken) {
            // The edit queued a phrase rebuild; its hashes are what decide which phrases
            // actually changed. Waiting here keeps the coverage check from matching the
            // previous take of every phrase, which would skip the refresh entirely.
            part.WaitPhraseSource(TimeSpan.FromSeconds(2));
            RenderPhrase[] phrases;
            lock (project) {
                if (!project.parts.Contains(part) ||
                    part.trackNo < 0 ||
                    part.trackNo >= project.tracks.Count ||
                    project.tracks[part.trackNo].RendererSettings.Renderer is not DiffSingerRenderer) {
                    return Array.Empty<(RenderPhrase, RealCurveUpdate[])>();
                }
                phrases = part.renderPhrases.ToArray();
            }
            if (phrases.Length == 0) {
                return Array.Empty<(RenderPhrase, RealCurveUpdate[])>();
            }
            var published = new List<(RenderPhrase phrase, RealCurveUpdate[] updates)>();
            foreach (var phrase in phrases) {
                if (cancellationToken.IsCancellationRequested) {
                    return Array.Empty<(RenderPhrase, RealCurveUpdate[])>();
                }
                // A phrase whose take did not change keeps the curves already on screen;
                // only the phrases the edit actually touched need the variance model.
                if (RealCurveCoverageStore.TryGet(part, phrase, out _)) {
                    continue;
                }
                var phraseUpdates = RealCurveUpdater.LoadPhraseUpdates(part, phrase);
                if (phraseUpdates.Length > 0) {
                    published.Add((phrase, phraseUpdates));
                }
            }
            return published;
        }
        public static void CancelAll() {
            lock (lockObj) {
                foreach (var cts in pending.Values) {
                    cts.Cancel();
                }
                pending.Clear();
            }
        }
    }
}
