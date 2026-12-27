using System.Text.Json.Serialization;
using MediaBrowser.Model.Plugins;
using WhisperSubs.Controller;

namespace WhisperSubs.Configuration
{
    public class PluginConfiguration : BasePluginConfiguration
    {
        public string WhisperModelPath { get; set; } = "";
        public string WhisperBinaryPath { get; set; } = "";

        /// <summary>
        /// The whisper-cli binary variant that was actually downloaded and validated (e.g. "vulkan",
        /// "vulkan-noavx", "cpu", "noavx"). Persisted so the setup page re-offers the installed variant
        /// instead of silently re-defaulting the dropdown to the GPU recommendation on every load,
        /// which could overwrite a deliberately-chosen compatibility build. (Issue #95 follow-up.)
        /// </summary>
        public string WhisperBinaryVariant { get; set; } = "";

        /// <summary>
        /// Set when the last whisper-cli download fell back to another build: which build was chosen, why
        /// it did not work here, and what was installed instead. Empty after a download without a fallback.
        /// </summary>
        public string WhisperBinaryFallbackNote { get; set; } = "";

        /// <summary>
        /// The plugin version whose release the installed whisper-cli was downloaded from. The download
        /// URL is version-pinned, so a binary keeps whatever the release that fetched it contained: the
        /// setup check only looks for a file on disk and would never notice a later release replacing a
        /// broken build (issue #165 shipped a ROCm binary compiled for the CI runner's own CPU). Empty
        /// for a manually installed binary or one downloaded before this was recorded.
        /// </summary>
        public string WhisperBinaryVersion { get; set; } = "";

        public bool EnableAutoGeneration { get; set; } = false;

        /// <summary>
        /// Default language for subtitle generation.
        /// "auto" = detect from audio stream metadata, fall back to whisper auto-detection.
        /// Any ISO 639-1 code (e.g. "es", "en", "fr") forces that language.
        /// </summary>
        public string DefaultLanguage { get; set; } = "auto";

        /// <summary>
        /// When <see cref="DefaultLanguage"/> is "auto" and a file has multiple audio languages, controls
        /// whether every audio-track language is transcribed (<see cref="AudioLanguageSelection.All"/>,
        /// default — one <c>.&lt;lang&gt;.generated.srt</c> per language) or only the primary/default audio
        /// track (<see cref="AudioLanguageSelection.PrimaryOnly"/>). Default All preserves existing behavior,
        /// so an upgrade never changes what an install already produces. Has no effect when a specific
        /// language is set (already one language) or when no audio language tags are found (a single whisper
        /// auto-detect pass). Does not affect the English translation pass.
        /// </summary>
        public AudioLanguageSelection AudioLanguageSelection { get; set; } = AudioLanguageSelection.All;

        /// <summary>
        /// Controls whether to generate full subtitles, forced-only subtitles, or both.
        /// </summary>
        [JsonConverter(typeof(SubtitleModeConverter))]
        public SubtitleMode SubtitleMode { get; set; } = SubtitleMode.Full;

        /// <summary>
        /// When enabled, music libraries are scanned and audio tracks receive
        /// .lrc lyrics files generated via whisper transcription.
        /// Experimental: whisper models are optimized for speech, not singing.
        /// </summary>
        public bool EnableLyricsGeneration { get; set; } = false;

        /// <summary>
        /// When enabled, generates English subtitles via whisper's --translate flag
        /// for media that lacks an English audio track.
        /// Only applies when SubtitleMode includes Full subtitles.
        /// </summary>
        public bool EnableTranslation { get; set; } = false;

        /// <summary>
        /// Number of threads for whisper.cpp inference. 0 = whisper default (4).
        /// Higher values use more CPU cores for faster transcription.
        /// </summary>
        public int WhisperThreadCount { get; set; } = 0;

        /// <summary>
        /// Optional URL of an OpenAI-compatible Whisper API server (e.g. faster-whisper-server/Speaches).
        /// When set, audio is sent to this endpoint instead of running whisper-cli locally.
        /// Example: http://192.168.1.100:8000
        /// </summary>
        public string RemoteWhisperApiUrl { get; set; } = "";

        /// <summary>
        /// Model name to request from the remote API.
        /// For Speaches/faster-whisper-server: a Hugging Face model ID (e.g. "Systran/faster-whisper-large-v3").
        /// For OpenAI: "whisper-1".
        /// </summary>
        public string RemoteWhisperModel { get; set; } = "Systran/faster-whisper-large-v3";

        /// <summary>
        /// Optional API key for the remote Whisper API. When set, the value is
        /// sent as `Authorization: Bearer &lt;key&gt;` on every request. Required by
        /// OpenAI-compatible servers that gate access (OpenAI, hosted Speaches,
        /// pfrankov/whisper-server when configured with auth, etc.). Leave
        /// empty for unauthenticated local servers.
        /// </summary>
        public string RemoteWhisperApiKey { get; set; } = "";

        /// <summary>
        /// When enabled, subtitle generation pauses while any user is actively
        /// playing media and resumes automatically when playback stops.
        /// </summary>
        public bool PauseOnPlayback { get; set; } = false;

        /// <summary>
        /// Extra arguments appended to every whisper-cli invocation (space-separated).
        /// Only applies to local whisper-cli, not the remote API.
        /// Example: --max-len 47 --split-on-word
        /// </summary>
        public string CustomWhisperArgs { get; set; } = "";

        /// <summary>
        /// Maximum characters per subtitle cue, emitted as whisper-cli's <c>--max-len</c> (paired with
        /// <c>--split-on-word</c> so a cap never breaks mid-word). 0 (the default) leaves whisper.cpp's
        /// own default of 0 = unlimited, so existing installs are byte-identical. Canary translations
        /// run by the local crispasr use 42 when this is 0, or 84 for Cyrillic and Greek targets because
        /// crispasr counts bytes (<see cref="Providers.CanaryProvider.MaxLineLengthFor"/>).
        /// <para>
        /// Why this exists: whisper.cpp applies NO character cap of its own, so when the model fails to
        /// punctuate (the documented "no-punctuation mode"), a whole utterance lands in one enormous
        /// cue — the run-on wall of text reported in issue #151. Broadcast subtitling caps a line near
        /// 42 characters; 47 is whisper.cpp's own documented example.
        /// </para>
        /// A <c>--max-len</c> in <see cref="CustomWhisperArgs"/> supersedes this (custom args are
        /// appended last and whisper-cli takes the last value), matching the VAD-tuning precedent.
        /// Local whisper-cli and local crispasr only — a remote/worker endpoint, a CrispASR server included,
        /// owns its own segmentation.
        /// </summary>
        public int SubtitleMaxLineLength { get; set; } = 0;

        /// <summary>
        /// When enabled, subtitle start times are snapped forward to detected speech onsets
        /// so a subtitle no longer appears during the silence before its line is spoken.
        /// whisper.cpp emits gapless segments (next.start == prev.end); this re-introduces
        /// the natural gaps using FFmpeg silence detection over the locally extracted audio.
        /// Applies to local whisper-cli and timestamped remote/worker output.
        ///
        /// Note: this is the older energy-based fallback. When <see cref="EnableVad"/> is on
        /// (the default) this FFmpeg pass is skipped, because native VAD usually handles speech-onset
        /// gaps — unless <see cref="AlignSubtitlesToSpeechWithVad"/> opts back into running it on top.
        /// </summary>
        public bool AlignSubtitlesToSpeech { get; set; } = true;

        /// <summary>
        /// When enabled, also runs the <see cref="AlignSubtitlesToSpeech"/> forward-snap (FFmpeg
        /// silence detection) even when <see cref="EnableVad"/> is on. Native VAD improves
        /// transcription but does not always correct whisper's tendency to start a cue slightly
        /// before speech, so on some content lines still appear early. Enabling this layers the
        /// forward-snap on top of VAD — it only ever moves an early cue later, never earlier.
        /// Off by default (the energy-based detector can be unreliable on some material); requires
        /// <see cref="AlignSubtitlesToSpeech"/> to be on. Also enables the pass for remote/worker
        /// output, whose timestamping is treated as provider-owned. (Issues #78 and #139.)
        /// </summary>
        public bool AlignSubtitlesToSpeechWithVad { get; set; } = false;

        /// <summary>
        /// When enabled, whisper-cli runs with native Silero Voice Activity Detection
        /// (<c>--vad</c>), which makes the emitted subtitles start at real speech onset instead
        /// of during the preceding silence (whisper.cpp otherwise chains segments gaplessly).
        /// Requires the Silero VAD model, which the plugin auto-downloads. Local whisper-cli only.
        /// </summary>
        public bool EnableVad { get; set; } = true;

        /// <summary>
        /// Filesystem path to the Silero VAD ggml model. Auto-set to the last downloaded model's path,
        /// so since issue #105 this reflects "the last model written to disk", not necessarily the
        /// active version — <see cref="VadModelVersion"/> drives selection and the resolver ignores an
        /// auto-written path inside the managed vad/ dir. It may still be pointed at a custom Silero VAD
        /// ggml file OUTSIDE that dir, which is treated as an explicit external override and takes
        /// precedence over <see cref="VadModelVersion"/>. When empty, the plugin uses its default vad/
        /// data directory and downloads the selected model on first use if missing.
        /// </summary>
        public string VadModelPath { get; set; } = "";

        /// <summary>
        /// Which Silero VAD model to use, by selection key (see <c>ModelCatalog.VadModels</c>):
        /// "v5.1.2" (default) or "v6.2.0". Empty or unknown falls back to the default (v5.1.2), so
        /// existing installs keep their current model and timing on upgrade. Selecting a different
        /// version downloads it on the next run. Local whisper-cli only. (Issue #105.)
        /// </summary>
        public string VadModelVersion { get; set; } = "";

        // ── Native VAD tuning (issue #105) ──
        // Each parameter maps to a whisper-cli --vad-* flag. The negative sentinel means "unset — let
        // whisper.cpp use its built-in default", so the default configuration emits NO --vad tuning
        // flags and produces the exact same command line as before this feature. Only applies when
        // EnableVad is on; a matching flag placed in CustomWhisperArgs supersedes these (appended last).

        /// <summary>VAD speech-probability threshold (whisper default 0.5). -1 = use whisper's default.</summary>
        public float VadThreshold { get; set; } = -1f;

        /// <summary>Minimum speech segment length in ms; shorter segments are dropped (whisper default 250). -1 = default.</summary>
        public int VadMinSpeechDurationMs { get; set; } = -1;

        /// <summary>Minimum silence in ms that splits two speech segments (whisper default 100). -1 = default.</summary>
        public int VadMinSilenceDurationMs { get; set; } = -1;

        /// <summary>Maximum speech segment length in seconds; longer ones auto-split (whisper default unlimited). Any value &lt;= 0 (default -1) leaves it unlimited — 0 is not a meaningful cap, so it is treated as unset like the negative sentinel.</summary>
        public float VadMaxSpeechDurationS { get; set; } = -1f;

        /// <summary>Padding in ms added to each side of a speech segment (whisper default 30). -1 = default.</summary>
        public int VadSpeechPadMs { get; set; } = -1;

        /// <summary>Audio overlap in seconds carried between consecutive segments (whisper default 0.1). -1 = default.</summary>
        public float VadSamplesOverlap { get; set; } = -1f;

        /// <summary>
        /// When enabled, compensates for a container audio start-time offset (the audio stream
        /// not starting at 0:00) by shifting all subtitle timestamps forward by that offset,
        /// keeping subtitles in sync with playback. Applies to local and timestamped remote output.
        /// </summary>
        public bool CompensateAudioOffset { get; set; } = true;

        /// <summary>
        /// When enabled (default), the auto-generation task skips media that already has a usable
        /// subtitle satisfying its need — for the translation pass, an existing English subtitle
        /// track (embedded or external) counts as already-translated. Prevents needlessly
        /// transcribing/translating media that is already subtitled. (Issue #82.)
        /// </summary>
        public bool SkipIfSubtitleExists { get; set; } = true;

        /// <summary>
        /// When enabled (default), FORCED subtitle tracks do NOT count as satisfying the
        /// subtitle need (a forced track only covers foreign-dialogue inserts, not full dialogue).
        /// Feeds the <see cref="SkipIfSubtitleExists"/> decision.
        /// </summary>
        public bool IgnoreForcedSubtitles { get; set; } = true;

        /// <summary>
        /// Each version may fill a missing subtitle from another encode of the same cut.
        /// </summary>
        public bool ShareSubtitlesAcrossSameCutVersions { get; set; } = true;

        /// <summary>
        /// Whether the auto-generation task transcribes each title in its own spoken (audio)
        /// language — e.g. a Korean film gets Korean subtitles, an English film gets English.
        /// This is the primary "generate subtitles" switch. Default true. An English subtitle for
        /// non-English audio is a separate concern handled by <see cref="EnableTranslation"/>.
        /// (Issue #83.) A manual single-item "Generate" always transcribes regardless.
        /// </summary>
        public bool GenerateOriginalLanguageSubtitles { get; set; } = true;

        /// <summary>
        /// When enabled, image-based subtitle tracks (PGS/VOBSUB) count as an existing usable
        /// subtitle for the skip decision. Default false: image subs are not text and can't be
        /// searched/edited, so by default the plugin still generates a text subtitle. (Issue #83.)
        /// </summary>
        public bool CountImageSubtitlesAsPresent { get; set; } = false;

        /// <summary>
        /// The brand label written into the plugin's own subtitle filenames (via the
        /// <c>{label}</c> token in <see cref="SubtitleFilenameTemplate"/>). With the brand-first
        /// default template it sits right after the language code, so it becomes the Jellyfin
        /// subtitle picker's Title AND the ownership marker (<c>.WhisperSubs.</c>) used to recognise
        /// the plugin's own sidecars. Pick a distinctive value — it is matched as a substring.
        /// Default <c>"WhisperSubs"</c>. See <see cref="Controller.SubtitleNaming"/>.
        /// </summary>
        public string SubtitleLabel { get; set; } = "WhisperSubs";

        /// <summary>
        /// Template for the plugin's subtitle filenames (without extension). Tokens: <c>{name}</c>
        /// (media filename, opaque — its dots are preserved), <c>{lang}</c> (language code),
        /// <c>{label}</c> (see <see cref="SubtitleLabel"/>), <c>{.type}</c> (<c>.translated</c>/<c>.forced</c>
        /// when applicable, else empty), and <c>{type}</c> (the bare type). Must contain <c>{name}</c>,
        /// <c>{lang}</c> and <c>{label}</c>; an invalid template falls back to the default at use time.
        /// Brand-first default <c>{name}.{lang}.{label}{.type}</c> makes the label the picker Title.
        /// See <see cref="Controller.SubtitleNaming"/>.
        /// </summary>
        public string SubtitleFilenameTemplate { get; set; } = "{name}.{lang}.{label}{.type}";

        /// <summary>
        /// Issue #110: cache the per-item "already has subtitles" verdict so repeat scheduled runs skip
        /// the filesystem re-check for unchanged items (a large library can otherwise take many minutes
        /// just to re-confirm existing subtitles every run). The cache keys on the item's change token
        /// (Jellyfin <c>DateLastSaved</c>) plus a signature of the skip-related settings, so any content
        /// or config change re-checks that item. Scheduled task only.
        /// </summary>
        public bool CacheSkippedItems { get; set; } = true;

        /// <summary>
        /// Backstop for <see cref="CacheSkippedItems"/>: re-verify a cached "complete" item after this
        /// many days even if its change token is unchanged, so a subtitle deleted OUTSIDE Jellyfin
        /// (which does not bump the token until a library scan) is eventually re-generated. 0 disables
        /// the time backstop (rely purely on the change token). Default 30.
        /// </summary>
        public int SkipCacheExpiryDays { get; set; } = 30;

        /// <summary>
        /// Seconds of audio (from each chunk's start) sent for language DETECTION only; 0 = whole
        /// chunk. Detection needs only a short window, so bounding it avoids slow/runaway decodes on
        /// long/noisy chunks without affecting final subtitle quality (confirmed-foreign segments are
        /// still transcribed in full). Default 30 — matches whisper's own ~30s language-detection
        /// window, so detection recall is preserved while still capping oversized chunks.
        /// </summary>
        public int LanguageDetectionSampleSeconds { get; set; } = 30;

        /// <summary>
        /// Detect each chunk's language with the transcription model (for example large-v3) instead of the
        /// small detection model (ggml-base). Measured on 358 labelled library chunks (2026-10-09): large-v3
        /// named the right language for 86.6% (96.0% leaving out Catalan and Galician), ggml-base for 79.6%,
        /// and ggml-base called 9 of 37 Spanish chunks foreign against 3 for large-v3. It costs time: about
        /// 13 s per chunk on 16 CPU threads against about 1.3 s, so a film's forced pass spends tens of minutes
        /// on detection. Default false, the small model.
        /// </summary>
        public bool DetectLanguageWithTranscriptionModel { get; set; } = false;

        /// <summary>
        /// A Whisper model file for language detection instead of the managed small model, for example a
        /// multilingual ggml-small.bin. Empty (default) uses the managed ggml-base.bin. Ignored while
        /// <see cref="DetectLanguageWithTranscriptionModel"/> is on. A path that does not exist falls back to
        /// the managed small model, with a warning in the log.
        /// </summary>
        public string DetectionModelPath { get; set; } = "";

        /// <summary>
        /// Where language detection runs: Auto (default) runs it on the GPU after a self-check on a short
        /// English clip, and on the CPU when the check fails; Gpu skips the check; Cpu always passes --no-gpu.
        /// </summary>
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public DetectionDevice DetectionDevice { get; set; } = DetectionDevice.Auto;

        /// <summary>
        /// CPU threads for a detection run. 0 (default) = automatic: 4 for the small model, the Whisper
        /// thread count for the transcription model.
        /// </summary>
        public int DetectionThreadCount { get; set; } = 0;

        /// <summary>
        /// How sure detection must be before a forced-subtitle stretch counts as foreign, 0 to 1. Default 0.3.
        /// Higher leaves out more uncertain stretches; lower catches more and lets more wrong ones in.
        /// </summary>
        public float ForcedLanguageMinProbability { get; set; } = 0.3f;

        /// <summary>Stretches sent to one whisper-cli detection run, 1 to 64. Default 32.</summary>
        public int DetectionBatchSize { get; set; } = 32;

        /// <summary>The longest one stretch may take in a detection run before the run is stopped, in seconds, 30 to 3600. Default 300.</summary>
        public int DetectionTimeoutSeconds { get; set; } = 300;

        /// <summary>
        /// Which Vulkan device whisper.cpp and crispasr use on this server, as a device index ("0", or "0,1"),
        /// passed as GGML_VK_VISIBLE_DEVICES. Empty (default) lets the engine choose (its first GPU).
        /// </summary>
        public string VulkanDevice { get; set; } = "";

        /// <summary>
        /// Engine processes with a full model (Whisper transcription or translation, Qwen3-ASR, Canary,
        /// detection on the transcription model) allowed at once on this server, 1 to 8. Default 1. Each
        /// takes several GB: large-v3 on Vulkan about 6.2 GB, crispasr Qwen3-ASR with its aligner about 5.6 GB.
        /// </summary>
        public int MaxFullModelEngines { get; set; } = 1;

        /// <summary>
        /// Lets a detection run on the small model (about 0.6 GB) run beside the full-model engines. Default
        /// true. Off, it queues with them.
        /// </summary>
        public bool AllowDetectionBesideFullModel { get; set; } = true;

        /// <summary>
        /// What a forced line in a language Qwen3-ASR cannot transcribe gets on a Qwen3-ASR title: Whisper
        /// (default) transcribes it with this server's Whisper model; Skip leaves it out.
        /// </summary>
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public UncoveredForcedLineAction UncoveredForcedLines { get; set; } = UncoveredForcedLineAction.Whisper;

        /// <summary>
        /// On a title whose primary language is English, translate its foreign lines into English for the
        /// forced subtitle. Default true. Off, they are written in their own language.
        /// </summary>
        public bool TranslateForcedLinesToEnglish { get; set; } = true;

        /// <summary>Seconds of audio per pass when this server's Qwen3-ASR transcribes, 60 to 7200. Default 600.</summary>
        public int LocalQwen3WindowSeconds { get; set; } = 600;

        /// <summary>
        /// Remove this plugin's temp files left by jobs a Jellyfin restart killed, when the task starts.
        /// Default true.
        /// </summary>
        public bool CleanTempLeftoversAtStart { get; set; } = true;

        /// <summary>
        /// With <see cref="PauseOnPlayback"/> on, also suspend what a remote worker's job runs on this server
        /// (audio extraction, language detection) during playback. Default true. Off, remote jobs run through.
        /// </summary>
        public bool SuspendRemoteJobsDuringPlayback { get; set; } = true;

        public List<string> EnabledLibraries { get; set; } = new List<string>();

        // ── Subtitle request queue & named-tier priority (issue #112) ──────────────
        // The whole user-request path is OFF by default: an admin who never enables it keeps today's
        // exact admin-only behaviour, so an auto-update never changes an existing server. Tiers are
        // named labels (Critical > High > Medium > Low > Background) and the requester→tier mapping is
        // fully configurable; the tier of a job is ALWAYS assigned server-side from the requester's
        // role, never sent by the client.

        /// <summary>
        /// Master switch. When true, non-admin users may request subtitles from the item UI (gated by
        /// approval, quota and de-dup below). Default false — existing installs stay admin-only.
        /// </summary>
        public bool AllowUserRequests { get; set; } = false;

        /// <summary>
        /// When true, a user request is enqueued immediately at <see cref="UserRequestTier"/>. When
        /// false (default), it lands as Pending and spends no CPU until an admin approves it — the
        /// safe default. Flip this on for a trusted server where requests should "just enqueue below me".
        /// </summary>
        public bool AutoApproveUserRequests { get; set; } = false;

        /// <summary>Priority tier assigned to an ADMIN Generate / Generate-all request. Default High.</summary>
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public PriorityTier AdminRequestTier { get; set; } = PriorityTier.High;

        /// <summary>Priority tier assigned to a USER request. Default Medium (below the admin tier).</summary>
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public PriorityTier UserRequestTier { get; set; } = PriorityTier.Medium;

        /// <summary>
        /// Priority tier of the background auto-generation sweep (informational). The sweep runs
        /// whenever the request queue is idle — i.e. effectively the lowest priority. Default Background.
        /// </summary>
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public PriorityTier BackgroundSweepTier { get; set; } = PriorityTier.Background;

        /// <summary>Max user requests per rolling window (see <see cref="UserRequestQuotaWindowHours"/>). 0 = unlimited. Default 5.</summary>
        public int UserRequestDailyQuota { get; set; } = 5;

        /// <summary>Rolling quota window in hours for <see cref="UserRequestDailyQuota"/>. Default 24.</summary>
        public int UserRequestQuotaWindowHours { get; set; } = 24;

        /// <summary>Max simultaneously-active (pending + queued) requests a single user may have. 0 = unlimited. Default 3.</summary>
        public int UserRequestActiveCap { get; set; } = 3;

        /// <summary>Safety cap on how many leaf items a single user request may expand to (a season/show fan-out). Default 200.</summary>
        public int UserRequestMaxItemsPerRequest { get; set; } = 200;

        /// <summary>Global cap on total user-originated requests that are pending or queued at once. 0 = unlimited. Default 500.</summary>
        public int UserRequestGlobalCap { get; set; } = 500;

        // ── Remote/worker call resilience (v4.0) ─────────────────────────────
        // Every remote transcription call is bounded by a deadline derived from the audio length, instead
        // of the old fixed 30-minute HttpClient.Timeout that let an unreachable endpoint pile up into a
        // multi-day stuck task. See TranscriptionTimeout.Compute.

        /// <summary>
        /// Upper bound on how much slower than real-time a remote worker may run before a single call is
        /// presumed hung and cancelled. Per-call deadline = audio-length × this factor (clamped). A
        /// slow-but-working pass is never cut off; a dead endpoint is. Default 6.
        /// </summary>
        public double JobTimeoutRealtimeFactor { get; set; } = 6.0;

        /// <summary>Floor for the per-call deadline in seconds, so a tiny detection chunk still gets a sane minimum. Default 60.</summary>
        public int JobMinTimeoutSeconds { get; set; } = 60;

        /// <summary>Absolute cap for the per-call deadline in hours — a genuinely long film's worst case still fits under it. Default 12.</summary>
        public int JobMaxTimeoutHours { get; set; } = 12;

        /// <summary>
        /// How many times a killed (task stopped / Jellyfin restart) or failed transcription job is
        /// automatically re-queued before the plugin gives up on it. The job is re-queued at its original
        /// priority tier, and the counter survives a restart (persisted to queue.json). 0 disables
        /// auto-retry entirely — a killed/failed job is dropped exactly as before this feature, so the
        /// behaviour is fully opt-out-able. Default 3. (whisper-subs-1t0.)
        /// </summary>
        public int JobMaxRetries { get; set; } = 3;

        /// <summary>
        /// Wall-clock cap on a single sweep of the Generate Subtitles task, in hours. The per-call
        /// deadlines above bound one transcription; nothing bounded the sweep itself, so a large library
        /// could keep the task running deep into the day, holding a database connection and saturating
        /// disk I/O the whole time. When the cap is reached the sweep stops cleanly between items:
        /// finished work is kept, the skip cache is persisted, and the next scheduled run resumes from
        /// where this one stopped. 0 = unlimited (the behaviour before this setting). Default 6.
        /// </summary>
        public int TaskMaxRuntimeHours { get; set; } = 6;

        // ── Worker pool (v4.0; power-user feature, empty by default) ─────────
        // Simple by default: a normal single-server install leaves Workers empty and EnableLocalWorker on,
        // so the plugin behaves exactly as today (the host's own whisper, one job at a time). Power users
        // add extra OpenAI-compatible endpoints below to transcribe in parallel across machines.

        /// <summary>
        /// Extra OpenAI-compatible transcription workers to pool alongside the local one. EMPTY for the
        /// common single-server install. Power users add a second box, a NAS, or a cloud endpoint here.
        /// </summary>
        public List<WhisperWorker> Workers { get; set; } = new List<WhisperWorker>();

        /// <summary>
        /// Whether the Jellyfin host's own local whisper participates as a worker. Default true (the normal
        /// case). Set false to transcribe ONLY on the configured remote workers — e.g. a weak NAS offloading
        /// entirely to a beefier box (the pre-v4 behaviour when only a single remote URL was set).
        /// </summary>
        public bool EnableLocalWorker { get; set; } = true;

        /// <summary>
        /// Titles a remote worker is given per request it serves at once (its Max concurrency). Each title
        /// spends minutes on this server first (audio extraction, language detection), and with 1 the worker
        /// waits through all of it. With 2, the next title is prepared here while the worker transcribes the
        /// current one; the worker still never receives more than Max concurrency requests together. 1 to 4,
        /// default 1 (one title per request slot, the behaviour before this setting). The host's own worker
        /// is not affected.
        /// </summary>
        public int RemoteTitlesPerRequestSlot { get; set; } = 1;

        // ── Vocal separation (issue: separate vocals from background noise/music) ───────────
        // Runs BSRoformer.cpp (https://github.com/chenmozhijin/BSRoformer.cpp) as a standalone binary,
        // after audio extraction and before VAD/transcription, so whisper transcribes an isolated vocal
        // track instead of the full mix. Off by default: an unconfigured install behaves exactly as
        // before, and the binary/model are auto-downloaded from the setup page like whisper-cli/models.

        /// <summary>
        /// Master switch. When enabled, extracted audio is passed through BSRoformer.cpp to isolate
        /// vocals from music/background noise before VAD and transcription. Default false — an
        /// unconfigured install transcribes the original mix exactly as before this feature. If the
        /// binary or model is missing, or separation fails for any reason, generation falls back to the
        /// original (unseparated) audio rather than failing the job.
        /// </summary>
        public bool EnableVocalSeparation { get; set; } = false;

        /// <summary>Filesystem path to the bs_roformer-cli binary. Auto-set after a successful download.</summary>
        public string VocalSeparationBinaryPath { get; set; } = "";

        /// <summary>
        /// The BSRoformer.cpp binary variant that was actually downloaded and validated (e.g. "cpu",
        /// "vulkan", "cuda12"). Persisted so the setup page re-offers the installed variant instead of
        /// re-defaulting to the GPU recommendation on every load.
        /// </summary>
        public string VocalSeparationBinaryVariant { get; set; } = "";

        /// <summary>
        /// Set when the last bs_roformer-cli download fell back to another build: which build was chosen, why
        /// it did not work here, and what was installed instead. Empty after a download without a fallback.
        /// </summary>
        public string VocalSeparationBinaryFallbackNote { get; set; } = "";

        /// <summary>Filesystem path to the downloaded GGUF vocal-separation model. Auto-set after download.</summary>
        public string VocalSeparationModelPath { get; set; } = "";

        /// <summary>
        /// Which <see cref="Setup.RoformerModelCatalog"/> quantization was downloaded (e.g. "q8_0").
        /// Empty/unknown falls back to the catalog default. Informational — the resolved
        /// <see cref="VocalSeparationModelPath"/> is what is actually used.
        /// </summary>
        public string VocalSeparationModelQuant { get; set; } = "";

        /// <summary>
        /// BSRoformer.cpp <c>--overlap</c>. 0 = model default. Values ≥ 1 are passed through.
        /// </summary>
        public int VocalSeparationOverlap { get; set; } = 0;

        /// <summary>
        /// BSRoformer.cpp <c>--chunk-size</c> in samples at 44.1 kHz. -1 = model default.
        /// </summary>
        public int VocalSeparationChunkSize { get; set; } = -1;

        // ── Non-English translation targets (CrispASR + NVIDIA Canary) ───────────────────────
        // Whisper translates only into English. Canary translates English audio into 24 European
        // languages; it runs through a plugin-managed crispasr binary. Empty target list = the
        // translation pass behaves exactly as before this feature.

        /// <summary>
        /// Extra translation targets besides English (ISO 639-1 codes from
        /// <see cref="Setup.CanaryCatalog.Targets"/>). Only titles with English audio can be
        /// translated into them. Empty (default) keeps today's English-only behaviour.
        /// </summary>
        public List<string> TranslationTargetLanguages { get; set; } = new List<string>();

        /// <summary>Filesystem path to the crispasr binary. Set by the setup service after a validated install; manual override allowed.</summary>
        public string CrispAsrBinaryPath { get; set; } = "";

        /// <summary>The CrispASR variant that was installed (e.g. "cpu", "vulkan"), re-offered on the setup page.</summary>
        public string CrispAsrBinaryVariant { get; set; } = "";

        /// <summary>
        /// Set when the last crispasr download fell back to another build: which build was chosen, why
        /// it did not work here, and what was installed instead. Empty after a download without a fallback.
        /// </summary>
        public string CrispAsrBinaryFallbackNote { get; set; } = "";

        /// <summary>The pinned upstream CrispASR tag the installed binary came from.</summary>
        public string CrispAsrBinaryVersion { get; set; } = "";

        /// <summary>Filesystem path to the active Canary GGUF model. Set after download.</summary>
        public string CanaryModelPath { get; set; } = "";

        /// <summary>crispasr <c>-t N</c>. 0 = the engine's own default.</summary>
        public int CrispAsrThreadCount { get; set; } = 0;

        // ── Transcription engine (whisper-cli, or Qwen3-ASR through CrispASR) ────────────────
        // Whole-title transcription on this server runs on whisper-cli unless the admin picks
        // Qwen3-ASR, which uses the same crispasr binary as Canary plus its own model. Translation
        // into English and language detection stay on Whisper either way.

        /// <summary>
        /// <c>whisper</c> (default) or <c>qwen3</c> (<see cref="Setup.Qwen3Catalog.EngineKey"/>). Any
        /// other value, or Qwen3-ASR selected with its files missing, behaves as <c>whisper</c>.
        /// </summary>
        public string TranscriptionEngine { get; set; } = Setup.Qwen3Catalog.WhisperEngineKey;

        /// <summary>Filesystem path to the active Qwen3-ASR GGUF model. Set after download; manual override allowed.</summary>
        public string Qwen3ModelPath { get; set; } = "";

        /// <summary>
        /// Filesystem path to the Canary CTC aligner GGUF (<see cref="Setup.Qwen3Catalog.Aligner"/>)
        /// that gives Qwen3-ASR word-accurate cue timing. Empty = VAD timing.
        /// </summary>
        public string Qwen3AlignerModelPath { get; set; } = "";

        /// <summary>
        /// Use the aligner when its file exists and the title's language is one it knows. Off keeps
        /// an installed aligner idle, for admins who prefer the speed.
        /// </summary>
        public bool Qwen3UseAligner { get; set; } = true;

        public PluginConfiguration()
        {
        }
    }
}
