using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Render {
    /// <summary>
    /// Remembers which take's real curves were last published for each phrase
    /// occurrence of a part. A render pass that is served from the wav cache then skips
    /// the variance prediction that would only recompute the same values, and a curve
    /// edit refreshes just the phrases whose <see cref="RenderPhrase.hash"/> changed.
    ///
    /// The store is deliberately in-memory and per part: the real curves are display
    /// state derived from the audio, so a reloaded project starts without them and
    /// recomputes once. Entries are keyed by the curve-free identity of the occurrence
    /// (<see cref="RenderPhrase.preEffectHash"/>, position, end) plus the take hash, so a
    /// pitch or curve edit misses the entry and refreshes the phrase.
    /// </summary>
    internal static class RealCurveCoverageStore {
        /// <summary>Enough for many times the phrase count of the longest song; older entries are evicted first.</summary>
        const int MaxEntriesPerPart = 4096;

        readonly struct OccurrenceKey : IEquatable<OccurrenceKey> {
            public readonly int Position;
            public readonly int End;
            public readonly ulong PreEffectHash;

            public OccurrenceKey(RenderPhrase phrase) {
                Position = phrase.position;
                End = phrase.end;
                PreEffectHash = phrase.preEffectHash;
            }

            public bool Equals(OccurrenceKey other) =>
                Position == other.Position && End == other.End && PreEffectHash == other.PreEffectHash;

            public override bool Equals(object? obj) => obj is OccurrenceKey other && Equals(other);

            public override int GetHashCode() => HashCode.Combine(Position, End, PreEffectHash);
        }

        sealed class Entry {
            public ulong TakeHash;
            public (int start, int end)[] Ranges = Array.Empty<(int, int)>();
            public long LastUsed;
        }

        static readonly object gate = new();
        static readonly ConditionalWeakTable<UVoicePart, Dictionary<OccurrenceKey, Entry>> parts = new();
        static long accessSequence;
        static long skippedCount;
        static long recordedCount;

        internal static long SkippedCount => Interlocked.Read(ref skippedCount);
        internal static long RecordedCount => Interlocked.Read(ref recordedCount);

        internal static void ResetStatistics() {
            Interlocked.Exchange(ref skippedCount, 0);
            Interlocked.Exchange(ref recordedCount, 0);
        }

        /// <summary>For tests: drops every part's coverage.</summary>
        internal static void Clear() {
            lock (gate) {
                parts.Clear();
                accessSequence = 0;
            }
        }

        /// <summary>
        /// True when the real curves of exactly this take were already published.
        /// <paramref name="ranges"/> are the tick spans those curves cover, needed by the
        /// full pass so it does not trim them away as ghosts.
        /// </summary>
        public static bool TryGet(UVoicePart part, RenderPhrase phrase, out (int start, int end)[] ranges) {
            ranges = Array.Empty<(int, int)>();
            if (!Preferences.Default.DiffSingerRetakeStateCache) {
                return false;
            }
            lock (gate) {
                if (!parts.TryGetValue(part, out var entries) ||
                    !entries.TryGetValue(new OccurrenceKey(phrase), out var entry) ||
                    entry.TakeHash != phrase.hash) {
                    return false;
                }
                entry.LastUsed = ++accessSequence;
                ranges = entry.Ranges;
                Interlocked.Increment(ref skippedCount);
                return true;
            }
        }

        /// <summary>
        /// Records the curves published for this take. Only called with the updates the
        /// renderer actually produced, so an entry always means "the curves for this
        /// take are on screen".
        /// </summary>
        public static void Record(UVoicePart part, RenderPhrase phrase, IReadOnlyList<RealCurveUpdate> updates) {
            if (!Preferences.Default.DiffSingerRetakeStateCache) {
                return;
            }
            var ranges = updates
                .Where(update => update.IsValid)
                .Select(update => (update.startTick, update.endTick))
                .ToList();
            if (ranges.Count == 0) {
                return;
            }
            var merged = RealCurveUpdater.MergeRanges(ranges);
            lock (gate) {
                var entries = parts.GetOrCreateValue(part);
                entries[new OccurrenceKey(phrase)] = new Entry {
                    TakeHash = phrase.hash,
                    Ranges = merged.ToArray(),
                    LastUsed = ++accessSequence,
                };
                if (entries.Count > MaxEntriesPerPart) {
                    var stale = entries
                        .OrderBy(pair => pair.Value.LastUsed)
                        .Take(entries.Count - MaxEntriesPerPart)
                        .Select(pair => pair.Key)
                        .ToArray();
                    foreach (var key in stale) {
                        entries.Remove(key);
                    }
                }
                Interlocked.Increment(ref recordedCount);
            }
        }

        /// <summary>
        /// Drops a part's coverage because its real curve points were trimmed: the points
        /// now on screen no longer cover whole occurrences, so every phrase must recompute
        /// on the next pass instead of assuming its range is still complete.
        /// </summary>
        public static void Invalidate(UVoicePart part) {
            lock (gate) {
                parts.Remove(part);
            }
        }

        /// <summary>Drops one occurrence: its cached audio was deleted, so the curves must be recomputed.</summary>
        public static void InvalidateOccurrence(UVoicePart part, int phrasePosition, ulong preEffectHash) {
            lock (gate) {
                if (!parts.TryGetValue(part, out var entries)) {
                    return;
                }
                var stale = entries.Keys
                    .Where(key => key.Position == phrasePosition && key.PreEffectHash == preEffectHash)
                    .ToArray();
                foreach (var key in stale) {
                    entries.Remove(key);
                }
            }
        }

        /// <summary>For tests: the number of covered occurrences of a part.</summary>
        internal static int Count(UVoicePart part) {
            lock (gate) {
                return parts.TryGetValue(part, out var entries) ? entries.Count : 0;
            }
        }
    }
}
