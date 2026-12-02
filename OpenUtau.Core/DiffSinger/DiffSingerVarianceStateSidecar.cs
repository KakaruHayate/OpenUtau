using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using OpenUtau.Core.Render;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.DiffSinger {
    /// <summary>
    /// The variance retake state of one take, ready to be written to the sidecar after the
    /// audio it belongs to has been committed to its wav.
    /// </summary>
    internal readonly struct VarianceRetakeSnapshot {
        public readonly ulong Key;
        public readonly ulong TakeHash;
        public readonly VariancePatchState State;
        /// <summary>Occurrence identity, stored in the manifest so deleting the wav can delete the state.</summary>
        public readonly int PhrasePosition;
        public readonly ulong PreEffectHash;
        /// <summary>When false the state is only published in memory (local retaking is off).</summary>
        public readonly bool PersistToDisk;

        public VarianceRetakeSnapshot(
                ulong key, ulong takeHash, VariancePatchState state,
                int phrasePosition, ulong preEffectHash, bool persistToDisk = false) {
            Key = key;
            TakeHash = takeHash;
            State = state;
            PhrasePosition = phrasePosition;
            PreEffectHash = preEffectHash;
            PersistToDisk = persistToDisk;
        }
    }

    /// <summary>
    /// Disk layer of the DiffSinger variance retake state. A local pitch retake needs the
    /// previous take's pitch, speaker embedding and variance prediction; the in-memory LRU
    /// cannot survive a restart or cover a whole song, so each structural phrase identity
    /// owns a small versioned manifest under <c>Cache/ds-state</c>.
    ///
    /// The structural key deliberately contains no pitch or editable curve (it is the
    /// variance patch state key), so an edit keeps the file and adds a take entry. Every
    /// entry carries the take hash of the audio it belongs to; a caller that needs the
    /// reference of an audible take asks for that hash explicitly, and a caller that only
    /// wants the most recent take gets the manifest's newest entry.
    /// </summary>
    internal static class DiffSingerVarianceStateSidecar {
        internal const string DirectoryName = "ds-state";
        const int FormatVersion = 1;
        /// <summary>Older takes are dropped; the newest is the reference for the next edit.</summary>
        const int MaxTakesPerPhrase = 4;
        const long MaxTotalBytes = 512L * 1024 * 1024;
        static readonly TimeSpan MaxAge = TimeSpan.FromDays(60);
        static readonly byte[] Magic = Encoding.ASCII.GetBytes("DSRT");

        static readonly object gate = new();
        static string? rootOverride;
        static bool swept;

        /// <summary>For tests: writes to a private directory instead of the app cache.</summary>
        internal static void SetRootForTests(string? root) {
            lock (gate) {
                rootOverride = root;
                swept = root == null;
            }
        }

        internal static string RootDirectory =>
            Path.Combine(rootOverride ?? PathManager.Inst.CachePath, DirectoryName);

        internal static string PathFor(ulong structuralKey) =>
            Path.Combine(RootDirectory, $"{structuralKey:x16}.bin");

        /// <summary>
        /// Loads the state of <paramref name="preferredTakeHash"/> when the manifest has it
        /// (the take the user last heard), or the newest take whose own wav is on disk when
        /// no marker exists yet. Returns false for a missing, corrupt, mismatched or
        /// older-format file; such a file is discarded so the next save starts clean.
        /// </summary>
        public static bool TryLoad(
                ulong structuralKey, ulong modelHash, int expectedTotalFrames, ulong? preferredTakeHash,
                Func<ulong, bool>? takeHasAudio,
                out ulong takeHash, out VariancePatchState state) {
            takeHash = 0;
            state = null!;
            if (!Preferences.Default.DiffSingerRetakeStateCache) {
                return false;
            }
            lock (gate) {
                var path = PathFor(structuralKey);
                if (!File.Exists(path)) {
                    return false;
                }
                try {
                    var manifest = ReadManifest(path, modelHash, expectedTotalFrames);
                    // The reference must be the take the user heard. With no marker (a fresh
                    // process before its first render pass) only a take whose own wav is on
                    // disk can be the audible one; picking any other would patch against a
                    // take the user has not heard.
                    var entry = preferredTakeHash.HasValue
                        ? manifest.Entries
                            .Where(candidate => candidate.TakeHash == preferredTakeHash.Value)
                            .OrderByDescending(candidate => candidate.LastUsed)
                            .FirstOrDefault()
                        : manifest.Entries
                            .OrderByDescending(candidate => candidate.LastUsed)
                            .FirstOrDefault(candidate => takeHasAudio == null || takeHasAudio(candidate.TakeHash));
                    if (entry == null) {
                        return false;
                    }
                    takeHash = entry.TakeHash;
                    state = entry.State;
                    return true;
                } catch (Exception e) {
                    Log.Debug(e, "Discarding unreadable DiffSinger variance retake state {Path}.", path);
                    TryDelete(path);
                    return false;
                }
            }
        }

        /// <summary>
        /// Adds or refreshes one take in the structural phrase's manifest. The write is
        /// atomic (temp file then rename) and a failure only loses the disk layer.
        /// </summary>
        public static void Save(ulong structuralKey, ulong modelHash, VarianceRetakeSnapshot snapshot) {
            if (!Preferences.Default.DiffSingerRetakeStateCache || snapshot.State == null) {
                return;
            }
            lock (gate) {
                try {
                    EnsureSwept();
                    Directory.CreateDirectory(RootDirectory);
                    var path = PathFor(structuralKey);
                    var entries = new List<ManifestEntry>();
                    if (File.Exists(path)) {
                        try {
                            entries.AddRange(ReadManifest(
                                path, modelHash, snapshot.State.result.totalFrames).Entries);
                        } catch (Exception e) {
                            Log.Debug(e, "Replacing unreadable DiffSinger variance retake state {Path}.", path);
                        }
                    }
                    entries.RemoveAll(entry => entry.TakeHash == snapshot.TakeHash);
                    // Wall clock alone can collide between two quick saves; keep the
                    // manifest's newest-first order strict by bumping past the newest entry.
                    long lastUsed = entries.Count == 0
                        ? DateTime.UtcNow.Ticks
                        : Math.Max(DateTime.UtcNow.Ticks, entries.Max(entry => entry.LastUsed) + 1);
                    entries.Add(new ManifestEntry {
                        TakeHash = snapshot.TakeHash,
                        LastUsed = lastUsed,
                        State = snapshot.State,
                    });
                    entries = entries
                        .OrderByDescending(entry => entry.LastUsed)
                        .Take(MaxTakesPerPhrase)
                        .ToList();
                    WriteManifest(path, snapshot.PhrasePosition, snapshot.PreEffectHash, modelHash, entries);
                } catch (Exception e) {
                    Log.Debug(e, "Failed to save DiffSinger variance retake state {Key:x16}.", structuralKey);
                }
            }
        }

        /// <summary>
        /// Deletes the manifests of one phrase occurrence, used when its cached audio is
        /// deleted: a state behind audio the user asked to recompute must not be reused.
        /// </summary>
        public static void DeleteOccurrence(int phrasePosition, ulong preEffectHash) {
            lock (gate) {
                foreach (var path in EnumerateManifests()) {
                    bool matches;
                    try {
                        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var reader = new BinaryReader(stream);
                        matches = ReadHeader(reader, out _, out int storedPosition, out ulong storedPreEffectHash) &&
                            storedPosition == phrasePosition && storedPreEffectHash == preEffectHash;
                    } catch (Exception e) {
                        Log.Debug(e, "Failed to inspect DiffSinger retake state {Path}.", path);
                        continue;
                    }
                    // Delete only after the stream is closed: Windows refuses to remove a
                    // file another handle still has open.
                    if (matches) {
                        TryDelete(path);
                    }
                }
            }
        }

        static IEnumerable<string> EnumerateManifests() {
            if (!Directory.Exists(RootDirectory)) {
                return Array.Empty<string>();
            }
            try {
                return Directory.EnumerateFiles(RootDirectory, "*.bin").ToArray();
            } catch {
                return Array.Empty<string>();
            }
        }

        sealed class ManifestEntry {
            public ulong TakeHash;
            public long LastUsed;
            public VariancePatchState State = null!;
        }

        sealed class Manifest {
            public List<ManifestEntry> Entries = new();
        }

        static bool ReadHeader(
                BinaryReader reader, out ulong modelHash, out int phrasePosition, out ulong preEffectHash) {
            modelHash = 0;
            phrasePosition = 0;
            preEffectHash = 0;
            var magic = reader.ReadBytes(Magic.Length);
            if (magic.Length != Magic.Length || !magic.SequenceEqual(Magic)) {
                throw new InvalidDataException("Unexpected sidecar header.");
            }
            int version = reader.ReadUInt16();
            if (version != FormatVersion) {
                throw new InvalidDataException($"Unsupported sidecar version {version}.");
            }
            modelHash = reader.ReadUInt64();
            phrasePosition = reader.ReadInt32();
            preEffectHash = reader.ReadUInt64();
            return true;
        }

        static Manifest ReadManifest(string path, ulong modelHash, int expectedTotalFrames) {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);
            ReadHeader(reader, out ulong storedModelHash, out int storedPosition, out ulong storedPreEffectHash);
            if (storedModelHash != modelHash) {
                throw new InvalidDataException("Sidecar belongs to another variance model.");
            }
            float frameMs = reader.ReadSingle();
            int headFrames = reader.ReadInt32();
            int tailFrames = reader.ReadInt32();
            int totalFrames = reader.ReadInt32();
            // The frame count is a hard bound on every allocation below: a corrupt header
            // must be rejected before it can make the reader allocate gigabytes.
            if (totalFrames != expectedTotalFrames || totalFrames <= 0 ||
                headFrames < 0 || headFrames > totalFrames || tailFrames < 0 || tailFrames > totalFrames) {
                throw new InvalidDataException("Invalid sidecar frame metadata.");
            }
            int speakerLength = reader.ReadInt32();
            if (speakerLength < -1 || speakerLength > totalFrames * 4096) {
                throw new InvalidDataException("Invalid sidecar speaker layout.");
            }
            int takeCount = reader.ReadUInt16();
            if (takeCount > MaxTakesPerPhrase) {
                throw new InvalidDataException("Invalid sidecar take count.");
            }
            var manifest = new Manifest();
            for (int i = 0; i < takeCount; i++) {
                EnsureRemaining(reader, 8 + 8 + 2, "take header");
                var entry = new ManifestEntry {
                    TakeHash = reader.ReadUInt64(),
                    LastUsed = reader.ReadInt64(),
                };
                int channelBits = reader.ReadUInt16();
                // A truncated manifest must fail before the arrays below are allocated, or
                // a corrupt width would cause a large allocation for a file that is short.
                EnsureRemaining(reader, (long)totalFrames * sizeof(float), "pitch");
                var pitch = new float[totalFrames];
                for (int frame = 0; frame < totalFrames; frame++) {
                    pitch[frame] = reader.ReadSingle();
                }
                float[]? speakerEmbed = null;
                if (speakerLength >= 0) {
                    EnsureRemaining(reader, (long)speakerLength * sizeof(ushort), "speaker embedding");
                    speakerEmbed = new float[speakerLength];
                    for (int value = 0; value < speakerLength; value++) {
                        speakerEmbed[value] = Float16BitsToFloat(reader.ReadUInt16());
                    }
                }
                var result = new VarianceResult {
                    frameMs = frameMs,
                    headFrames = headFrames,
                    tailFrames = tailFrames,
                    totalFrames = totalFrames,
                };
                result.energy = ReadChannel(reader, channelBits, 0, totalFrames);
                result.breathiness = ReadChannel(reader, channelBits, 1, totalFrames);
                result.voicing = ReadChannel(reader, channelBits, 2, totalFrames);
                result.tension = ReadChannel(reader, channelBits, 3, totalFrames);
                entry.State = new VariancePatchState(
                    pitch, speakerEmbed, result, quantizedSpeakerEmbed: speakerLength >= 0,
                    takeHash: entry.TakeHash, phrasePosition: storedPosition, preEffectHash: storedPreEffectHash);
                manifest.Entries.Add(entry);
            }
            return manifest;
        }

        /// <summary>
        /// The predictor outputs are stored losslessly: the real curves and the acoustic
        /// conditions are compared against them, so float16 rounding would look like an
        /// edit on every frame. Only the pitch (compared with an epsilon) and the speaker
        /// embedding (compared quantized) are stored more compactly.
        /// </summary>
        static float[]? ReadChannel(BinaryReader reader, int channelBits, int channel, int totalFrames) {
            if ((channelBits & (1 << channel)) == 0) {
                return null;
            }
            EnsureRemaining(reader, (long)totalFrames * sizeof(float), "variance channel");
            var values = new float[totalFrames];
            for (int frame = 0; frame < totalFrames; frame++) {
                values[frame] = reader.ReadSingle();
            }
            return values;
        }

        /// <summary>
        /// Rejects a truncated manifest before an array is sized from its header. The frame
        /// and width bounds alone still allow a large allocation from a file that cannot
        /// contain the payload.
        /// </summary>
        static void EnsureRemaining(BinaryReader reader, long bytes, string what) {
            long remaining = reader.BaseStream.Length - reader.BaseStream.Position;
            if (bytes < 0 || bytes > remaining) {
                throw new InvalidDataException($"Truncated sidecar ({what}).");
            }
        }

        static void WriteManifest(
                string path, int phrasePosition, ulong preEffectHash, ulong modelHash, List<ManifestEntry> entries) {
            var totalFrames = entries[0].State.result.totalFrames;
            var frameMs = entries[0].State.result.frameMs;
            var headFrames = entries[0].State.result.headFrames;
            var tailFrames = entries[0].State.result.tailFrames;
            var temp = path + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None)) {
                using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
                writer.Write(Magic);
                writer.Write((ushort)FormatVersion);
                writer.Write(modelHash);
                writer.Write(phrasePosition);
                writer.Write(preEffectHash);
                writer.Write(frameMs);
                writer.Write(headFrames);
                writer.Write(tailFrames);
                writer.Write(totalFrames);
                var speakerLength = entries[0].State.speakerEmbed?.Length ?? -1;
                writer.Write(speakerLength);
                writer.Write((ushort)entries.Count);
                foreach (var entry in entries) {
                    writer.Write(entry.TakeHash);
                    writer.Write(entry.LastUsed);
                    var result = entry.State.result;
                    int channelBits = 0;
                    channelBits |= result.energy != null ? 1 : 0;
                    channelBits |= result.breathiness != null ? 2 : 0;
                    channelBits |= result.voicing != null ? 4 : 0;
                    channelBits |= result.tension != null ? 8 : 0;
                    writer.Write((ushort)channelBits);
                    var pitch = entry.State.pitch;
                    for (int frame = 0; frame < totalFrames; frame++) {
                        writer.Write(frame < pitch.Length ? pitch[frame] : 0f);
                    }
                    if (speakerLength >= 0) {
                        var speakerEmbed = entry.State.speakerEmbed ?? Array.Empty<float>();
                        for (int value = 0; value < speakerLength; value++) {
                            writer.Write(FloatToFloat16Bits(value < speakerEmbed.Length ? speakerEmbed[value] : 0f));
                        }
                    }
                    WriteChannel(writer, result.energy, totalFrames);
                    WriteChannel(writer, result.breathiness, totalFrames);
                    WriteChannel(writer, result.voicing, totalFrames);
                    WriteChannel(writer, result.tension, totalFrames);
                }
            }
            File.Move(temp, path, overwrite: true);
        }

        static void WriteChannel(BinaryWriter writer, float[]? values, int totalFrames) {
            if (values == null) {
                return;
            }
            for (int frame = 0; frame < totalFrames; frame++) {
                writer.Write(frame < values.Length ? values[frame] : 0f);
            }
        }

        internal static ushort FloatToFloat16Bits(float value) => BitConverter.HalfToUInt16Bits((Half)value);

        internal static float Float16BitsToFloat(ushort bits) => (float)BitConverter.UInt16BitsToHalf(bits);

        static void TryDelete(string path) {
            try {
                if (File.Exists(path)) {
                    File.Delete(path);
                }
            } catch (Exception e) {
                Log.Debug(e, "Failed to delete DiffSinger retake state {Path}.", path);
            }
        }

        /// <summary>
        /// Bounds the disk layer: states of deleted projects and old takes go first, and a
        /// total size cap evicts the least recently written manifests. Only runs once per
        /// process, so it never sits in a render's hot path.
        /// </summary>
        static void EnsureSwept() {
            if (swept || rootOverride != null) {
                return;
            }
            swept = true;
            try {
                if (!Directory.Exists(RootDirectory)) {
                    return;
                }
                var files = new DirectoryInfo(RootDirectory)
                    .EnumerateFiles("*.bin")
                    .OrderBy(file => file.LastWriteTimeUtc)
                    .ToList();
                var cutoff = DateTime.UtcNow - MaxAge;
                long total = files.Sum(file => file.Length);
                // Oldest first: the size cap must keep the newest manifests (the live
                // references) and free the space from the stale ones.
                foreach (var file in files) {
                    if (file.LastWriteTimeUtc < cutoff || total > MaxTotalBytes) {
                        total -= file.Length;
                        TryDelete(file.FullName);
                    }
                }
            } catch (Exception e) {
                Log.Debug(e, "Failed to sweep DiffSinger retake state cache.");
            }
        }
    }
}
