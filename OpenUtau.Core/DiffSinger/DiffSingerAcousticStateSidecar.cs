using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.DiffSinger {
    /// <summary>
    /// Disk layer of the DiffSinger acoustic inpainting state. A local retake reuses the
    /// previous take's raw mel (and the condition layout it was rendered with) as
    /// <c>ref_mel</c>/<c>inpaint_mask</c>; the in-memory cache cannot survive a restart,
    /// so each acoustic structural identity owns a versioned manifest under
    /// <c>Cache/ds-acstate</c>.
    ///
    /// The manifest is keyed by the acoustic render identity (model, phrase occurrence,
    /// tokens/durations/languages, frame grid, sampling settings) and holds the takes that
    /// were rendered for it. Each entry names the take hash of its audio, and the caller
    /// asks for the take it last heard when it patches. The mel is stored as float16;
    /// wide per-frame conditions are stored as their per-frame hash, which is all the
    /// changed-frame mask needs.
    /// </summary>
    internal static class DiffSingerAcousticStateSidecar {
        internal const string DirectoryName = "ds-acstate";
        const int FormatVersion = 1;
        const int MaxTakesPerPhrase = 4;
        const long MaxTotalBytes = 512L * 1024 * 1024;
        static readonly TimeSpan MaxAge = TimeSpan.FromDays(60);
        static readonly byte[] Magic = Encoding.ASCII.GetBytes("DSAC");

        static readonly object gate = new();
        static string? rootOverride;
        static bool swept;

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
        /// Loads the state of the take the user last heard. Without a marker (a fresh
        /// process) the newest take whose own wav is on disk stands in; no other take may be
        /// used, or the kept frames would come from audio the user has not heard. Returns
        /// false for a missing, corrupt, mismatched or older-format file; such a file is
        /// discarded.
        /// </summary>
        public static bool TryLoad(
                ulong structuralKey, ulong acousticHash,
                int totalFrames, int bins, float frameMs, IReadOnlyList<AcousticCondition> currentConditions,
                ulong? preferredTakeHash, Func<ulong, bool>? takeHasAudio, out AcousticInpaintState state) {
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
                    var manifest = ReadManifest(path, structuralKey, acousticHash, totalFrames, bins, frameMs, currentConditions);
                    // Reusing the state of a take that is not the one on disk would mix the
                    // wrong audio into the kept frames, so a known audible take must match
                    // exactly.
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
                    state = entry.State;
                    return true;
                } catch (Exception e) {
                    Log.Debug(e, "Discarding unreadable DiffSinger acoustic retake state {Path}.", path);
                    TryDelete(path);
                    return false;
                }
            }
        }

        public static void Save(
                ulong structuralKey, ulong acousticHash, int phrasePosition, ulong preEffectHash,
                ulong takeHash, AcousticInpaintState state) {
            if (!Preferences.Default.DiffSingerRetakeStateCache || state == null) {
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
                            entries.AddRange(ReadManifest(path, structuralKey, acousticHash, state.TotalFrames, state.Bins, state.FrameMs, state.Conditions).Entries);
                        } catch (Exception e) {
                            Log.Debug(e, "Replacing unreadable DiffSinger acoustic retake state {Path}.", path);
                        }
                    }
                    entries.RemoveAll(entry => entry.TakeHash == takeHash);
                    // Wall clock alone can collide between two quick saves; keep the
                    // manifest's newest-first order strict by bumping past the newest entry.
                    long lastUsed = entries.Count == 0
                        ? DateTime.UtcNow.Ticks
                        : Math.Max(DateTime.UtcNow.Ticks, entries.Max(entry => entry.LastUsed) + 1);
                    entries.Add(new ManifestEntry {
                        TakeHash = takeHash,
                        LastUsed = lastUsed,
                        State = state,
                    });
                    entries = entries
                        .OrderByDescending(entry => entry.LastUsed)
                        .Take(MaxTakesPerPhrase)
                        .ToList();
                    WriteManifest(path, phrasePosition, preEffectHash, acousticHash, entries);
                } catch (Exception e) {
                    Log.Debug(e, "Failed to save DiffSinger acoustic retake state {Key:x16}.", structuralKey);
                }
            }
        }

        /// <summary>Deletes the manifests of one phrase occurrence whose cached audio was removed.</summary>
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
                        Log.Debug(e, "Failed to inspect DiffSinger acoustic retake state {Path}.", path);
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
            public AcousticInpaintState State = null!;
        }

        sealed class Manifest {
            public List<ManifestEntry> Entries = new();
        }

        static bool ReadHeader(
                BinaryReader reader, out ulong acousticHash, out int phrasePosition, out ulong preEffectHash) {
            acousticHash = 0;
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
            acousticHash = reader.ReadUInt64();
            phrasePosition = reader.ReadInt32();
            preEffectHash = reader.ReadUInt64();
            return true;
        }

        static Manifest ReadManifest(
                string path, ulong structuralKey, ulong acousticHash, int totalFrames, int bins, float frameMs,
                IReadOnlyList<AcousticCondition> currentConditions) {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);
            ReadHeader(reader, out ulong storedAcousticHash, out int storedPosition, out ulong storedPreEffectHash);
            if (storedAcousticHash != acousticHash) {
                throw new InvalidDataException("Sidecar belongs to another acoustic model.");
            }
            int storedFrames = reader.ReadInt32();
            int storedBins = reader.ReadInt32();
            float storedFrameMs = reader.ReadSingle();
            if (storedFrames != totalFrames || storedBins != bins || Math.Abs(storedFrameMs - frameMs) > 1e-3f) {
                throw new InvalidDataException("Sidecar frame layout does not match the render.");
            }
            int takeCount = reader.ReadUInt16();
            // A corrupt count must be rejected before the mel allocations below; writers
            // never keep more takes than this.
            if (takeCount > MaxTakesPerPhrase) {
                throw new InvalidDataException("Invalid sidecar take count.");
            }
            var manifest = new Manifest();
            for (int i = 0; i < takeCount; i++) {
                EnsureRemaining(reader, 8 + 8, "take header");
                ulong takeHash = reader.ReadUInt64();
                long lastUsed = reader.ReadInt64();
                // Fail a truncated manifest before sizing the mel from its header.
                EnsureRemaining(reader, (long)totalFrames * bins * sizeof(ushort), "mel");
                var mel = new float[totalFrames * bins];
                for (int value = 0; value < mel.Length; value++) {
                    mel[value] = DiffSingerVarianceStateSidecar.Float16BitsToFloat(reader.ReadUInt16());
                }
                int conditionCount = reader.ReadUInt16();
                if (conditionCount != currentConditions.Count) {
                    throw new InvalidDataException("Sidecar condition layout changed.");
                }
                var conditions = new AcousticCondition[conditionCount];
                for (int c = 0; c < conditionCount; c++) {
                    string name = reader.ReadString();
                    int valuesPerFrame = reader.ReadInt32();
                    var current = currentConditions[c];
                    if (!string.Equals(name, current.Name, StringComparison.Ordinal) ||
                        valuesPerFrame != current.ValuesPerFrame) {
                        throw new InvalidDataException("Sidecar condition layout changed.");
                    }
                    int kind = reader.ReadByte();
                    if (kind == 0) {
                        EnsureRemaining(reader, (long)totalFrames * valuesPerFrame * sizeof(float), "condition");
                        var values = new float[totalFrames * valuesPerFrame];
                        for (int value = 0; value < values.Length; value++) {
                            values[value] = reader.ReadSingle();
                        }
                        conditions[c] = new AcousticCondition(name, values, valuesPerFrame);
                    } else {
                        EnsureRemaining(reader, (long)totalFrames * sizeof(ulong), "condition hash");
                        var hashes = new ulong[totalFrames];
                        for (int frame = 0; frame < totalFrames; frame++) {
                            hashes[frame] = reader.ReadUInt64();
                        }
                        conditions[c] = new AcousticCondition(name, Array.Empty<float>(), valuesPerFrame, hashes);
                    }
                }
                manifest.Entries.Add(new ManifestEntry {
                    TakeHash = takeHash,
                    LastUsed = lastUsed,
                    State = new AcousticInpaintState(
                        structuralKey, acousticHash, storedPosition, totalFrames, bins, frameMs,
                        mel, conditions, storedPreEffectHash, takeHash),
                });
            }
            return manifest;
        }

        /// <summary>Rejects a truncated manifest before an array is sized from its header.</summary>
        static void EnsureRemaining(BinaryReader reader, long bytes, string what) {
            long remaining = reader.BaseStream.Length - reader.BaseStream.Position;
            if (bytes < 0 || bytes > remaining) {
                throw new InvalidDataException($"Truncated sidecar ({what}).");
            }
        }

        static void WriteManifest(
                string path, int phrasePosition, ulong preEffectHash, ulong acousticHash,
                List<ManifestEntry> entries) {
            var first = entries[0].State;
            var temp = path + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None)) {
                using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
                writer.Write(Magic);
                writer.Write((ushort)FormatVersion);
                writer.Write(acousticHash);
                writer.Write(phrasePosition);
                writer.Write(preEffectHash);
                writer.Write(first.TotalFrames);
                writer.Write(first.Bins);
                writer.Write(first.FrameMs);
                writer.Write((ushort)entries.Count);
                foreach (var entry in entries) {
                    var state = entry.State;
                    writer.Write(entry.TakeHash);
                    writer.Write(entry.LastUsed);
                    for (int value = 0; value < state.Mel.Length; value++) {
                        writer.Write(DiffSingerVarianceStateSidecar.FloatToFloat16Bits(state.Mel[value]));
                    }
                    writer.Write((ushort)state.Conditions.Length);
                    foreach (var condition in state.Conditions) {
                        writer.Write(condition.Name);
                        writer.Write(condition.ValuesPerFrame);
                        if (condition.ValuesPerFrame > 1 || condition.FrameHashes != null) {
                            writer.Write((byte)1);
                            foreach (var hash in DiffSingerAcousticInpaint.HashFrames(condition)) {
                                writer.Write(hash);
                            }
                        } else {
                            writer.Write((byte)0);
                            foreach (var value in condition.Values) {
                                writer.Write(value);
                            }
                        }
                    }
                }
            }
            File.Move(temp, path, overwrite: true);
        }

        static void TryDelete(string path) {
            try {
                if (File.Exists(path)) {
                    File.Delete(path);
                }
            } catch (Exception e) {
                Log.Debug(e, "Failed to delete DiffSinger acoustic retake state {Path}.", path);
            }
        }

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
                Log.Debug(e, "Failed to sweep DiffSinger acoustic retake state cache.");
            }
        }
    }
}
