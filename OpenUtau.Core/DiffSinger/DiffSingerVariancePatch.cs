using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenUtau.Core.DiffSinger {
    internal sealed class VariancePatchState {
        public readonly float[] pitch;
        public readonly float[]? speakerEmbed;
        /// <summary>
        /// True when the speaker embedding was reloaded from the float16 sidecar. A
        /// comparison against a fresh float32 embedding then quantizes it the same way,
        /// so the format's rounding cannot look like a speaker edit on every frame.
        /// </summary>
        public readonly bool SpeakerEmbedQuantized;
        public readonly VarianceResult result;
        /// <summary>The take whose audio backs this state, i.e. <see cref="RenderPhrase.hash"/>; 0 when unknown.</summary>
        public readonly ulong TakeHash;
        /// <summary>The phrase occurrence this state belongs to.</summary>
        public readonly int PhrasePosition;
        public readonly ulong PreEffectHash;

        public VariancePatchState(
                float[] pitch, float[]? speakerEmbed, VarianceResult result,
                bool quantizedSpeakerEmbed = false,
                ulong takeHash = 0, int phrasePosition = 0, ulong preEffectHash = 0) {
            this.pitch = pitch.ToArray();
            this.speakerEmbed = speakerEmbed?.ToArray();
            this.result = DiffSingerVariancePatch.CloneResult(result);
            SpeakerEmbedQuantized = quantizedSpeakerEmbed;
            TakeHash = takeHash;
            PhrasePosition = phrasePosition;
            PreEffectHash = preEffectHash;
        }
    }

    internal sealed class VariancePatchStateCache {
        readonly int capacity;
        /// <summary>
        /// The cache is written by the render thread after the audio commit and read/updated
        /// by the real-curve scheduler, so every access is synchronized.
        /// </summary>
        readonly object gate = new();
        readonly Dictionary<ulong, LinkedListNode<(ulong key, VariancePatchState state)>> entries = new();
        readonly LinkedList<(ulong key, VariancePatchState state)> recency = new();

        internal VariancePatchStateCache(int capacity) {
            if (capacity <= 0) {
                throw new ArgumentOutOfRangeException(nameof(capacity));
            }
            this.capacity = capacity;
        }

        internal int Count {
            get {
                lock (gate) {
                    return entries.Count;
                }
            }
        }

        internal bool Contains(ulong key) {
            lock (gate) {
                return entries.ContainsKey(key);
            }
        }

        internal bool TryGetValue(ulong key, out VariancePatchState state) {
            lock (gate) {
                if (!entries.TryGetValue(key, out var node)) {
                    state = null!;
                    return false;
                }
                recency.Remove(node);
                recency.AddFirst(node);
                state = node.Value.state;
                return true;
            }
        }

        internal void Set(ulong key, VariancePatchState state) {
            lock (gate) {
                if (entries.TryGetValue(key, out var existing)) {
                    existing.Value = (key, state);
                    recency.Remove(existing);
                    recency.AddFirst(existing);
                    return;
                }
                var node = recency.AddFirst((key, state));
                entries.Add(key, node);
                if (entries.Count <= capacity) {
                    return;
                }
                var oldest = recency.Last!;
                recency.RemoveLast();
                entries.Remove(oldest.Value.key);
            }
        }

        internal void Remove(ulong key) {
            lock (gate) {
                RemoveLocked(key);
            }
        }

        void RemoveLocked(ulong key) {
            if (entries.TryGetValue(key, out var node)) {
                entries.Remove(key);
                recency.Remove(node);
            }
        }

        /// <summary>
        /// Drops the states of one phrase occurrence. With <paramref name="keepTakeHash"/>
        /// the states of that take are kept; null drops every take of the occurrence.
        /// Keys contain sampling settings, so an occurrence can own several states.
        /// </summary>
        internal void RemoveForOccurrence(int phrasePosition, ulong preEffectHash, ulong? keepTakeHash) {
            lock (gate) {
                var stale = entries.Values
                    .Where(node => node.Value.state.PhrasePosition == phrasePosition
                        && node.Value.state.PreEffectHash == preEffectHash
                        && (!keepTakeHash.HasValue || node.Value.state.TakeHash != keepTakeHash.Value))
                    .Select(node => node.Value.key)
                    .ToArray();
                foreach (var key in stale) {
                    RemoveLocked(key);
                }
            }
        }
    }

    internal static class DiffSingerVariancePatch {
        public static ulong BuildStateKey(ulong baseHash, int phrasePosition, int phraseEnd) {
            unchecked {
                ulong hash = baseHash;
                hash = (hash ^ (uint)phrasePosition) * 1099511628211UL;
                hash = (hash ^ (uint)phraseEnd) * 1099511628211UL;
                return hash;
            }
        }

        /// <summary>Rounds to float16 precision, the sidecar's speaker embedding format.</summary>
        internal static float[] QuantizeFloat16(IReadOnlyList<float> values) {
            var result = new float[values.Count];
            for (int i = 0; i < values.Count; i++) {
                result[i] = (float)(Half)values[i];
            }
            return result;
        }

        internal static bool[] BuildChangedFrameMask(
            IReadOnlyList<float> previous,
            IReadOnlyList<float> current,
            float epsilon) {
            int length = Math.Max(previous.Count, current.Count);
            var mask = new bool[length];
            for (int i = 0; i < length; i++) {
                mask[i] = i >= previous.Count || i >= current.Count ||
                    Math.Abs(previous[i] - current[i]) > epsilon;
            }
            return mask;
        }

        internal static bool[] BuildChangedFrameMask(
            IReadOnlyList<float> previous,
            IReadOnlyList<float> current,
            int frameCount,
            float epsilon) {
            if (frameCount <= 0) {
                return Array.Empty<bool>();
            }
            if (previous.Count != current.Count || previous.Count % frameCount != 0) {
                return Enumerable.Repeat(true, frameCount).ToArray();
            }
            int valuesPerFrame = previous.Count / frameCount;
            var mask = new bool[frameCount];
            for (int frame = 0; frame < frameCount; frame++) {
                int offset = frame * valuesPerFrame;
                for (int i = 0; i < valuesPerFrame; i++) {
                    if (Math.Abs(previous[offset + i] - current[offset + i]) > epsilon) {
                        mask[frame] = true;
                        break;
                    }
                }
            }
            return mask;
        }

        internal static bool[] ExpandToChannels(
            IReadOnlyList<bool> frameMask,
            int channelCount) {
            if (channelCount < 0) {
                throw new ArgumentOutOfRangeException(nameof(channelCount));
            }
            var mask = new bool[frameMask.Count * channelCount];
            for (int frame = 0; frame < frameMask.Count; frame++) {
                if (!frameMask[frame]) continue;
                for (int channel = 0; channel < channelCount; channel++) {
                    mask[frame * channelCount + channel] = true;
                }
            }
            return mask;
        }

        internal static VarianceResult HardCompose(
            VarianceResult previous,
            VarianceResult predicted,
            IReadOnlyList<bool> retakeMask,
            int channelCount) {
            if (!IsCompatible(previous, predicted) ||
                retakeMask.Count != previous.totalFrames * channelCount) {
                return CloneResult(predicted);
            }
            int channel = 0;
            var energy = ComposeEnabledChannel(previous.energy, predicted.energy, retakeMask, previous.totalFrames, ref channel, channelCount);
            var breathiness = ComposeEnabledChannel(previous.breathiness, predicted.breathiness, retakeMask, previous.totalFrames, ref channel, channelCount);
            var voicing = ComposeEnabledChannel(previous.voicing, predicted.voicing, retakeMask, previous.totalFrames, ref channel, channelCount);
            var tension = ComposeEnabledChannel(previous.tension, predicted.tension, retakeMask, previous.totalFrames, ref channel, channelCount);
            return new VarianceResult {
                energy = energy,
                breathiness = breathiness,
                voicing = voicing,
                tension = tension,
                frameMs = predicted.frameMs,
                headFrames = predicted.headFrames,
                tailFrames = predicted.tailFrames,
                totalFrames = predicted.totalFrames,
            };
        }

        static float[]? ComposeEnabledChannel(
            float[]? previous,
            float[]? predicted,
            IReadOnlyList<bool> mask,
            int frameCount,
            ref int channel,
            int channelCount) {
            if (previous == null && predicted == null) {
                return null;
            }
            int currentChannel = channel++;
            return ComposeChannel(previous, predicted, mask, frameCount, currentChannel, channelCount);
        }

        static float[]? ComposeChannel(
            float[]? previous,
            float[]? predicted,
            IReadOnlyList<bool> mask,
            int frameCount,
            int channel,
            int channelCount) {
            if (previous == null || predicted == null) {
                return predicted?.ToArray();
            }
            if (previous.Length != frameCount || predicted.Length != frameCount) {
                return predicted.ToArray();
            }
            var result = previous.ToArray();
            for (int frame = 0; frame < frameCount; frame++) {
                if (mask[frame * channelCount + channel]) {
                    result[frame] = predicted[frame];
                }
            }
            return result;
        }

        internal static bool IsMetadataCompatible(VarianceResult previous, VarianceResult current) {
            return previous.totalFrames == current.totalFrames &&
                previous.headFrames == current.headFrames &&
                previous.tailFrames == current.tailFrames &&
                Math.Abs(previous.frameMs - current.frameMs) < 1e-4f;
        }

        internal static bool IsChannelLayoutCompatible(
            VarianceResult result,
            int totalFrames,
            bool predictEnergy,
            bool predictBreathiness,
            bool predictVoicing,
            bool predictTension) {
            return ChannelMatches(result.energy, predictEnergy, totalFrames) &&
                ChannelMatches(result.breathiness, predictBreathiness, totalFrames) &&
                ChannelMatches(result.voicing, predictVoicing, totalFrames) &&
                ChannelMatches(result.tension, predictTension, totalFrames);
        }

        internal static bool IsCompatible(VarianceResult previous, VarianceResult current) {
            return IsMetadataCompatible(previous, current) &&
                SameLength(previous.energy, current.energy) &&
                SameLength(previous.breathiness, current.breathiness) &&
                SameLength(previous.voicing, current.voicing) &&
                SameLength(previous.tension, current.tension);
        }

        static bool ChannelMatches(float[]? values, bool enabled, int totalFrames) {
            return enabled ? values?.Length == totalFrames : values == null;
        }

        static bool SameLength(float[]? a, float[]? b) {
            return (a == null) == (b == null) && (a == null || a.Length == b!.Length);
        }

        internal static VarianceResult CloneResult(VarianceResult result) {
            return new VarianceResult {
                energy = result.energy?.ToArray(),
                breathiness = result.breathiness?.ToArray(),
                voicing = result.voicing?.ToArray(),
                tension = result.tension?.ToArray(),
                frameMs = result.frameMs,
                headFrames = result.headFrames,
                tailFrames = result.tailFrames,
                totalFrames = result.totalFrames,
            };
        }
    }
}
