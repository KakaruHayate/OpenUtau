using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NAudio.Wave;
using NumSharp;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.DiffSinger {
    public class DiffSingerRenderer : IRenderer {
        const string VELC = DiffSingerUtils.VELC;
        const string ENE = DiffSingerUtils.ENE;
        const string PEXP = DiffSingerUtils.PEXP;
        const string VoiceColorHeader = DiffSingerUtils.VoiceColorHeader;

        static readonly HashSet<string> supportedExp = new HashSet<string>(){
            Format.Ustx.DYN,
            Format.Ustx.PITD,
            Format.Ustx.GENC,
            Format.Ustx.CLR,
            Format.Ustx.BREC,
            Format.Ustx.VOIC,
            Format.Ustx.TENC,
            VELC,
            ENE,
            PEXP,
            Format.Ustx.SHFC,
        };

        private static readonly Dictionary<string, Func<float, float, float>> varianceDeltaFunctions =
            DiffSingerUtils.VarianceDeltaFunctions;

        static readonly object lockObj = new object();
        /// <summary>State publications waiting for the render engine to register the take.</summary>
        readonly Dictionary<RenderPhrase, Action> pendingTakeCommits = new();
        readonly object pendingTakeCommitsLock = new object();
        static long acousticRunCount;

        /// <summary>
        /// Diagnostic counter of acoustic-model inference runs, used by tests to pin the
        /// mel-splice fast path ("unchanged conditions must not sample the acoustic model").
        /// </summary>
        internal static long AcousticRunCount => Interlocked.Read(ref acousticRunCount);
        internal static void ResetAcousticRunCount() => Interlocked.Exchange(ref acousticRunCount, 0);

        public USingerType SingerType => USingerType.DiffSinger;

        public bool SupportsRenderPitch => true;

        public bool SupportsRealCurve => true;

        public bool SupportsPhonemeEnvelope => false;

        public bool IsVoiceColorCurve(string abbr, out int subBankId) {
            subBankId = 0;
            if (abbr.StartsWith(VoiceColorHeader) && int.TryParse(abbr.Substring(2), out subBankId)) {;
                subBankId -= 1;
                return true;
            } else {
                return false;
            }
        }

        public bool SupportsExpression(UExpressionDescriptor descriptor) {
            return supportedExp.Contains(descriptor.abbr) ||
                (descriptor.abbr.StartsWith(VoiceColorHeader) && int.TryParse(descriptor.abbr.Substring(2), out int _));
        }

        //Calculate the Timing layout of the RenderPhrase, 
        //including the position of the phrase, 
        //the length of the head consonant, and the estimated total length
        public RenderResult Layout(RenderPhrase phrase) {
            var singer = phrase.singer as DiffSingerSinger;
            if (singer == null) {
                throw new InvalidDataException("Singer is not DiffSingerSinger.");
            }
            float headMs = DiffSingerUtils.GetHeadMs(phrase);
            float tailMs = DiffSingerUtils.GetTailMs(phrase);
            return new RenderResult() {
                leadingMs = headMs,
                positionMs = phrase.positionMs,
                estimatedLengthMs = headMs + phrase.durationMs + tailMs,
            };
        }

        public (double HeadMs, double TailMs) PhrasePadding(USinger singer, IEnumerable<UPhoneme> phonemes) {
            var dsSinger = singer as DiffSingerSinger;
            if (dsSinger == null) {
                return (0, 0);
            }
            double frameMs = dsSinger.dsConfig.frameMs();
            return (DiffSingerUtils.GetHeadMs(frameMs), DiffSingerUtils.GetTailMs(frameMs));
        }

        /// <summary>
        /// Merging is opt-in (piano roll toggle): it changes how the model sees
        /// a passage, so it stays off unless the user enables it.
        /// </summary>
        public bool ShouldMergePhrases(UProject project, UTrack track, UPhoneme prev, UPhoneme next) {
            return Preferences.Default.DiffSingerMergeNearbyPhrases
                && IRenderer.GapOverlapsPadding(this, track, prev, next);
        }

        public Task<RenderResult> Render(RenderPhrase phrase, Progress progress, int trackNo, CancellationTokenSource cancellation, bool isPreRender, RenderPhraseEvents? renderEvents = null) {
            var task = Task.Run(() => {
                lock (lockObj) {
                    // The static lock serializes DiffSinger renders; the DirectML scope additionally
                    // keeps them from overlapping pitch/variance work or session disposal.
                    using var dmlScope = Onnx.EnterDmlScope();
                    if (cancellation.IsCancellationRequested) {
                        return new RenderResult();
                    }
                    var result = Layout(phrase);

                    var singer = (DiffSingerSinger) phrase.singer;
                    var (depth, steps) = RenderSamplingSettings(singer);
                    var wavPath = WavCachePath(phrase, depth, steps);
                    phrase.AddCacheFile(wavPath);
                    string progressInfo = $"Track {trackNo + 1}: {this} depth={depth:f2} steps={steps} \"{string.Join(" ", phrase.phones.Select(p => p.phoneme))}\"";
                    if (File.Exists(wavPath)) {
                        try {
                            using (var waveStream = Wave.OpenFile(wavPath)) {
                                result.samples = Wave.GetSamples(waveStream.ToSampleProvider().ToMono(1, 0));
                            }
                        } catch (Exception e) {
                            Log.Error(e, "Failed to read cached render, re-rendering.");
                        }
                    }
                    if (result.samples == null) {
                        result.samples = InvokeDiffsinger(phrase, depth, steps, cancellation, renderEvents,
                            out var publishInpaintState, out var publishVarianceState);
                        if (result.samples != null) {
                            Wave.WriteMono16Wav(wavPath, result.samples);
                            // The wav is the take the next render will compare edits
                            // against; a failed write must leave the previous reference.
                            if (publishInpaintState != null || publishVarianceState != null) {
                                Action commit = () => {
                                    publishInpaintState?.Invoke();
                                    publishVarianceState?.Invoke();
                                };
                                if (isPreRender) {
                                    // The render engine has not registered the take yet; a
                                    // cancelled pass must not leave a reference to audio it
                                    // never registered, so publish on registration.
                                    lock (pendingTakeCommitsLock) {
                                        pendingTakeCommits[phrase] = commit;
                                        if (pendingTakeCommits.Count > 256) {
                                            pendingTakeCommits.Clear();
                                        }
                                    }
                                } else {
                                    commit();
                                }
                            }
                        }
                    }
                    if (result.samples != null) {
                        Renderers.ApplyDynamics(phrase, result);
                    }
                    progress.Complete(phrase.phones.Length, progressInfo);
                    return result;
                }
            });
            return task;
        }

        /// <summary>
        /// Called by the render engine once it registered the take in the pass. Only then is
        /// the take one the user hears there, so the pending state publication, the audible
        /// marker and the retake references are updated here instead of at the end of
        /// <see cref="Render"/> (a cancelled pass must not leave a reference to audio it
        /// never registered).
        /// </summary>
        public void OnTakeRegistered(RenderPhrase phrase) {
            Action? commit = null;
            lock (pendingTakeCommitsLock) {
                if (pendingTakeCommits.Remove(phrase, out var pending)) {
                    commit = pending;
                }
            }
            commit?.Invoke();
            if (phrase.singer is not DiffSingerSinger singer) {
                return;
            }
            singer.MarkAudibleTake(phrase);
            singer.ForgetStaleVarianceReference(phrase.position, phrase.preEffectHash, phrase.hash);
            // The wav on disk is authoritative for its phrase hash. A mel kept for
            // another version of the same phrase must not be reused, or the untouched
            // frames would silently come from the wrong take.
            singer.AcousticInpaintStates.RemoveForPhrase(
                phrase.position, phrase.preEffectHash, phrase.hash);
        }

        static (double depth, int steps) RenderSamplingSettings(DiffSingerSinger singer) {
            int steps = Preferences.Default.DiffSingerSteps;
            if (!singer.dsConfig.useVariableDepth) {
                return (1.0, steps);
            }
            double maxDepth = singer.dsConfig.maxDepth;
            if (maxDepth < 0) {
                throw new InvalidDataException("Max depth is unset or is negative.");
            }
            return (Math.Min(Preferences.Default.DiffSingerDepth, maxDepth), steps);
        }

        /// <summary>The wav cache file of a phrase's take: the hash includes pitch and curves.</summary>
        static string WavCachePath(RenderPhrase phrase, double depth, int steps) =>
            WavCachePath(phrase.hash, depth, steps);

        static string WavCachePath(ulong takeHash, double depth, int steps) =>
            Path.Join(PathManager.Inst.CachePath, $"ds-{takeHash:x16}-depth{depth:f2}-steps{steps}.wav");

        static string WavCachePath(DiffSingerSinger singer, RenderPhrase phrase) {
            var (depth, steps) = RenderSamplingSettings(singer);
            return WavCachePath(phrase, depth, steps);
        }

        /// <summary>
        /// Whether the wav of a take is on disk. A sidecar reference without a marker may
        /// only belong to a take whose audio exists; anything else is not what the user hears.
        /// </summary>
        internal static bool HasCommittedAudio(DiffSingerSinger singer, ulong takeHash) {
            try {
                var (depth, steps) = RenderSamplingSettings(singer);
                return File.Exists(WavCachePath(takeHash, depth, steps));
            } catch {
                return false;
            }
        }
        /*result format: 
        result.samples: Rendered audio, float[]
        leadingMs、positionMs、estimatedLengthMs: timeaxis layout in Ms, double
         */

        float[] InvokeDiffsinger(
                RenderPhrase phrase, double depth, int steps,
                CancellationTokenSource cancellation, RenderPhraseEvents? renderEvents,
                out Action? publishInpaintState, out Action? publishVarianceState) {
            publishInpaintState = null;
            publishVarianceState = null;
            var singer = phrase.singer as DiffSingerSinger;
            //Check if dsconfig.yaml is correct
            if(String.IsNullOrEmpty(singer.dsConfig.vocoder) ||
                String.IsNullOrEmpty(singer.dsConfig.acoustic) ||
                String.IsNullOrEmpty(singer.dsConfig.phonemes)){
                if(singer.Errors.Count > 0) {
                    throw new Exception(singer.Errors[0]);
                }
                throw new Exception("Invalid dsconfig.yaml. Please ensure that dsconfig.yaml contains keys \"vocoder\", \"acoustic\" and \"phonemes\".");
            }

            var vocoder = singer.getVocoder();
            //mel specification validity checks
            //num_mel_bins must be a sane vocoder value. This is a hard-coded
            //upper bound (see DsVocoderConfig.MaxMelBins): voicebank authors
            //cannot override it. Not checking this lets a malformed vocoder
            //smuggle in a non-vocoder onnx model that requires an unusually
            //large mel tensor for inputs.
            if (vocoder.num_mel_bins < 1 || vocoder.num_mel_bins > DsVocoderConfig.MaxMelBins) {
                throw new Exception(
                    $"Vocoder num_mel_bins must be between 1 and {DsVocoderConfig.MaxMelBins}, but got {vocoder.num_mel_bins}");
            }
            if (singer.dsConfig.num_mel_bins < 1 || singer.dsConfig.num_mel_bins > DsVocoderConfig.MaxMelBins) {
                throw new Exception(
                    $"Acoustic model num_mel_bins must be between 1 and {DsVocoderConfig.MaxMelBins}, but got {singer.dsConfig.num_mel_bins}");
            }
            //mel base must be 10 or e
            if (vocoder.mel_base != "10" && vocoder.mel_base != "e") {
                throw new Exception(
                    $"Mel base must be \"10\" or \"e\", but got \"{vocoder.mel_base}\" from vocoder");
            }
            if (singer.dsConfig.mel_base != "10" && singer.dsConfig.mel_base != "e") {
                throw new Exception(
                    $"Mel base must be \"10\" or \"e\", but got \"{singer.dsConfig.mel_base}\" from acoustic model");
            }
            //mel scale must be slaney or htk
            if (vocoder.mel_scale != "slaney" && vocoder.mel_scale != "htk") {
                throw new Exception(
                    $"Mel scale must be \"slaney\" or \"htk\", but got \"{vocoder.mel_scale}\" from vocoder");
            }
            if (singer.dsConfig.mel_scale != "slaney" && singer.dsConfig.mel_scale != "htk") {
                throw new Exception(
                    $"Mel scale must be \"slaney\" or \"htk\", but got \"{singer.dsConfig.mel_scale}\" from acoustic model");
            }
            //mel specification matching checks
            if(vocoder.sample_rate != singer.dsConfig.sample_rate) {
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching sample rate ({vocoder.sample_rate} != {singer.dsConfig.sample_rate})");
            }
            if(vocoder.hop_size != singer.dsConfig.hop_size){
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching hop size ({vocoder.hop_size} != {singer.dsConfig.hop_size})");
            }
            if(vocoder.win_size != singer.dsConfig.win_size){
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching win size ({vocoder.win_size} != {singer.dsConfig.win_size})");
            }
            if(vocoder.fft_size != singer.dsConfig.fft_size){
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching FFT size ({vocoder.fft_size} != {singer.dsConfig.fft_size})");
            }
            if (vocoder.num_mel_bins != singer.dsConfig.num_mel_bins) {
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching mel bins ({vocoder.num_mel_bins} != {singer.dsConfig.num_mel_bins})");
            }
            if (Math.Abs(vocoder.mel_fmin - singer.dsConfig.mel_fmin) > 1e-5) {
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching fmin ({vocoder.mel_fmin} != {singer.dsConfig.mel_fmin})");
            }
            if (Math.Abs(vocoder.mel_fmax - singer.dsConfig.mel_fmax) > 1e-5) {
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching fmax ({vocoder.mel_fmax} != {singer.dsConfig.mel_fmax})");
            }
            // mismatching mel base can be transformed
            // if (vocoder.mel_base != singer.dsConfig.mel_base) {
            //     throw new Exception(
            //         $"Vocoder and acoustic model has mismatching mel base ({vocoder.mel_base} != {singer.dsConfig.mel_base})");
            // }
            if (vocoder.mel_scale != singer.dsConfig.mel_scale) {
                throw new Exception(
                    $"Vocoder and acoustic model has mismatching mel scale ({vocoder.mel_scale} != {singer.dsConfig.mel_scale})");
            }

            var acousticModel = singer.getAcousticSession();
            // Validates the voicebank's use_inpaint declaration against the exported
            // graph. A mismatch throws instead of silently rendering without the kept
            // region, which would look like the feature simply did nothing. A graph
            // that has the inputs without the declaration is a configuration error;
            // leaving them unfed makes ONNX Runtime report the missing inputs.
            bool acousticInpaintSupported = singer.EnsureAcousticInpaintSupported(acousticModel);
            bool hasXsy = phrase.xsy != null && phrase.xsy.Any(x => x > 0);
            bool acousticInpaint = acousticInpaintSupported
                && Preferences.Default.DiffSingerLocalRetakeLevel >= (int)DiffSingerLocalRetake.VarianceAndAcoustic
                && !hasXsy;
            // Voicebanks without the inpainting graph get the same "only the edited span
            // changes" behaviour by splicing the new mel into the previous take in the mel
            // domain. It is opt-in through the acoustic level and the retake-state cache.
            bool melSplice = !acousticInpaintSupported && !hasXsy
                && Preferences.Default.DiffSingerRetakeStateCache
                && Preferences.Default.DiffSingerLocalRetakeLevel >= (int)DiffSingerLocalRetake.VarianceAndAcoustic;
            bool persistsAcousticState = acousticInpaint || melSplice;
            var frameMs = vocoder.frameMs();
            var frameSec = frameMs / 1000;
            int headFrames = DiffSingerUtils.headFrames;
            int tailFrames = DiffSingerUtils.tailFrames;
            var result = Layout(phrase);
            //acoustic
            //mel = session.run(['mel'], {'tokens': tokens, 'durations': durations, 'f0': f0, 'speedup': speedup})[0]
            //tokens: phoneme index in the phoneme set
            //durations: phoneme duration in frames
            //f0: pitch curve in Hz by frame
            //speedup: Diffusion render speedup, int
            var segments = DiffSingerUtils.PaddedSegments(phrase, frameMs, headFrames, tailFrames);
            var tokens = segments
                .Select(segment => (Int64)singer.PhonemeTokenize(segment.Phoneme))
                .ToList();
            var durations = DiffSingerUtils.PaddedPhoneDurations(phrase, frameMs, headFrames, tailFrames)
                .ToList();
            int totalFrames = durations.Sum();
            int bins = singer.dsConfig.num_mel_bins;
            long[]? languages = singer.dsConfig.use_lang_id
                ? DiffSingerUtils.PaddedLanguageIds(
                    phrase, frameMs, headFrames, tailFrames,
                    phoneme => (long)singer.languageIds.GetValueOrDefault(
                        DiffSingerUtils.PhonemeLanguage(phoneme), 0))
                : null;
            // The last audible take of this structural phrase. While local retaking is
            // off the mel is refreshed after every render (see the state update below),
            // so enabling it later compares against what the user actually heard, not
            // against a take from before the feature was switched off.
            ulong? inpaintKey = null;
            AcousticInpaintState? previousState = null;
            // A non-inpainting bank only needs the key to track a reference that already
            // exists: when retaking is off the splice path is not selected, but an
            // existing reference must still be refreshed with the newly rendered take.
            bool tracksAcousticReference = acousticInpaintSupported || melSplice
                || Preferences.Default.DiffSingerRetakeStateCache;
            if (tracksAcousticReference && !hasXsy) {
                inpaintKey = DiffSingerAcousticInpaint.BuildKey(
                    singer.acousticHash, phrase.position, phrase.preEffectHash,
                    tokens, durations, languages, totalFrames, bins, frameMs, depth, steps);
                previousState = singer.AcousticInpaintStates.TryGet(inpaintKey.Value);
                // The in-memory reference must belong to the take on disk; a state kept for
                // another version of the phrase (e.g. after switching sampling settings and
                // back) would mix that take's frames into the kept region.
                var audibleTake = singer.GetAudibleTake(phrase.position, phrase.preEffectHash);
                if (previousState != null && audibleTake.HasValue && previousState.PhraseHash != audibleTake.Value) {
                    previousState = null;
                }
            }
            bool keepReference = acousticInpaint || melSplice || previousState != null;
            float[] f0 = DiffSingerUtils.SampleCurve(phrase, phrase.pitches, 0, frameMs, totalFrames, headFrames, tailFrames, 
                x => MusicMath.ToneToFreq(x * 0.01))
                .Select(f => (float)f).ToArray();
            float[] shiftedF0 = f0.Zip(DiffSingerUtils.SampleCurve(phrase, phrase.toneShift, 0, frameMs, totalFrames,
                headFrames, tailFrames, x => x),
                (x, d) => x * (float) Math.Pow(2, d / 1200)).ToArray();

            // Per-frame conditions of this render, in the order they are fed to the
            // model. The kept frames of the previous mel are exactly the frames where
            // these did not change.
            var acousticConditions = new List<AcousticCondition>();
            var acousticInputs = new List<NamedOnnxValue>();
            acousticInputs.Add(NamedOnnxValue.CreateFromTensor("tokens",
                new DenseTensor<long>(tokens.ToArray(), new int[] { tokens.Count },false)
                .Reshape(new int[] { 1, tokens.Count })));
            acousticInputs.Add(NamedOnnxValue.CreateFromTensor("durations",
                new DenseTensor<long>(durations.Select(x=>(long)x).ToArray(), new int[] { durations.Count }, false)
                .Reshape(new int[] { 1, durations.Count })));
            var f0Tensor = new DenseTensor<float>(f0, new int[] { f0.Length })
                .Reshape(new int[] { 1, f0.Length });
            if (vocoder.pitch_controllable) {
                var shiftedF0Tensor = new DenseTensor<float>(shiftedF0, new int[] { shiftedF0.Length })
                    .Reshape(new int[] { 1, shiftedF0.Length });
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("f0", shiftedF0Tensor));
            } else {
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("f0", f0Tensor));
            }
            if (keepReference) {
                // Record the tensor that actually went to the model: the shifted f0 is a
                // pitch condition in its own right when the vocoder is pitch controllable.
                acousticConditions.Add(new AcousticCondition("f0",
                    vocoder.pitch_controllable ? shiftedF0 : f0));
            }

            // sampling acceleration related
            if (singer.dsConfig.useContinuousAcceleration) {
                if (singer.dsConfig.useVariableDepth) {
                    acousticInputs.Add(NamedOnnxValue.CreateFromTensor("depth",
                        new DenseTensor<float>(new float[] {(float)depth}, new int[] { 1 }, false)));
                }
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("steps",
                    new DenseTensor<long>(new long[] { steps }, new int[] { 1 }, false)));
            } else {
                long speedup;
                if (singer.dsConfig.useVariableDepth) {
                    long int64Depth = (long) Math.Round(depth * 1000);
                    speedup = Math.Max(1, int64Depth / steps);
                    int64Depth = int64Depth / speedup * speedup;  // make sure depth can be divided by speedup
                    acousticInputs.Add(NamedOnnxValue.CreateFromTensor("depth",
                        new DenseTensor<long>(new long[] { int64Depth }, new int[] { 1 }, false)));
                } else {
                    // find a largest integer speedup that are less than 1000 / steps and is a factor of 1000
                    speedup = Math.Max(1, 1000 / steps);
                    while (1000 % speedup != 0 && speedup > 1) {
                        speedup--;
                    }
                }
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("speedup",
                    new DenseTensor<long>(new long[] { speedup }, new int[] { 1 }, false)));
            }
            //Language id
            if (languages != null) {
                var langIdTensor = new DenseTensor<Int64>(languages, new int[] { languages.Length }, false)
                    .Reshape(new int[] { 1, languages.Length });
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("languages", langIdTensor));
            }
            //speaker
            if(singer.dsConfig.speakers != null) {
                var speakerEmbedManager = singer.getSpeakerEmbedManager();
                var spkEmbedTensor = speakerEmbedManager.PhraseSpeakerEmbedByFrame(phrase, durations, frameMs, totalFrames, headFrames, tailFrames);
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("spk_embed", spkEmbedTensor));
                if (keepReference) {
                    acousticConditions.Add(new AcousticCondition(
                        "spk_embed", spkEmbedTensor.ToArray(), spkEmbedTensor.Dimensions[2]));
                }
            }
            //gender
            //Definition of GENC: 100 = 12 semitones of formant shift, positive GENC means shift down
            if (singer.dsConfig.useKeyShiftEmbed) {
                var range = singer.dsConfig.augmentationArgs.randomPitchShifting.range;
                var positiveScale = (range[1]==0) ? 0 : (12/range[1]/100);
                var negativeScale = (range[0]==0) ? 0 : (-12/range[0]/100);
                float[] gender = DiffSingerUtils.SampleCurve(phrase, phrase.gender,
                    0, frameMs, totalFrames, headFrames, tailFrames,
                    x=> (x<0)?(-x * positiveScale):(-x * negativeScale))
                    .Select(f => (float)f).ToArray();
                var genderTensor = new DenseTensor<float>(gender, new int[] { gender.Length })
                    .Reshape(new int[] { 1, gender.Length });
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("gender", genderTensor));
                if (keepReference) {
                    acousticConditions.Add(new AcousticCondition("gender", gender));
                }
            }

            //velocity
            //Definition of VELC: logarithmic scale, Default value 100 = original speed,
            //each 100 increase means speed x2
            if (singer.dsConfig.useSpeedEmbed) {
                var velocityCurve = phrase.curves.FirstOrDefault(curve => curve.Item1 == VELC);
                float[] velocity;
                if (velocityCurve != null) {
                    velocity = DiffSingerUtils.SampleCurve(phrase, velocityCurve.Item2,
                        1, frameMs, totalFrames, headFrames, tailFrames,
                        x => Math.Pow(2, (x - 100) / 100))
                        .Select(f => (float)f).ToArray();
                } else {
                    velocity = Enumerable.Repeat(1f, totalFrames).ToArray();
                }
                var velocityTensor = new DenseTensor<float>(velocity, new int[] { velocity.Length })
                    .Reshape(new int[] { 1, velocity.Length });
                acousticInputs.Add(NamedOnnxValue.CreateFromTensor("velocity", velocityTensor));
                if (keepReference) {
                    acousticConditions.Add(new AcousticCondition("velocity", velocity));
                }
            }

            //Variance: Energy, Breathiness, Voicing and Tension
            if(
                singer.dsConfig.useBreathinessEmbed
                || singer.dsConfig.useEnergyEmbed
                || singer.dsConfig.useVoicingEmbed
                || singer.dsConfig.useTensionEmbed) {
                if(!singer.HasVariancePredictor){
                    throw new Exception(
                        "This singer has no variance predictor but its acoustic model requires one.");
                }
                VarianceResult varianceResult;
                VarianceRetakeSnapshot? varianceSnapshot = null;
                DsVariance? variancePredictor = null;
                lock(singer.SessionLock){
                    if(cancellation.IsCancellationRequested) {
                        return null;
                    }
                    variancePredictor = singer.getVariancePredictor();
                    // The state is saved only after the wav of this take is committed, so a
                    // cancelled or failed render cannot become the next retake's reference.
                    varianceResult = variancePredictor.Process(phrase, snapshot => varianceSnapshot = snapshot);
                }
                if (variancePredictor != null && varianceSnapshot.HasValue) {
                    var predictor = variancePredictor;
                    var snapshot = varianceSnapshot.Value;
                    publishVarianceState = () => predictor.Commit(snapshot);
                }
                renderEvents?.ReportRealCurves(BuildRenderedRealCurves(phrase, varianceResult));
                //TODO: let user edit variance curves
                if(singer.dsConfig.useEnergyEmbed){
                    var energyCurve = phrase.curves.FirstOrDefault(curve => curve.Item1 == ENE);
                    IEnumerable<float> userEnergy;
                    if(energyCurve!=null){
                        userEnergy = DiffSingerUtils.SampleCurve(phrase, energyCurve.Item2,
                            0, frameMs, totalFrames, headFrames, tailFrames,
                            x => x).Select(x => (float) x);
                    } else{
                        userEnergy = Enumerable.Repeat(0f, totalFrames);
                    }
                    if (varianceResult.energy == null) {
                        throw new KeyNotFoundException(
                            "The parameter \"energy\" required by acoustic model is not found in variance predictions.");
                    }
                    var predictedEnergy = DiffSingerUtils.ResamplePaddedCurve(
                        varianceResult.energy, totalFrames,
                        varianceResult.headFrames, varianceResult.tailFrames,
                        headFrames, tailFrames,
                        varianceResult.frameMs, frameMs);
                    var energy = predictedEnergy.Zip(userEnergy, (p, u) => DiffSingerUtils.ApplyVarianceDelta(ENE, p, u))
                        .ToArray();
                    acousticInputs.Add(NamedOnnxValue.CreateFromTensor("energy",
                        new DenseTensor<float>(energy, new int[] { energy.Length })
                        .Reshape(new int[] { 1, energy.Length })));
                    if (keepReference) {
                        acousticConditions.Add(new AcousticCondition("energy", energy));
                    }
                }
                if(singer.dsConfig.useBreathinessEmbed){
                    var userBreathiness = DiffSingerUtils.SampleCurve(phrase, phrase.breathiness,
                        0, frameMs, totalFrames, headFrames, tailFrames,
                        x => x).Select(x => (float) x);
                    if (varianceResult.breathiness == null) {
                        throw new KeyNotFoundException(
                            "The parameter \"breathiness\" required by acoustic model is not found in variance predictions.");
                    }
                    var predictedBreathiness = DiffSingerUtils.ResamplePaddedCurve(
                        varianceResult.breathiness, totalFrames,
                        varianceResult.headFrames, varianceResult.tailFrames,
                        headFrames, tailFrames,
                        varianceResult.frameMs, frameMs);
                    var breathiness = predictedBreathiness.Zip(userBreathiness,
                            (p, u) => DiffSingerUtils.ApplyVarianceDelta(Format.Ustx.BREC, p, u))
                        .ToArray();
                    acousticInputs.Add(NamedOnnxValue.CreateFromTensor("breathiness",
                        new DenseTensor<float>(breathiness, new int[] { breathiness.Length })
                        .Reshape(new int[] { 1, breathiness.Length })));
                    if (keepReference) {
                        acousticConditions.Add(new AcousticCondition("breathiness", breathiness));
                    }
                }
                if(singer.dsConfig.useVoicingEmbed){
                    var userVoicing = DiffSingerUtils.SampleCurve(phrase, phrase.voicing,
                        0, frameMs, totalFrames, headFrames, tailFrames,
                        x => x).Select(x => (float) x);
                    if (varianceResult.voicing == null) {
                        throw new KeyNotFoundException(
                            "The parameter \"voicing\" required by acoustic model is not found in variance predictions.");
                    }
                    var predictedVoicing = DiffSingerUtils.ResamplePaddedCurve(
                        varianceResult.voicing, totalFrames,
                        varianceResult.headFrames, varianceResult.tailFrames,
                        headFrames, tailFrames,
                        varianceResult.frameMs, frameMs);
                    var voicing = predictedVoicing.Zip(userVoicing,
                            (p, u) => DiffSingerUtils.ApplyVarianceDelta(Format.Ustx.VOIC, p, u))
                        .ToArray();
                    acousticInputs.Add(NamedOnnxValue.CreateFromTensor("voicing",
                        new DenseTensor<float>(voicing, new int[] { voicing.Length })
                        .Reshape(new int[] { 1, voicing.Length })));
                    if (keepReference) {
                        acousticConditions.Add(new AcousticCondition("voicing", voicing));
                    }
                }
                if(singer.dsConfig.useTensionEmbed){
                    var userTension = DiffSingerUtils.SampleCurve(phrase, phrase.tension,
                        0, frameMs, totalFrames, headFrames, tailFrames,
                        x => x).Select(x => (float) x);
                    if (varianceResult.tension == null) {
                        throw new KeyNotFoundException(
                            "The parameter \"tension\" required by acoustic model is not found in variance predictions.");
                    }
                    var predictedTension = DiffSingerUtils.ResamplePaddedCurve(
                        varianceResult.tension, totalFrames,
                        varianceResult.headFrames, varianceResult.tailFrames,
                        headFrames, tailFrames,
                        varianceResult.frameMs, frameMs);
                    var tension = predictedTension.Zip(userTension,
                            (p, u) => DiffSingerUtils.ApplyVarianceDelta(Format.Ustx.TENC, p, u))
                        .ToArray();
                    acousticInputs.Add(NamedOnnxValue.CreateFromTensor("tension",
                        new DenseTensor<float>(tension, new int[] { tension.Length })
                        .Reshape(new int[] { 1, tension.Length })));
                    if (keepReference) {
                        acousticConditions.Add(new AcousticCondition("tension", tension));
                    }
                }
            }
            if (persistsAcousticState && previousState == null && inpaintKey.HasValue) {
                // The in-memory working set does not span a restart; the disk layer keeps
                // the take the user heard for exactly this structural phrase.
                previousState = LoadAcousticPreviousState(
                    singer, phrase, inpaintKey.Value, totalFrames, bins, frameMs, acousticConditions);
            }
            bool[] inpaintMask = Array.Empty<bool>();
            bool inpaintPartial = false;
            bool inpaintUnchanged = false;
            if (persistsAcousticState) {
                if (previousState != null &&
                    previousState.IsCompatible(totalFrames, bins, frameMs, acousticConditions, singer.acousticHash)) {
                    inpaintMask = DiffSingerAcousticInpaint.Expand(
                        DiffSingerAcousticInpaint.BuildChangedMask(
                            previousState.Conditions, acousticConditions, totalFrames),
                        melSplice
                            ? DiffSingerAcousticInpaint.SpliceMarginFrames
                            : DiffSingerAcousticInpaint.MarginFrames);
                    inpaintPartial = DiffSingerAcousticInpaint.AnyChanged(inpaintMask)
                        && !DiffSingerAcousticInpaint.AllChanged(inpaintMask);
                    inpaintUnchanged = !DiffSingerAcousticInpaint.AnyChanged(inpaintMask);
                } else {
                    previousState = null;
                }
                Log.Debug(melSplice
                        ? "DiffSinger mel splice: {Count}/{Total} frames resampled, margin {Margin}"
                        : "DiffSinger inpaint: {Count}/{Total} frames regenerated, margin {Margin}",
                    inpaintPartial ? DiffSingerAcousticInpaint.CountChanged(inpaintMask) : totalFrames,
                    totalFrames,
                    melSplice
                        ? DiffSingerAcousticInpaint.SpliceMarginFrames
                        : DiffSingerAcousticInpaint.MarginFrames);
            }
            if (acousticInpaintSupported) {
                // The exported graph requires these inputs on every run, whether or not
                // this render keeps anything: a full render is an all-true mask over a
                // zero ref_mel, which is the plain sampling pass.
                acousticInputs.Add(DiffSingerAcousticInpaint.CreateRefMelInput(
                    inpaintPartial ? previousState : null, totalFrames, bins));
                acousticInputs.Add(DiffSingerAcousticInpaint.CreateMaskInput(
                    inpaintPartial ? inpaintMask : null, totalFrames, singer.AcousticInpaintMaskIsBool));
            }
            Onnx.VerifyInputNames(acousticModel, acousticInputs);
            // A partial result is a one-off; persisting it would grow the tensor cache
            // without ever being hit again.
            // A partial inpaint result is a one-off: its inputs include ref_mel/inpaint_mask.
            // A spliced result has the plain inputs, so it can still use the tensor cache.
            bool oneOffAcousticInputs = acousticInpaint && inpaintPartial;
            var acousticCache = Preferences.Default.DiffSingerTensorCache && !oneOffAcousticInputs
                ? new DiffSingerCache(singer.acousticHash, acousticInputs)
                : null;
            float[] rawMel;
            if (inpaintUnchanged && previousState != null) {
                rawMel = previousState.Mel;
            } else {
                var acousticOutputs = acousticCache?.Load();
                if (acousticOutputs is null) {
                    lock(singer.SessionLock){
                        if(cancellation.IsCancellationRequested) {
                            return null;
                        }
                        Interlocked.Increment(ref acousticRunCount);
                        acousticOutputs = acousticModel.Run(acousticInputs).Cast<NamedOnnxValue>().ToList();
                    }
                    acousticCache?.Save(acousticOutputs);
                    phrase.AddCacheFile(acousticCache?.Filename);
                }
                var melTensor = acousticOutputs.First().AsTensor<float>();
                if (melTensor.Dimensions.Length != 3
                    || melTensor.Dimensions[1] != totalFrames
                    || melTensor.Dimensions[2] != bins) {
                    throw new InvalidDataException(
                        $"The shape of acoustic output should be (1, {totalFrames}, {bins}), " +
                        $"but the actual shape is {DiffSingerUtils.ShapeString(melTensor)}");
                }
                rawMel = melTensor.ToArray();
                if (acousticInpaint && inpaintPartial && previousState != null &&
                    !DiffSingerAcousticInpaint.VerifyRetainedFrames(
                        rawMel, previousState.Mel, inpaintMask, totalFrames, bins, out float maxDifference)) {
                    Log.Warning(
                        "DiffSinger inpainting did not keep the frames outside the mask " +
                        "(max difference {Difference}); \"{Acoustic}\" may not honour ref_mel/inpaint_mask.",
                        maxDifference, singer.dsConfig.acoustic);
                }
                if (melSplice && inpaintPartial && previousState != null) {
                    // No inpainting graph to pin the kept frames, so stitch them in the
                    // mel domain: the edited span is re-sampled, everything else stays the
                    // previous take's mel bit for bit.
                    rawMel = DiffSingerAcousticInpaint.SpliceMel(
                        previousState.Mel, rawMel, inpaintMask, totalFrames, bins);
                }
            }
            //mel transforms for different mel base; ref_mel above stays in the model's
            //own output domain, so this copy is the only one that changes.
            float[] melData = (float[])rawMel.Clone();
            if (vocoder.mel_base != singer.dsConfig.mel_base) {
                float k;
                if (vocoder.mel_base == "e" && singer.dsConfig.mel_base == "10") {
                    k = 2.30259f;
                }
                else if (vocoder.mel_base == "10" && singer.dsConfig.mel_base == "e") {
                    k = 0.434294f;
                } else {
                    // this should never happen
                    throw new Exception("This should never happen");
                }
                for (int i = 0; i < melData.Length; ++i) {
                    melData[i] *= k;
                }
            }
            Tensor<float> mel = new DenseTensor<float>(melData, new int[] { 1, totalFrames, bins });
            //vocoder
            //waveform = session.run(['waveform'], {'mel': mel, 'f0': f0})[0]
            var vocoderInputs = new List<NamedOnnxValue>();
            vocoderInputs.Add(NamedOnnxValue.CreateFromTensor("mel", mel));
            vocoderInputs.Add(NamedOnnxValue.CreateFromTensor("f0",f0Tensor));
            var vocoderCache = Preferences.Default.DiffSingerTensorCache
                ? new DiffSingerCache(vocoder.hash, vocoderInputs)
                : null;
            var vocoderOutputs = vocoderCache?.Load();
            if (vocoderOutputs is null) {
                lock(singer.SessionLock){
                    if(cancellation.IsCancellationRequested) {
                        return null;
                    }
                    vocoderOutputs = vocoder.session.Run(vocoderInputs).Cast<NamedOnnxValue>().ToList();
                }
                vocoderCache?.Save(vocoderOutputs);
                phrase.AddCacheFile(vocoderCache?.Filename);
            }
            Tensor<float> samplesTensor = vocoderOutputs.First().AsTensor<float>();
            //Check the size of samplesTensor
            int[] expectedShape = new int[] { 1, -1 };
            if(!DiffSingerUtils.ValidateShape(samplesTensor, expectedShape)){
                throw new Exception($"The shape of vocoder output should be (1, length), but the actual shape is {DiffSingerUtils.ShapeString(samplesTensor)}");
            }
            var samples = samplesTensor.ToArray();
            if (vocoder.sample_rate != 44100) {
                var signal = new NWaves.Signals.DiscreteSignal(vocoder.sample_rate, samples);
                signal = NWaves.Operations.Operation.Resample(signal, 44100);
                samples = signal.Samples;
            }
            // Publish only now that the waveform exists, and let the caller commit the
            // reference after the WAV write: a cancellation, a vocoder failure or a
            // failed write must not leave a reference for a take that was never stored.
            var inpaintKeyForPublish = inpaintKey;
            if (inpaintKeyForPublish.HasValue) {
                if (inpaintUnchanged && previousState != null) {
                    var unchanged = previousState;
                    var takeHash = phrase.hash;
                    publishInpaintState = () => {
                        unchanged.PhraseHash = takeHash;
                        if (persistsAcousticState && Preferences.Default.DiffSingerRetakeStateCache) {
                            DiffSingerAcousticStateSidecar.Save(
                                inpaintKeyForPublish.Value, singer.acousticHash,
                                phrase.position, phrase.preEffectHash, takeHash, unchanged);
                        }
                    };
                } else if (persistsAcousticState || previousState != null) {
                    // Store the take this render produced. With local retaking off this
                    // only refreshes a reference that already exists, so enabling the
                    // feature later compares against the take the user heard.
                    var state = new AcousticInpaintState(
                        inpaintKeyForPublish.Value, singer.acousticHash, phrase.position,
                        totalFrames, bins, frameMs,
                        rawMel, acousticConditions, phrase.preEffectHash, phrase.hash);
                    publishInpaintState = () => {
                        singer.AcousticInpaintStates.Set(state);
                        if (persistsAcousticState && Preferences.Default.DiffSingerRetakeStateCache) {
                            DiffSingerAcousticStateSidecar.Save(
                                inpaintKeyForPublish.Value, singer.acousticHash,
                                phrase.position, phrase.preEffectHash, state.PhraseHash, state);
                        }
                    };
                }
            }
            return samples;
        }

        /// <summary>
        /// Loads the previous acoustic take from the disk layer after the in-memory working
        /// set missed. The manifest is asked for the take the user last heard; if it cannot
        /// name that take the render falls back to a full sampling pass instead of mixing
        /// frames of a take that is not on disk.
        /// </summary>
        static AcousticInpaintState? LoadAcousticPreviousState(
                DiffSingerSinger singer, RenderPhrase phrase, ulong key,
                int totalFrames, int bins, float frameMs, IReadOnlyList<AcousticCondition> conditions) {
            if (!DiffSingerAcousticStateSidecar.TryLoad(
                    key, singer.acousticHash, totalFrames, bins, frameMs, conditions,
                    singer.GetAudibleTake(phrase.position, phrase.preEffectHash),
                    takeHash => HasCommittedAudio(singer, takeHash),
                    out var state)) {
                return null;
            }
            singer.AcousticInpaintStates.Set(state);
            return state;
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) {
            return LoadRenderedPitch(phrase, pitchSteps: null);
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase, double? pitchSteps, bool fastRealtime = false) {
            DiffSingerSinger singer = (DiffSingerSinger) phrase.singer;
            if (!singer.HasPitchPredictor) {
                throw new Exception("This singer has no pitch predictor.");
            }
            using var dmlScope = Onnx.EnterDmlScope();
            // Use the reference inside SessionLock so a concurrent FreeMemory cannot dispose it first.
            lock (singer.SessionLock) {
                return singer.getPitchPredictor()!.Process(phrase, pitchSteps, fastRealtime);
            }
        }

        public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase, HashSet<int> selectedNotePositions) {
            return LoadRenderedPitch(phrase, selectedNotePositions, pitchSteps: null, fastRealtime: false);
        }

        /// <summary>Live pitch: partial retake for changed notes with fast sampling settings.</summary>
        internal RenderPitchResult LoadRenderedPitchLive(
            RenderPhrase phrase, HashSet<int> selectedNotePositions, double pitchSteps, bool fastRealtime) {
            return LoadRenderedPitch(phrase, selectedNotePositions, pitchSteps, fastRealtime);
        }

        RenderPitchResult LoadRenderedPitch(
            RenderPhrase phrase,
            HashSet<int> selectedNotePositions,
            double? pitchSteps,
            bool fastRealtime) {
            DiffSingerSinger singer = (DiffSingerSinger) phrase.singer;
            if (!singer.HasPitchPredictor) {
                throw new Exception("This singer has no pitch predictor.");
            }
            using var dmlScope = Onnx.EnterDmlScope();
            // Retake only makes sense for notes that own frames in the pitch
            // timeline. A failed note is still in phrase.notes (as pitch context),
            // but it is excluded from the model's note sequence, so selecting it
            // must not produce an all-false retake mask.
            var includedNotes = DiffSingerUtils.NotesForPitch(phrase);
            var noteRelativePositions = includedNotes.Select(note => note.position).ToArray();
            var includedRetakeIndexes = DiffSingerRetake.MapSelectedPositionsToNoteIndexes(
                phrase.position, noteRelativePositions, selectedNotePositions);
            // Use the reference inside SessionLock so a concurrent FreeMemory cannot dispose it first.
            lock (singer.SessionLock) {
                var pitchPredictor = singer.getPitchPredictor()!;
                if (selectedNotePositions == null || selectedNotePositions.Count == 0
                    || includedRetakeIndexes.Count == includedNotes.Length) {
                    return pitchPredictor.Process(phrase, pitchSteps, fastRealtime);
                }
                if (includedRetakeIndexes.Count == 0) {
                    // Only notes without a pitch timeline segment are selected.
                    return null;
                }
                var retakeNoteIndexes = new HashSet<int>();
                for (int i = 0; i < includedNotes.Length; ++i) {
                    if (includedRetakeIndexes.Contains(i)) {
                        retakeNoteIndexes.Add(Array.IndexOf(phrase.notes, includedNotes[i]));
                    }
                }
                var frameMs = pitchPredictor.FrameMs;
                int headFrames = DiffSingerUtils.headFrames;
                int tailFrames = DiffSingerUtils.tailFrames;
                var ph_dur = DiffSingerUtils.PaddedPhoneDurations(phrase, frameMs, headFrames, tailFrames);
                int totalFrames = ph_dur.Sum();
                var existingPitch = DiffSingerUtils.SampleCurve(phrase, phrase.pitches, 0, frameMs, totalFrames, headFrames, tailFrames,
                    x => x * 0.01).Select(f => (float)f).ToArray();
                return pitchPredictor.Process(phrase, pitchSteps, fastRealtime, retakeNoteIndexes, existingPitch);
            }
        }

        public void ScheduleRealCurveRefresh(UProject project, UVoicePart part, UCommand command) {
            DiffSingerRealCurveScheduler.TrySchedule(project, part, command);
        }

        public List<RenderRealCurveResult> LoadRenderedRealCurves(RenderPhrase phrase) {
            if (!Preferences.Default.DiffSingerTensorCache) {
                throw new Exception("Please enable DiffSinger tensor cache and re-render the phrase to display correct base curves.");
            }
            DiffSingerSinger singer = (DiffSingerSinger) phrase.singer;
            if (!singer.HasVariancePredictor) {
                return new List<RenderRealCurveResult>(0);
            }
            using var dmlScope = Onnx.EnterDmlScope();
            // Acquire and use the reference inside SessionLock so a concurrent FreeMemory
            // cannot dispose it between the lookup and Process.
            DsVariance variancePredictor;
            VarianceRetakeSnapshot? snapshot = null;
            VarianceResult result;
            lock (singer.SessionLock) {
                variancePredictor = singer.getVariancePredictor()!;
                result = variancePredictor.Process(phrase, current => snapshot = current);
            }
            // Recomputing the real curves of a take whose wav is already on disk is also a
            // chance to fill the disk layer: the audio it belongs to is there. The write
            // happens outside the session lock so a slow disk cannot stall other renders.
            if (snapshot.HasValue && File.Exists(WavCachePath(singer, phrase))) {
                variancePredictor.Commit(snapshot.Value);
            }
            return BuildRenderedRealCurves(phrase, result);
        }

        internal static bool ShouldRefreshRealCurvesOnCurveEdit(string abbr) {
            return abbr == ENE ||
                abbr == Format.Ustx.BREC ||
                abbr == Format.Ustx.VOIC ||
                abbr == Format.Ustx.TENC;
        }

        private List<RenderRealCurveResult> BuildRenderedRealCurves(RenderPhrase phrase, VarianceResult result) {
            var frameMs = result.frameMs;
            var headFrames = result.headFrames;
            var tailFrames = result.tailFrames;
            var startMs = phrase.positionMs - headFrames * frameMs;
            var realCurves = new (string, float[], float[], Func<float, float>)[] {
                (
                    ENE, result.energy ?? Array.Empty<float>(),
                    phrase.curves.FirstOrDefault(curve => curve.Item1 == ENE)?.Item2
                    ?? Array.Empty<float>(),
                    x => Math.Clamp(x, -96f, 0f) / 96f + 1f
                ),
                (
                    Format.Ustx.BREC, result.breathiness ?? Array.Empty<float>(), phrase.breathiness,
                    x => Math.Clamp(x, -96f, 0f) / 96f + 1f
                ),
                (
                    Format.Ustx.VOIC, result.voicing ?? Array.Empty<float>(), phrase.voicing,
                    x => Math.Clamp(x, -96f, 0f) / 96f + 1f
                ),
                (
                    Format.Ustx.TENC, result.tension ?? Array.Empty<float>(), phrase.tension,
                    x => Math.Clamp(x, -10f, 10f) / 20f + 0.5f
                ),
            }.Select(t => {
                var abbr = t.Item1;
                var realCurve = t.Item2;
                if (realCurve.Length == 0) {
                    return new RenderRealCurveResult {
                        abbr = abbr,
                        ticks = Array.Empty<float>(),
                        values = Array.Empty<float>(),
                    };
                }
                var deltaCurve = DiffSingerUtils.SampleCurve(
                    phrase, t.Item3, 0, frameMs, realCurve.Length,
                    headFrames, tailFrames, x => x)
                    .Select(x => (float)x)
                    .ToArray();
                var normFunc = t.Item4;
                return new RenderRealCurveResult {
                    abbr = abbr,
                    ticks = Enumerable.Range(0, realCurve.Length)
                        .Select(i => (float)phrase.timeAxis.MsPosToTickPos(startMs + i * frameMs) - phrase.position)
                        .ToArray(),
                    values = realCurve.Zip(deltaCurve, varianceDeltaFunctions[abbr])
                        .Select(normFunc)
                        .ToArray()
                };
            }).ToList();
            return realCurves;
        }

        public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) {
            var result = new List<UExpressionDescriptor> {
                //velocity
                new UExpressionDescriptor{
                    name="velocity (curve)",
                    abbr=VELC,
                    type=UExpressionType.Curve,
                    min=0,
                    max=200,
                    defaultValue=100,
                    isFlag=false,
                },
                //energy
                new UExpressionDescriptor{
                    name="energy (curve)",
                    abbr=ENE,
                    type=UExpressionType.Curve,
                    min=-100,
                    max=100,
                    defaultValue=0,
                    isFlag=false,
                },
                //expressiveness
                new UExpressionDescriptor {
                    name = "pitch expressiveness (curve)",
                    abbr = PEXP,
                    type = UExpressionType.Curve,
                    min = 0,
                    max = 100,
                    defaultValue = 100,
                    isFlag = false
                },
            };
            //speakers
            var dsSinger = singer as DiffSingerSinger;
            if(dsSinger!=null && dsSinger.dsConfig.speakers != null) {
                result.AddRange(Enumerable.Zip(
                    dsSinger.Subbanks,
                    Enumerable.Range(1, dsSinger.Subbanks.Count),
                    (subbank,index)=>new UExpressionDescriptor {
                        name=$"voice color {subbank.Color}",
                        abbr=VoiceColorHeader+index.ToString("D2"),
                        type=UExpressionType.Curve,
                        min=0,
                        max=100,
                        defaultValue=0,
                        isFlag=false,
                    }));
            }

            return result.ToArray();
        }

        public override string ToString() => Renderers.DIFFSINGER;
    }
}
