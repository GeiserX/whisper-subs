using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using WhisperSubs.Configuration;
using WhisperSubs.Controller.Workers;
using WhisperSubs.Providers;
using WhisperSubs.Setup;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using Microsoft.Extensions.Logging;

namespace WhisperSubs.Controller
{
    public class SubtitleManager
    {
        private readonly ILibraryManager _libraryManager;
        private readonly ILogger<SubtitleManager> _logger;
        private static readonly SemaphoreSlim VocalSeparationGate = new(1, 1);
        private static readonly SemaphoreSlim MirrorGate = new(1, 1);

        public SubtitleManager(ILibraryManager libraryManager, ILogger<SubtitleManager> logger)
        {
            _libraryManager = libraryManager;
            _logger = logger;
        }

        // ── Atomic sidecar writes (v4.0 resilience) ──────────────────────────
        // Write to a temp file then rename over the target, so a crash or torn write can never leave a
        // truncated .srt/.lrc that the resume-parser (which reads the file's last timestamp) misreads, and
        // a reader never observes a half-written file. Rename is atomic on the same filesystem.
        [ExcludeFromCodeCoverage(Justification = "Filesystem I/O")]
        private static async Task WriteTextAtomicAsync(string path, string content, CancellationToken cancellationToken)
        {
            // Unique temp name so two workers writing the SAME sidecar to a shared filesystem never collide
            // on one .tmp (a torn write, or a FileNotFound on the loser's rename). Serialized with
            // MirrorGate so a concurrent same-cut mirror cannot replace a freshly committed direct write.
            // Best-effort cleanup so a mid-write crash leaves no orphan .tmp behind.
            await MirrorGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(tmp, content, cancellationToken).ConfigureAwait(false);
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best-effort cleanup */ }
                throw;
            }
            finally
            {
                MirrorGate.Release();
            }
        }

        // ── Subtitle save location (issue #101) ──────────────────────────────
        // On a read-only media library, or when the library has "Save subtitles into media folders"
        // turned off, writing the sidecar next to the media fails (or isn't wanted). Mirror Jellyfin's
        // own behaviour: fall back to the item's internal metadata path (e.g. /config/metadata/library/
        // aa/<guid>/), which Jellyfin's MediaInfoResolver scans for external subtitles (matched by the
        // video's base filename) just like a media-adjacent sidecar — the same place OpenSubtitles lands
        // for read-only libraries.

        /// <summary>
        /// Pure: chooses the directory a subtitle should be written to. Save next to the media only
        /// when the library opts in (<paramref name="saveWithMedia"/>) AND that folder is writable;
        /// otherwise use Jellyfin's internal metadata path. An empty metadata path falls back to media
        /// so we never return an empty directory. (Issue #101.)
        /// </summary>
        internal static string ChooseSubtitleDirectory(string mediaDirectory, string internalMetadataPath, bool saveWithMedia, bool mediaDirectoryWritable)
        {
            if (saveWithMedia && mediaDirectoryWritable) return mediaDirectory;
            return string.IsNullOrEmpty(internalMetadataPath) ? mediaDirectory : internalMetadataPath;
        }

        /// <summary>
        /// Pure: re-homes a media-adjacent path's file name into <paramref name="targetDirectory"/>,
        /// preserving the base name so Jellyfin's video-base-name match still resolves the sidecar.
        /// </summary>
        internal static string RebaseFilename(string mediaAdjacentPath, string targetDirectory)
            => Path.Combine(targetDirectory, Path.GetFileName(mediaAdjacentPath));

        /// <summary>
        /// Pure: the directories a generated artifact for an item may live in — the media folder and
        /// (when distinct/non-empty) the internal metadata path. Read/skip/status sites use this so they
        /// find subtitles wherever the write side put them. (Issue #101.)
        /// </summary>
        internal static IReadOnlyList<string> CandidateArtifactDirectories(string? mediaDirectory, string? internalMetadataPath)
        {
            var dirs = new List<string>();
            if (!string.IsNullOrEmpty(mediaDirectory)) dirs.Add(mediaDirectory!);
            if (!string.IsNullOrEmpty(internalMetadataPath) && !dirs.Contains(internalMetadataPath!, StringComparer.Ordinal))
                dirs.Add(internalMetadataPath!);
            return dirs;
        }

        /// <summary>
        /// Resolves the on-disk path for a generated subtitle sidecar: media-adjacent when the library's
        /// "Save subtitles into media folders" is on and the folder is writable, else the item's internal
        /// metadata path. Keeps the same filename so Jellyfin's base-name match still resolves it. (Issue #101.)
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Reads Jellyfin library options + probes/creates directories")]
        private string ResolveSubtitleSavePath(BaseItem item, string mediaAdjacentPath)
        {
            var mediaDir = Path.GetDirectoryName(mediaAdjacentPath) ?? "";

            bool saveWithMedia;
            try { saveWithMedia = _libraryManager.GetLibraryOptions(item)?.SaveSubtitlesWithMedia ?? true; }
            catch { saveWithMedia = true; }

            string metadataPath;
            try { metadataPath = item.GetInternalMetadataPath() ?? ""; }
            catch (Exception ex) { _logger.LogDebug(ex, "WhisperSubs: could not resolve internal metadata path"); metadataPath = ""; }

            // Only probe writability when it can change the decision (save-with-media on) — otherwise we'd
            // pointlessly touch a temp file in the media folder the user explicitly opted out of.
            var writable = saveWithMedia && IsDirectoryWritable(mediaDir);
            var dir = ChooseSubtitleDirectory(mediaDir, metadataPath, saveWithMedia, writable);

            if (!string.Equals(dir, mediaDir, StringComparison.Ordinal))
            {
                // Don't second-guess the destination on failure — if the metadata dir can't be created,
                // let the subsequent write surface the real error rather than silently writing into the
                // media folder the user opted out of. Log the divert only on a successful create so we
                // don't claim "saving to metadata path" right before the write fails.
                try
                {
                    Directory.CreateDirectory(dir);
                    _logger.LogInformation(
                        "Saving subtitle for {ItemName} to Jellyfin metadata path (media folder read-only or save-with-media off): {Dir}",
                        item.Name, dir);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "WhisperSubs: could not create metadata subtitle dir {Dir}; the save will surface the error", dir);
                }
            }

            return RebaseFilename(mediaAdjacentPath, dir);
        }

        /// <summary>
        /// All directories a generated artifact for <paramref name="item"/> may live in (media folder +
        /// internal metadata path). The read/skip/status counterpart to <see cref="ResolveSubtitleSavePath"/>.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Reads the Jellyfin item's internal metadata path")]
        private static IReadOnlyList<string> GeneratedArtifactDirectories(BaseItem item, string? mediaDirectory)
        {
            string metadataPath;
            try { metadataPath = item.GetInternalMetadataPath() ?? ""; }
            catch { metadataPath = ""; }
            return CandidateArtifactDirectories(mediaDirectory, metadataPath);
        }

        /// <summary>
        /// Globs a generated-subtitle pattern across BOTH the media folder and the item's metadata path,
        /// so skip/status checks find subtitles wherever the write side saved them. (Issue #101.)
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Filesystem enumeration")]
        internal static IReadOnlyList<string> FindGeneratedFiles(BaseItem item, string? mediaDirectory, string searchPattern)
        {
            var files = new List<string>();
            foreach (var d in GeneratedArtifactDirectories(item, mediaDirectory))
            {
                try { if (Directory.Exists(d)) files.AddRange(MediaFolder.GetFiles(d, searchPattern)); }
                catch { /* unreadable directory — skip */ }
            }
            return files;
        }

        /// <summary>
        /// True if a generated artifact with this media-adjacent path's file name exists in EITHER the
        /// media folder or the item's metadata path. (Issue #101.)
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Filesystem existence checks")]
        internal static bool GeneratedFileExists(BaseItem item, string mediaAdjacentPath)
        {
            var fileName = Path.GetFileName(mediaAdjacentPath);
            foreach (var d in GeneratedArtifactDirectories(item, Path.GetDirectoryName(mediaAdjacentPath)))
            {
                try { if (File.Exists(Path.Combine(d, fileName))) return true; }
                catch { /* ignore */ }
            }
            return false;
        }

        /// <summary>Best-effort writability probe: create then delete a temp file in the directory.</summary>
        [ExcludeFromCodeCoverage(Justification = "Probes the filesystem")]
        private static bool IsDirectoryWritable(string directory)
        {
            if (string.IsNullOrEmpty(directory)) return false;
            var probe = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".whispersubs.tmp");
            try
            {
                using (File.Create(probe)) { }
                File.Delete(probe);
                return true;
            }
            catch
            {
                try { if (File.Exists(probe)) File.Delete(probe); } catch { /* best effort */ }
                return false;
            }
        }

        /// <param name="force">When true (an explicit manual request), the "skip if a usable
        /// subtitle already exists" checks (#82) are bypassed so the user always gets fresh
        /// generation. The scheduled/auto path passes false. Resume/idempotency skips on the
        /// plugin's own partial output are unaffected.</param>
        [ExcludeFromCodeCoverage(Justification = "Orchestrates external processes (FFmpeg, whisper) and Jellyfin plugin APIs")]
        /// <param name="targetEngines">Where each Canary translation target gets its engine: the worker
        /// pool when the item runs on a leased worker, or null for a local crispasr install only.</param>
        public async Task GenerateSubtitleAsync(BaseItem item, ISubtitleProvider provider, string language, CancellationToken cancellationToken, bool force = false,
            ITranslationTargetEngines? targetEngines = null)
        {
            if (item == null) throw new ArgumentNullException(nameof(item));

            // Route audio items to lyrics generation
            if (item is MediaBrowser.Controller.Entities.Audio.Audio)
            {
                await GenerateLyricsAsync(item, provider, language, cancellationToken);
                return;
            }

            var mediaPath = ResolveMediaPath(item);
            if (mediaPath == null) return;

            var languages = await ResolveLanguagesAsync(mediaPath, language, cancellationToken);

            // Snapshot config once so every gate in this run sees a consistent view, then resolve
            // which passes apply via the pure helper (mode + toggles + force). The config-default
            // idioms (`!= false` = default-on; `== true` = default-off) stay here at the impure edge.
            var config = Plugin.Instance?.Configuration;
            var subtitleMode = config?.SubtitleMode ?? SubtitleMode.Full;
            // What the pool and this item's worker can do: no worker that makes English turns the English
            // pass off (the run logged it once), and a worker that cannot detect per-chunk languages skips
            // the forced pass, so neither fails every title.
            var forcedPossible = DetectsForced(provider);
            var plan = ResolveGenerationPlan(
                subtitleMode,
                generateOriginalLanguage: config?.GenerateOriginalLanguageSubtitles != false,
                enableTranslation: config?.EnableTranslation == true,
                force: force,
                poolTranslates: targetEngines?.ItemsTranslateToEnglish ?? true,
                forcedPossible: forcedPossible);
            if (!forcedPossible && (subtitleMode == SubtitleMode.ForcedOnly || subtitleMode == SubtitleMode.FullAndForced))
            {
                _logger.LogInformation("Skipping forced subtitles for {ItemName}: they need the local Whisper engine to detect each line's language", item.Name);
            }

            // Which audio-track languages the per-track passes below transcribe. PrimaryOnly restricts
            // the "auto" multi-audio case to just the primary/default track; All (default) keeps every
            // detected language. This is a no-op for a specific DefaultLanguage or the no-tags 'auto'
            // fallback (both single-element). NOTE: the translation pass deliberately still sees the FULL
            // `languages` list — it needs a non-English source even when the primary audio track is English.
            var passLanguages = SelectAudioLanguages(
                languages, config?.AudioLanguageSelection ?? AudioLanguageSelection.All);

            var outcomes = new List<(GenerationOutcome Outcome, Exception? Error)>();
            void Record(GenerationOutcome outcome, Exception? error) => outcomes.Add((outcome, error));

            // Log the original-language skip once per item (not once per audio language).
            if (plan.FullPassApplies && !plan.OriginalPassApplies)
            {
                _logger.LogInformation("Skipping original-language subtitles for {ItemName}: original-language subtitles disabled", item.Name);
            }

            if (subtitleMode != SubtitleMode.TranslationOnly)
            {
                foreach (var lang in passLanguages)
                {
                    // Full (original-language transcription) pass.
                    if (plan.OriginalPassApplies)
                    {
                        var (outcome, error) = await GenerateFullSubtitleForLanguageAsync(item, provider, lang, mediaPath, force, cancellationToken, targetEngines: targetEngines);
                        Record(outcome, error);
                    }

                    // Forced subs capture foreign-language inserts; governed by mode, not the toggle.
                    if (plan.ForcedPassApplies)
                    {
                        var (outcome, error) = await GenerateForcedSubtitleAsync(item, provider, lang, mediaPath, cancellationToken);
                        Record(outcome, error);
                    }
                }
            }

            // Translation pass: produce an English subtitle ONLY when the title has no English
            // available. GenerateTranslatedSubtitleAsync already skips when English audio or an
            // existing English subtitle is present, so this naturally fills the gap, not duplicates.
            if (plan.TranslationApplies)
            {
                // English first, exactly as before. Its language probe (if it ran) is kept so the
                // extra targets below reuse it instead of detecting the language a second time.
                var probe = new AudioLanguageProbe();
                var (outcome, error) = await GenerateTranslatedSubtitleAsync(item, provider, mediaPath, languages, force, probe, cancellationToken);
                Record(outcome, error);

                // Then each configured non-English target (none by default, which skips this entirely).
                // The list is read now, when this pass starts, not from the snapshot taken before the long
                // transcription: a target ticked meanwhile is picked up by this item too.
                foreach (var (targetOutcome, targetError) in await GenerateTargetTranslationsAsync(
                    item, provider, mediaPath, language, languages, force, probe, targetEngines,
                    NormalizeTranslationTargets(Plugin.Instance?.Configuration?.TranslationTargetLanguages), explicitRequest: false, cancellationToken))
                {
                    Record(targetOutcome, targetError);
                }
            }

            // If we attempted real work and every attempt failed, surface the failure
            // so the queue/scheduled task report it instead of a false success.
            if (AllAttemptsFailed(outcomes.Select(o => o.Outcome)))
            {
                var attempted = outcomes.Count(o => o.Outcome != GenerationOutcome.Skipped);
                throw new InvalidOperationException(
                    $"Subtitle generation failed for \"{item.Name}\" — all {attempted} attempt(s) failed.",
                    outcomes.FirstOrDefault(o => o.Outcome == GenerationOutcome.Failed).Error);
            }

            // Nothing was made because the title's language is one no engine here covers: the caller records
            // that, so the sweep does not try the title again every night.
            if (NotCoveredOnly(outcomes) is { } notCovered) throw notCovered;

            QueueMetadataRefresh(item);

            if (config?.ShareSubtitlesAcrossSameCutVersions != false && item is Video primaryVideo)
            {
                await MirrorSubtitlesToSameCutAlternatesAsync(primaryVideo, cancellationToken);
            }
        }

        /// <summary>
        /// A translate job: makes one translated subtitle, into <paramref name="target"/>, for one title, and
        /// nothing else. "en" runs the Whisper English pass; any other target runs the Canary target pass.
        /// Reads none of SubtitleMode, EnableTranslation, GenerateOriginalLanguageSubtitles or
        /// TranslationTargetLanguages: the admin or viewer asked for this one target. The audio language comes
        /// from the audio, never from the language setting. Throws <see cref="TranslationNotPossibleException"/>
        /// when the answer can never change (the dispatcher does not retry it), and a plain exception for a run
        /// that failed. A job whose target is already there, or whose audio is already in it, skips.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Orchestrates FFmpeg + whisper/crispasr through the existing passes; planning, route and outcome rules are unit-tested")]
        public async Task TranslateSubtitleAsync(BaseItem item, ISubtitleProvider provider, string target, bool force,
            ITranslationTargetEngines engines, CancellationToken cancellationToken)
        {
            if (item is MediaBrowser.Controller.Entities.Audio.Audio)
            {
                throw new TranslationNotPossibleException($"\"{item.Name}\" is audio; translation applies to video only.");
            }

            var mediaPath = ResolveMediaPath(item)
                ?? throw new TranslationNotPossibleException($"The media file for \"{item.Name}\" was not found.");

            // From the audio, never the language setting.
            var languages = await ResolveLanguagesAsync(mediaPath, "auto", cancellationToken);
            var probe = new AudioLanguageProbe();
            (GenerationOutcome Outcome, Exception? Error) result;
            if (string.Equals(target, "en", StringComparison.OrdinalIgnoreCase))
            {
                if (SkipEnglishTranslation(item, mediaPath, languages, force))
                {
                    // Decided before any worker is taken, and before the engine check: as in the Canary
                    // pass's plan, a skip wins.
                    result = (GenerationOutcome.Skipped, null);
                }
                else
                {
                    if (!engines.CanServe("en"))
                    {
                        var model = Plugin.Instance?.Configuration?.WhisperModelPath;
                        throw new TranslationNotPossibleException(
                            $"Cannot create an 'en' subtitle for \"{item.Name}\": " +
                            TranslationRoute.EnglishMissingReason(engines.LocalWorkerInPool == true, ModelCatalog.IsTranslationCapable(model), model));
                    }

                    // Routed like a Canary target, so it never runs on a transcribe-only worker and always uses
                    // the Whisper provider (TargetProviders), never this server's Canary one.
                    using var engine = await engines.AcquireAsync("en", item.Name ?? string.Empty, cancellationToken);
                    result = await GenerateTranslatedSubtitleAsync(item, engine.Provider, mediaPath, languages, force, probe, cancellationToken);
                }
            }
            else
            {
                var results = await GenerateTargetTranslationsAsync(item, provider, mediaPath, "auto", languages, force,
                    probe, engines, new[] { target }, explicitRequest: true, cancellationToken);
                result = results.Count > 0 ? results[0] : (GenerationOutcome.Skipped, null);
            }

            if (TranslationJobFailure(result.Outcome, result.Error, item.Name, target) is { } failure) throw failure;

            if (result.Outcome == GenerationOutcome.Succeeded)
            {
                QueueMetadataRefresh(item);
            }
            else
            {
                _logger.LogInformation("Translate job for {ItemName} into {Target} made nothing: the subtitle is already there or not needed", item.Name, target);
            }

            // Mirror after both generation and a non-failing skip: if the primary already owned the
            // requested translation, a newly added same-cut alternate still receives a copy.
            if (Plugin.Instance?.Configuration?.ShareSubtitlesAcrossSameCutVersions != false && item is Video primaryVideo)
            {
                await MirrorSubtitlesToSameCutAlternatesAsync(primaryVideo, cancellationToken);
            }
        }

        /// <summary>
        /// What a translate job throws for its one result: nothing unless it failed; a
        /// <see cref="TranslationNotPossibleException"/> as it is, so the dispatcher sees it is final; a
        /// <see cref="NoAvailableWorkerException"/> as it is, so the dispatcher keeps the job for the next
        /// drain without spending a retry (the worker that makes the target is out of rotation, issue #185);
        /// any other failure wrapped with the item and the target, the cause kept as the inner exception. Pure.
        /// </summary>
        internal static Exception? TranslationJobFailure(GenerationOutcome outcome, Exception? error, string? itemName, string target)
            => outcome != GenerationOutcome.Failed ? null
             : error is TranslationNotPossibleException or NoAvailableWorkerException ? error
             : new InvalidOperationException($"Translating \"{itemName}\" into '{target}' failed: {error?.Message}", error);

        /// <summary>
        /// Whether an item failed as a whole: at least one pass did real work and every one of those
        /// failed. Skipped passes do not count, so an item whose passes all skipped (for example a Spanish
        /// title that already has an English subtitle, with a Dutch target that skips non-English audio)
        /// succeeds with nothing generated. Pure.
        /// </summary>
        internal static bool AllAttemptsFailed(IEnumerable<GenerationOutcome> outcomes)
        {
            var attempted = 0;
            var failed = 0;
            foreach (var outcome in outcomes)
            {
                if (outcome == GenerationOutcome.Skipped) continue;
                attempted++;
                if (outcome == GenerationOutcome.Failed) failed++;
            }
            return attempted > 0 && failed == attempted;
        }

        /// <summary>Outcome of a single subtitle generation attempt.</summary>
        internal enum GenerationOutcome
        {
            /// <summary>Produced output (or partial output) successfully.</summary>
            Succeeded,
            /// <summary>Nothing to do (already exists, no foreign dialogue, English audio, etc.).</summary>
            Skipped,
            /// <summary>Attempted but failed with an error.</summary>
            Failed
        }

        /// <summary>
        /// Whether <paramref name="provider"/> can run the forced pass, which detects the language of some 200
        /// chunks a film and thresholds on each one's probability: every provider but a Qwen3-ASR or akou row
        /// on a server without Whisper (akou names a language with no confidence, and one job per chunk at
        /// low priority would take days). Pure.
        /// </summary>
        internal static bool DetectsForced(ISubtitleProvider? provider)
            => provider is not HostAssistedProvider hosted || hosted.HostWhisperInstalled;

        /// <summary>
        /// The warning a run logs once when its mode wants forced subtitles and no worker can detect for
        /// them, or null. Pure.
        /// </summary>
        internal static string? ForcedSkippedWarning(SubtitleMode mode, bool someWorkerDetects)
            => someWorkerDetects ? null : mode switch
            {
                SubtitleMode.FullAndForced => "Forced subtitles skipped, so Full and Forced runs as Full: they need the local Whisper engine to detect each line's language",
                SubtitleMode.ForcedOnly => "Forced subtitles skipped, so Forced Only mode makes nothing: they need the local Whisper engine to detect each line's language",
                _ => null,
            };

        /// <summary>
        /// The mode the nightly sweep runs in when the pool cannot do part of it: FullAndForced as Full with no
        /// worker that detects for the forced pass, and null (nothing to make) for ForcedOnly without one or
        /// TranslationOnly with no worker that makes English. Unchanged otherwise. Pure.
        /// </summary>
        internal static SubtitleMode? EffectiveMode(SubtitleMode mode, bool forcedPossible, bool poolTranslates)
            => mode switch
            {
                SubtitleMode.FullAndForced when !forcedPossible => SubtitleMode.Full,
                SubtitleMode.ForcedOnly when !forcedPossible => null,
                SubtitleMode.TranslationOnly when !poolTranslates => null,
                _ => mode,
            };

        /// <summary>
        /// The <see cref="LanguageNotCoveredException"/> to report when nothing was made and at least one pass
        /// skipped because its language is not covered; null when any pass succeeded or failed, or none was
        /// uncovered. Pure.
        /// </summary>
        internal static LanguageNotCoveredException? NotCoveredOnly(IEnumerable<(GenerationOutcome Outcome, Exception? Error)> outcomes)
        {
            LanguageNotCoveredException? found = null;
            foreach (var (outcome, error) in outcomes)
            {
                if (outcome != GenerationOutcome.Skipped) return null;
                found ??= error as LanguageNotCoveredException;
            }
            return found;
        }

        /// <summary>
        /// Whether this window of a windowed pass names the title's language before it transcribes: the first
        /// window of an untagged title. Every later window gets that code, so a 2 h film detects once instead
        /// of twelve times, and no two windows disagree. Pure.
        /// </summary>
        internal static bool DetectOnceForWindows(string? language, double windowSeconds, string? resolvedLanguage)
            => windowSeconds > 0 && resolvedLanguage == null && Qwen3Provider.NormalizeLanguage(language) == null;

        /// <summary>Which generation passes apply for one run, derived from mode + toggles + force.</summary>
        internal readonly record struct GenerationPlan(
            bool FullPassApplies, bool ForcedPassApplies, bool OriginalPassApplies, bool TranslationApplies);

        /// <summary>
        /// Pure decision: given the subtitle mode and the (already-resolved) toggle values, which
        /// passes run? Extracted so the gating truth table is unit-testable without Plugin.Instance.
        /// Issue #83:
        /// <list type="bullet">
        /// <item>Original-language (full transcription) runs in Full/FullAndForced when the user wants
        /// it — and <paramref name="force"/> (manual single-item Generate) always wants it.</item>
        /// <item>Forced runs in ForcedOnly/FullAndForced, governed by mode only.</item>
        /// <item>Translation runs in TranslationOnly (always), or in Full/FullAndForced when
        /// <paramref name="enableTranslation"/> — never in ForcedOnly.</item>
        /// </list>
        /// </summary>
        /// <param name="poolTranslates">False when no worker makes English (<see cref="WorkerJob.Requirements"/>):
        /// the translation pass is off, TranslationOnly included.</param>
        /// <param name="forcedPossible">False when the item's worker cannot detect per-chunk languages
        /// (<see cref="DetectsForced"/>): the forced pass is off, so FullAndForced runs as Full.</param>
        internal static GenerationPlan ResolveGenerationPlan(
            SubtitleMode mode, bool generateOriginalLanguage, bool enableTranslation, bool force,
            bool poolTranslates = true, bool forcedPossible = true)
        {
            var fullPassApplies = mode == SubtitleMode.Full || mode == SubtitleMode.FullAndForced;
            var forcedPassApplies = forcedPossible && (mode == SubtitleMode.ForcedOnly || mode == SubtitleMode.FullAndForced);
            var wantOriginal = force || generateOriginalLanguage;
            var translationApplies = poolTranslates && (mode == SubtitleMode.TranslationOnly
                || (enableTranslation && fullPassApplies));
            return new GenerationPlan(
                FullPassApplies: fullPassApplies,
                ForcedPassApplies: forcedPassApplies,
                OriginalPassApplies: fullPassApplies && wantOriginal,
                TranslationApplies: translationApplies);
        }

        /// <summary>
        /// Pure selection of which detected audio-track languages the per-track (original-language +
        /// forced) passes iterate over, given the <see cref="AudioLanguageSelection"/> toggle.
        /// <list type="bullet">
        /// <item><see cref="AudioLanguageSelection.All"/> (default) returns <paramref name="detected"/>
        /// unchanged — one subtitle per audio language, the existing behavior.</item>
        /// <item><see cref="AudioLanguageSelection.PrimaryOnly"/> keeps only the first/primary track's
        /// language.</item>
        /// </list>
        /// A 0- or 1-element list is returned unchanged either way, so this only ever narrows the "auto"
        /// multi-language case: a specific default language and the no-tags whisper-auto-detect fallback are
        /// both single-element and therefore unaffected. Extracted so the choice is unit-testable without
        /// <c>Plugin.Instance</c>.
        /// </summary>
        internal static IReadOnlyList<string> SelectAudioLanguages(
            IReadOnlyList<string> detected, AudioLanguageSelection selection)
        {
            if (selection == AudioLanguageSelection.PrimaryOnly && detected.Count > 0)
            {
                return new[] { detected[0] };
            }

            return detected;
        }

        /// <summary>
        /// Pure: given the observed on-disk/stream facts for an item, is its subtitle set already
        /// complete for the current mode? Extracted from the scheduled task's skip loop so both the
        /// task and the skip-cache (issue #110) share one definition, and so it is unit-testable.
        /// <paramref name="needsTranslation"/> is the task's precomputed "a translation pass is wanted
        /// in this mode" flag (TranslationOnly, or EnableTranslation in Full/FullAndForced).
        /// </summary>
        internal static bool IsSubtitleSetComplete(
            SubtitleMode mode, bool needsTranslation, bool hasFull, bool hasForced, bool hasTranslated)
            => mode switch
            {
                SubtitleMode.Full => hasFull && (!needsTranslation || hasTranslated),
                SubtitleMode.ForcedOnly => hasForced,
                SubtitleMode.FullAndForced => hasFull && hasForced && (!needsTranslation || hasTranslated),
                SubtitleMode.TranslationOnly => hasTranslated,
                _ => hasFull
            };

        /// <summary>
        /// Pure: is the translation side of an item done? <paramref name="englishDone"/> is the existing
        /// English rule (an owned translated file or a usable English subtitle). With extra targets
        /// configured, a title whose audio is English also needs, for every target, an owned translated
        /// subtitle in that language or a usable subtitle in it (a target its audio is already in counts as
        /// done). Whether the audio is English is <see cref="ClassifyTargetAudio"/>, the rule the pass uses:
        /// the tags first, then <paramref name="cachedProbe"/> (the pass's whisper probe, remembered in
        /// <see cref="AudioProbeCache"/>) for untagged audio. Audio that is not English is complete for the
        /// targets, because the pass skips them. English audio, and untagged audio no probe has classified
        /// yet, is complete only when every servable target is present; for the untagged case that sends the
        /// title to the pass once, which probes it and caches the result. A target no engine can
        /// serve (<paramref name="engineAvailable"/> false) does not count either: the sweep could not
        /// produce it, so holding titles back for it would only re-run them every sweep. The sweep warns
        /// about such targets once per run (<see cref="WarnUnservedTargets"/>).
        /// </summary>
        internal static bool IsTranslationComplete(
            bool englishDone,
            IReadOnlyList<string> targets,
            IEnumerable<string?> audioLanguages,
            Func<string, bool> hasOwnedTranslation,
            Func<string, bool> hasUsableSubtitle,
            Func<string, bool> engineAvailable,
            (string Language, float Probability)? cachedProbe)
        {
            if (!englishDone) return false;
            if (targets.Count == 0) return true;

            var tags = audioLanguages.ToList();
            var audio = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var language in tags)
            {
                var code = SubtitleInventory.NormalizeLang(language);
                if (code != null) audio.Add(code);
            }
            if (ClassifyTargetAudio(tags, cachedProbe) == TargetAudioVerdict.NotEnglish) return true;

            foreach (var target in targets)
            {
                if (!engineAvailable(target)) continue;
                if (audio.Contains(target) || hasOwnedTranslation(target) || hasUsableSubtitle(target)) continue;
                return false;
            }
            return true;
        }

        /// <summary>
        /// The configured targets no engine can serve, logged as one warning naming all of them. The sweep
        /// calls it once before its item loop, so the cause shows once per run, not once per item. Returns
        /// the unserved targets in config order (empty when every target is served, with nothing logged).
        /// </summary>
        internal static IReadOnlyList<string> WarnUnservedTargets(
            IReadOnlyList<string> targets, Func<string, bool> engineAvailable, ILogger logger)
        {
            var unserved = targets.Where(t => !engineAvailable(t)).ToList();
            if (unserved.Count > 0)
            {
                logger.LogWarning(
                    "No engine can serve the translation target(s) {Targets}, so this scheduled run leaves them out: titles are not held back for them and nothing is written in them. " +
                    "Install crispasr and the Canary model on the settings page, turn on \"Also use this server as a worker\" if you use remote workers, or add a CrispASR server row that lists them.",
                    string.Join(", ", unserved));
            }
            return unserved;
        }

        /// <summary>
        /// Single source of truth for the issue #82 "skip because a usable subtitle in this
        /// language already exists" decision. Reads the item's embedded+external subtitle streams
        /// and applies the SkipIfSubtitleExists / IgnoreForcedSubtitles config. The plugin's own
        /// generated output is excluded by SubtitleInventory so it never self-satisfies.
        /// </summary>
        private static bool ShouldSkipForExistingSubtitle(BaseItem item, string desiredLanguage)
        {
            var config = Plugin.Instance?.Configuration;
            if (config?.SkipIfSubtitleExists != true) return false;   // default-on but explicit
            return SubtitleInventory.HasUsableSubtitle(
                SubtitleStreamReader.GetSubtitleStreams(item),
                desiredLanguage,
                ignoreForced: config.IgnoreForcedSubtitles,
                // #83: when the user opts to count image subs as present, don't require text.
                requireText: !config.CountImageSubtitlesAsPresent);
        }

        /// <summary>
        /// Generates a full (complete) subtitle file for a single language. Existing v2.5 behavior.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Orchestrates FFmpeg audio extraction and whisper transcription processes")]
        private async Task<(GenerationOutcome Outcome, Exception? Error)> GenerateFullSubtitleForLanguageAsync(
            BaseItem item, ISubtitleProvider provider, string lang,
            string mediaPath, bool force, CancellationToken cancellationToken,
            double continueFromSeconds = -1, string? heldCueText = null, double heldCueDurationSeconds = 0,
            string? resolvedLanguage = null, ITranslationTargetEngines? targetEngines = null)
        {
            // A Qwen3-ASR or akou row on a server without Whisper cannot take a language Qwen3-ASR lacks:
            // another worker in the pool takes the title, and with none it is skipped before any audio is extracted.
            if (continueFromSeconds < 0 && provider is HostAssistedProvider hosted && !hosted.Covers(lang))
            {
                return await OnAnotherWorkerAsync(item, hosted.NotCovered(lang), lang, null, mediaPath, force, targetEngines, cancellationToken);
            }

            var config = Plugin.Instance?.Configuration;
            var label = config?.SubtitleLabel ?? SubtitleNaming.DefaultLabel;
            var template = SubtitleNaming.EffectiveTemplate(config?.SubtitleFilenameTemplate);
            // Fresh output always goes to the canonical new-naming path (brand-first default →
            // "<name>.<lang>.<label>.srt"); the resume source located below may be a LEGACY ".generated.srt".
            var srtPath = ResolveSubtitleSavePath(item, SubtitleNaming.BuildMediaAdjacentPath(mediaPath, template, lang, label, type: "", ".srt"));
            string existingSrt = "";
            double resumeOffsetSeconds = 0;
            int existingEntryCount = 0;

            // R2 (contract §4): locate ANY on-disk plugin-owned FULL subtitle for THIS language — the
            // legacy "<name>.<lang>.generated.srt" OR the new "<name>.<lang>.<label>.srt" — so an upgraded
            // install with a partial resumes it instead of restarting as a second file. Globs media +
            // metadata dirs (issue #101) and filters with the naming engine. Prefer the canonical path
            // when already on disk, else resume from whatever owned full file is found.
            var ownedFullFiles = FindGeneratedFiles(item, Path.GetDirectoryName(mediaPath), Path.GetFileNameWithoutExtension(mediaPath) + ".*.srt")
                .Where(f =>
                {
                    var name = Path.GetFileName(f);
                    return name.Contains("." + lang + ".", StringComparison.OrdinalIgnoreCase)
                        && SubtitleNaming.IsPluginOwnedSubtitle(name, label)
                        && SubtitleNaming.Classify(name, label) == SubtitleNaming.OwnedKind.Full;
                })
                .ToList();
            var existingSrtPath = ownedFullFiles.FirstOrDefault(f => string.Equals(f, srtPath, StringComparison.OrdinalIgnoreCase))
                ?? ownedFullFiles.FirstOrDefault();

            // Issue #82: if a usable subtitle in THIS language already exists (embedded or external,
            // text, non-forced when configured) and we have NO partial to resume, skip generation.
            // The resume path below (when an owned file exists) is preserved untouched.
            // Bypassed when force=true (explicit manual request).
            if (!force && existingSrtPath is null && ShouldSkipForExistingSubtitle(item, lang))
            {
                _logger.LogInformation("Skipping full subtitle for {ItemName} [{Language}]: usable subtitle already present", item.Name, lang);
                return (GenerationOutcome.Skipped, null);
            }

            if (existingSrtPath is not null)
            {
                existingSrt = await File.ReadAllTextAsync(existingSrtPath, cancellationToken);
                var lastTimestamp = WhisperProvider.ParseLastSrtTimestamp(existingSrt);
                var mediaDuration = await GetMediaDurationAsync(mediaPath, cancellationToken);

                if (mediaDuration > 0 && lastTimestamp >= mediaDuration - 30)
                {
                    _logger.LogInformation("Subtitle already complete for {ItemName} [{Language}] ({Last:F0}s / {Duration:F0}s), skipping",
                        item.Name, lang, lastTimestamp, mediaDuration);
                    return (GenerationOutcome.Skipped, null);
                }

                if (lastTimestamp > 0)
                {
                    resumeOffsetSeconds = Math.Max(0, lastTimestamp - 2);
                    existingEntryCount = WhisperProvider.CountSrtEntries(existingSrt);
                    _logger.LogInformation("Resuming subtitle for {ItemName} [{Language}] from {Offset:F1}s ({Entries} existing entries)",
                        item.Name, lang, resumeOffsetSeconds, existingEntryCount);
                }
                else if (mediaDuration <= 0)
                {
                    _logger.LogInformation("Subtitle exists for {ItemName} [{Language}] (can't verify completeness), skipping", item.Name, lang);
                    return (GenerationOutcome.Skipped, null);
                }
            }

            // An engine that writes its subtitle only when it finishes (Qwen3-ASR through crispasr) leaves
            // nothing behind when playback cancels it, so a long title restarted from zero on every
            // interruption and never finished. Such an engine goes through the title in windows: each
            // one is extracted, transcribed and appended to the partial file on disk, which the resume
            // logic above then picks up exactly as it does for whisper-cli's own partial output.
            var windowSeconds = WindowSecondsFor(provider,
                EngineOptions.WindowSeconds(Plugin.Instance?.Configuration?.LocalQwen3WindowSeconds ?? 0));
            double windowMediaDuration = 0;
            if (windowSeconds > 0)
            {
                windowMediaDuration = await GetMediaDurationAsync(mediaPath, cancellationToken);
                if (windowMediaDuration <= 0) windowSeconds = 0;   // unknown length: one pass, as before
            }
            if (continueFromSeconds >= 0)
            {
                // The previous window of this same run chose where to continue: a cue boundary, so
                // nothing is cut or repeated. Only a restart after an interruption uses the generic rule.
                resumeOffsetSeconds = continueFromSeconds;
                existingEntryCount = WhisperProvider.CountSrtEntries(existingSrt);
            }

            var tempAudioPath = Path.Combine(Path.GetTempPath(), $"{item.Id}_{Guid.NewGuid()}.wav");
            if (continueFromSeconds < 0)
            {
                _logger.LogInformation("Generating full subtitle for {ItemName} [{Language}]", item.Name, lang);
            }

            try
            {
                var audioStreamIndex = await ResolveAudioStreamIndexAsync(mediaPath, lang, cancellationToken);
                var audioStartTime = audioStreamIndex >= 0
                    && (config?.CompensateAudioOffset == true || resumeOffsetSeconds > 0)
                    ? await GetAudioStartTimeAsync(mediaPath, audioStreamIndex, cancellationToken)
                    : 0;
                var effectiveAudioOffset = EffectiveAudioOffset(
                    config?.CompensateAudioOffset == true, audioStartTime);
                var containerStartTime = resumeOffsetSeconds > 0 && audioStreamIndex >= 0
                    ? await GetContainerStartTimeAsync(mediaPath, cancellationToken)
                    : 0;
                var extractionOffset = ResumeExtractionOffset(
                    resumeOffsetSeconds,
                    audioStartTime,
                    containerStartTime,
                    effectiveAudioOffset);
                SubtitleQueueService.Instance.ReportPhase("Extracting audio");
                // The last window is extracted to the end of the file, not capped: "reaches the end" allows
                // 30 s of slack, and a cap there would leave that tail untranscribed.
                var moreRemains = !WindowReachesEnd(resumeOffsetSeconds, windowSeconds, windowMediaDuration);
                await ExtractAudioForTranscriptionAsync(
                    mediaPath, tempAudioPath, lang, cancellationToken, extractionOffset, audioStreamIndex,
                    maxDurationSeconds: ExtractionCapSeconds(moreRemains, windowSeconds));
                // An untagged title in windows: name its language once, on the first window, and give every
                // window that code.
                var transcribeLanguage = resolvedLanguage ?? lang;
                if (DetectOnceForWindows(lang, windowSeconds, resolvedLanguage))
                {
                    SubtitleQueueService.Instance.ReportPhase("Detecting language");
                    var (detected, _) = await provider.DetectLanguageAsync(tempAudioPath, cancellationToken);
                    transcribeLanguage = Qwen3Provider.NormalizeLanguage(detected)
                        ?? throw new InvalidOperationException("The language of the audio could not be detected.");
                    _logger.LogInformation("Detected {Language} for {ItemName}; every window is transcribed as {Language}",
                        transcribeLanguage, item.Name, transcribeLanguage);
                }
                SubtitleQueueService.Instance.ReportPhase("Transcribing");
                string srtContent = await provider.TranscribeAsync(tempAudioPath, transcribeLanguage, cancellationToken);
                if (!string.IsNullOrWhiteSpace(srtContent))
                {
                    srtContent = await ApplyTimingCorrectionsAsync(
                        srtContent,
                        mediaPath,
                        tempAudioPath,
                        resumeOffsetSeconds > 0,
                        provider.RequiresSpeechAlignmentOptIn,
                        effectiveAudioOffset,
                        cancellationToken);
                }

                // This window began just before a cue the previous window held back. If it did not
                // transcribe that stretch again (no speech found, or its first cue starts later), the
                // held cue goes back in, so holding a cue back can never lose it.
                srtContent = RestoreHeldCue(srtContent, heldCueText, heldCueDurationSeconds);

                // More windows to go: hold back this window's last cue, which the cut may have clipped,
                // and start the next window just before it.
                double nextWindowStart = -1;
                string? nextHeldText = null;
                double nextHeldDuration = 0;
                if (moreRemains)
                {
                    var split = SplitOffLastCue(srtContent);
                    var plan = PlanNextWindow(resumeOffsetSeconds, windowSeconds, split.CueCount, split.LastCueStartSeconds);
                    if (plan.DropLastCue)
                    {
                        srtContent = split.Head;
                        nextHeldText = split.LastCueText;
                        nextHeldDuration = split.LastCueDurationSeconds;
                    }
                    nextWindowStart = plan.NextStartSeconds;
                }

                if (resumeOffsetSeconds > 0)
                {
                    var offsetContent = WhisperProvider.OffsetSrt(srtContent, resumeOffsetSeconds, existingEntryCount + 1);
                    srtContent = string.IsNullOrWhiteSpace(existingSrt) ? offsetContent
                        : string.IsNullOrWhiteSpace(offsetContent) ? existingSrt.TrimEnd()
                        : existingSrt.TrimEnd() + "\n\n" + offsetContent;
                }

                if (!string.IsNullOrWhiteSpace(srtContent))
                {
                    await WriteTextAtomicAsync(srtPath, srtContent, CancellationToken.None);
                    // The legacy-named resume source is now contained in srtPath. Remove it here, after
                    // the first write, because a later window of this run finds srtPath and would no
                    // longer know the legacy file existed.
                    RemoveLegacyResumeSource(existingSrtPath, srtPath);
                }

                if (moreRemains)
                {
                    _logger.LogInformation(
                        "Saved window {From:F0}-{To:F0}s of {Duration:F0}s for {ItemName} [{Language}]; continuing at {Next:F1}s",
                        resumeOffsetSeconds, resumeOffsetSeconds + windowSeconds, windowMediaDuration, item.Name, lang, nextWindowStart);
                    try { if (File.Exists(tempAudioPath)) File.Delete(tempAudioPath); } catch { /* the finally retries */ }
                    var rest = await GenerateFullSubtitleForLanguageAsync(
                        item, provider, lang, mediaPath, force, cancellationToken,
                        continueFromSeconds: nextWindowStart, heldCueText: nextHeldText, heldCueDurationSeconds: nextHeldDuration,
                        resolvedLanguage: Qwen3Provider.NormalizeLanguage(transcribeLanguage));
                    // The top of that call may find the file complete and report a skip; for this run it is a success.
                    return rest.Outcome == GenerationOutcome.Skipped ? (GenerationOutcome.Succeeded, null) : rest;
                }

                if (string.IsNullOrWhiteSpace(srtContent))
                {
                    _logger.LogInformation("No speech found in {ItemName} [{Language}]; no subtitle written", item.Name, lang);
                    return (GenerationOutcome.Skipped, null);
                }
                _logger.LogInformation("Saved full subtitle to {SrtPath}", srtPath);

                return (GenerationOutcome.Succeeded, null);
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Cancelled full subtitle generation for {ItemName} [{Language}]", item.Name, lang);
                throw;
            }
            catch (LanguageNotCoveredException ex) when (continueFromSeconds < 0)
            {
                // The language was named only now (an untagged title), or could not be: same answer as the
                // check above, and a worker that detects for itself names it again.
                return await OnAnotherWorkerAsync(item, ex, lang, string.IsNullOrEmpty(ex.Language) ? null : ex.Language,
                    mediaPath, force, targetEngines, cancellationToken);
            }
            catch (LanguageNotCoveredException ex)
            {
                _logger.LogWarning("{ItemName}: {Message}", item.Name, ex.Message);
                return (GenerationOutcome.Skipped, ex);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error generating full subtitle for {ItemName} [{Language}], continuing with next language", item.Name, lang);
                return (GenerationOutcome.Failed, ex);
            }
            finally
            {
                if (File.Exists(tempAudioPath))
                {
                    try { File.Delete(tempAudioPath); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete temp audio: {Path}", tempAudioPath); }
                }
            }
        }

        /// <summary>
        /// The full pass for a title its Qwen3-ASR or akou row cannot take (<paramref name="notCovered"/>), on a
        /// worker in the pool that is not such a row. With none, the title is skipped with that reason, which
        /// the sweep remembers; with one that cannot be had now, the pass fails and the next run tries again.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Orchestrates the full pass on another lease; the lease rule (WorkerJob.AnyLanguage, CanServe, MayWait) is unit-tested")]
        private async Task<(GenerationOutcome Outcome, Exception? Error)> OnAnotherWorkerAsync(
            BaseItem item, LanguageNotCoveredException notCovered, string lang, string? resolvedLanguage,
            string mediaPath, bool force, ITranslationTargetEngines? targetEngines, CancellationToken cancellationToken)
        {
            TargetEngineLease? other;
            try
            {
                other = targetEngines == null ? null : await targetEngines.AcquireAnyLanguageAsync(item.Name, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("{ItemName}: {Message} {Reason}", item.Name, notCovered.Message, ex.Message);
                return (GenerationOutcome.Failed, ex);
            }
            if (other == null)
            {
                _logger.LogWarning("{ItemName}: {Message}", item.Name, notCovered.Message);
                return (GenerationOutcome.Skipped, notCovered);
            }
            using (other)
            {
                _logger.LogInformation("{ItemName}: {Message} {Worker} takes the title instead", item.Name, notCovered.Message, other.WorkerName);
                return await GenerateFullSubtitleForLanguageAsync(item, other.Provider, lang, mediaPath, force, cancellationToken,
                    resolvedLanguage: resolvedLanguage);
            }
        }

        /// <summary>
        /// The English pass's skip rules that need no engine: English audio, the plugin's own English
        /// translation already there, or (unforced) a usable English subtitle. Logs the reason and returns
        /// true when one applies. A translate job asks this before it takes a worker for "en", so a title
        /// that will only skip never waits for, or holds, that worker.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Reads the filesystem and Jellyfin streams; HasOwnedTranslation and ShouldSkipForExistingSubtitle's rules are unit-tested")]
        private bool SkipEnglishTranslation(BaseItem item, string mediaPath, List<string> resolvedLanguages, bool force)
        {
            // Skip if English audio is present
            if (resolvedLanguages.Any(l => string.Equals(l, "en", StringComparison.OrdinalIgnoreCase)))
            {
                _logger.LogInformation("Skipping translation for {ItemName}: English audio stream present", item.Name);
                return true;
            }

            // Skip if translated subs already exist. Widened from a single-path File.Exists so an
            // upgraded install detects a LEGACY "<name>.en.translated.srt" OR a new-label owned
            // translated sub instead of re-translating. Globs media + metadata dirs (issue #101)
            // and filters with the naming engine (Classify == Translated).
            // With extra translation targets configured, a ".nl." translated file must not count as the
            // English one, so the match becomes per language. With none configured the original
            // "any owned translated file" rule is kept, so an existing install decides exactly as before.
            var label = Plugin.Instance?.Configuration?.SubtitleLabel ?? SubtitleNaming.DefaultLabel;
            var ownedTranslated = FindOwnedTranslatedFileNames(item, mediaPath, label);
            var perLanguage = NormalizeTranslationTargets(Plugin.Instance?.Configuration?.TranslationTargetLanguages).Count > 0;
            if (HasOwnedTranslation(ownedTranslated, Path.GetFileNameWithoutExtension(mediaPath), "en", perLanguage))
            {
                _logger.LogInformation("Translated subtitle already exists for {ItemName}, skipping", item.Name);
                return true;
            }

            // Issue #82: skip translation when the item already carries a usable English subtitle
            // (embedded OR external) — for BOTH "auto" and tagged-foreign-audio paths. Without this,
            // a movie with tagged foreign audio (e.g. Korean) re-translates even when English subs
            // already exist. Stream-aware so a forced-only / image-only English track does not count.
            // Bypassed when force=true (explicit manual request).
            if (!force && ShouldSkipForExistingSubtitle(item, "en"))
            {
                _logger.LogInformation("Skipping translation for {ItemName}: usable English subtitle already present", item.Name);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Generates English translated subtitles using whisper's --translate flag.
        /// Only runs when: no English audio stream detected, no existing .en.translated.srt,
        /// and (as fallback) no existing English subtitle files when FFprobe couldn't detect languages.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Orchestrates FFmpeg + whisper processes for translation")]
        private async Task<(GenerationOutcome Outcome, Exception? Error)> GenerateTranslatedSubtitleAsync(
            BaseItem item, ISubtitleProvider provider, string mediaPath,
            List<string> resolvedLanguages, bool force, AudioLanguageProbe probe, CancellationToken cancellationToken)
        {
            if (SkipEnglishTranslation(item, mediaPath, resolvedLanguages, force))
            {
                return (GenerationOutcome.Skipped, null);
            }

            var label = Plugin.Instance?.Configuration?.SubtitleLabel ?? SubtitleNaming.DefaultLabel;
            var template = SubtitleNaming.EffectiveTemplate(Plugin.Instance?.Configuration?.SubtitleFilenameTemplate);
            var translatedSrtPath = ResolveSubtitleSavePath(item, SubtitleNaming.BuildMediaAdjacentPath(mediaPath, template, lang: "en", label, type: "translated", ".srt"));

            // Determine source language and perform additional checks for "auto" mode
            string sourceLanguage;
            if (resolvedLanguages.Count == 1
                && string.Equals(resolvedLanguages[0], "auto", StringComparison.OrdinalIgnoreCase))
            {
                // FFprobe couldn't detect languages — check if English subtitles already exist
                var dir = Path.GetDirectoryName(mediaPath);
                var baseName = Path.GetFileNameWithoutExtension(mediaPath);
                if (dir != null)
                {
                    // #83: honor CountImageSubtitlesAsPresent here too — an image .sub/.sup English
                    // sidecar only counts as "already translated" when the user opted in. Shared
                    // helper keeps this in lockstep with the scheduled task / stream predicate.
                    var requireText = Plugin.Instance?.Configuration?.CountImageSubtitlesAsPresent != true;
                    var subtitleExts = SubtitleInventory.UsableSubtitleExtensions(requireText);
                    var hasEnglishSubs = MediaFolder.GetFiles(dir, baseName + ".*")
                        .Any(f =>
                        {
                            var name = Path.GetFileName(f).ToLowerInvariant();
                            // Exclude the plugin's OWN output so it never self-satisfies.
                            return subtitleExts.Any(ext => name.EndsWith(ext))
                                && !SubtitleNaming.IsPluginOwnedSubtitle(name, label)
                                && (name.Contains(".en.") || name.Contains(".eng.") || name.Contains(".english."));
                        });

                    if (hasEnglishSubs)
                    {
                        _logger.LogInformation(
                            "Skipping translation for {ItemName}: English subtitles already exist (FFprobe language fallback)",
                            item.Name);
                        return (GenerationOutcome.Skipped, null);
                    }
                }

                // Detect actual audio language via whisper before translating
                sourceLanguage = "auto";
                var detected = await ProbeAudioLanguageOnceAsync(probe, item, provider, mediaPath, cancellationToken);
                if (detected is { } d)
                {
                    if (string.Equals(d.Language, "en", StringComparison.OrdinalIgnoreCase) && d.Probability >= 0.3f)
                    {
                        _logger.LogInformation(
                            "Skipping translation for {ItemName}: whisper detected English audio (p={Probability:F3})",
                            item.Name, d.Probability);
                        return (GenerationOutcome.Skipped, null);
                    }

                    sourceLanguage = d.Language;
                    _logger.LogInformation(
                        "Detected source language {Language} (p={Probability:F3}) for translation of {ItemName}",
                        d.Language, d.Probability, item.Name);
                }
            }
            else
            {
                sourceLanguage = resolvedLanguages
                    .FirstOrDefault(l => !string.Equals(l, "en", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(l, "auto", StringComparison.OrdinalIgnoreCase))
                    ?? "auto";
            }

            var tempAudioPath = Path.Combine(Path.GetTempPath(), $"{item.Id}_{Guid.NewGuid()}_translate.wav");
            _logger.LogInformation("Generating English translation for {ItemName} (source: {SourceLanguage})",
                item.Name, sourceLanguage);

            // Issue #44: warn (after the skip guards above) when translating with a turbo model.
            // whisper.cpp's distilled turbo models were fine-tuned WITHOUT the translate task, so
            // --translate silently emits the source language instead of English. We don't block —
            // behavior is unchanged — but this surfaces what was previously a silent failure.
            var activeModel = Plugin.Instance?.Configuration?.WhisperModelPath;
            if (!ModelCatalog.IsTranslationCapable(activeModel))
            {
                _logger.LogWarning(
                    "Translation requested for {ItemName} but the active whisper model \"{Model}\" is a turbo model, " +
                    "which was not trained for translation and will emit the source language instead of English. " +
                    "Download/activate a non-turbo model (Large V3 or Medium) on the plugin setup page for reliable translation.",
                    item.Name, Path.GetFileName(activeModel));
            }

            try
            {
                var timingConfig = Plugin.Instance?.Configuration;
                var audioStreamIndex = await ResolveAudioStreamIndexAsync(mediaPath, sourceLanguage, cancellationToken);
                var audioStartTime = audioStreamIndex >= 0
                    && timingConfig?.CompensateAudioOffset == true
                    ? await GetAudioStartTimeAsync(mediaPath, audioStreamIndex, cancellationToken)
                    : 0;
                var effectiveAudioOffset = EffectiveAudioOffset(
                    timingConfig?.CompensateAudioOffset == true, audioStartTime);
                SubtitleQueueService.Instance.ReportPhase("Extracting audio (translation)");
                await ExtractAudioForTranscriptionAsync(
                    mediaPath, tempAudioPath, sourceLanguage, cancellationToken, audioStreamIndex: audioStreamIndex);
                SubtitleQueueService.Instance.ReportPhase("Translating to English");
                string srtContent = await provider.TranscribeAsync(tempAudioPath, sourceLanguage, cancellationToken, translate: true);
                srtContent = await ApplyTimingCorrectionsAsync(
                    srtContent,
                    mediaPath,
                    tempAudioPath,
                    isResume: false,
                    requiresOptIn: provider.RequiresSpeechAlignmentOptIn,
                    effectiveAudioOffset: effectiveAudioOffset,
                    ct: cancellationToken);

                await WriteTextAtomicAsync(translatedSrtPath, srtContent, CancellationToken.None);
                _logger.LogInformation("Saved translated subtitle to {SrtPath}", translatedSrtPath);
                return (GenerationOutcome.Succeeded, null);
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Cancelled translation for {ItemName}", item.Name);
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error generating translated subtitle for {ItemName}", item.Name);
                return (GenerationOutcome.Failed, ex);
            }
            finally
            {
                if (File.Exists(tempAudioPath))
                {
                    try { File.Delete(tempAudioPath); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete temp audio: {Path}", tempAudioPath); }
                }
            }
        }

        /// <summary>
        /// One whisper language probe per item, shared by the English pass and the extra targets so
        /// detection never runs twice. <see cref="Result"/> is null when the probe failed.
        /// </summary>
        internal sealed class AudioLanguageProbe
        {
            public bool Ran { get; set; }
            public (string Language, float Probability)? Result { get; set; }
        }

        /// <summary>
        /// Runs the 30-second whisper language probe the first time it is asked for, then returns the
        /// cached result. A failed probe is logged and cached as null.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Spawns FFmpeg + whisper for the language probe")]
        private async Task<(string Language, float Probability)?> ProbeAudioLanguageOnceAsync(
            AudioLanguageProbe probe, BaseItem item, ISubtitleProvider provider, string mediaPath, CancellationToken cancellationToken)
        {
            if (probe.Ran) return probe.Result;

            var probeDir = Path.Combine(Path.GetTempPath(), $"whispersubs_translate_probe_{Guid.NewGuid():N}");
            Directory.CreateDirectory(probeDir);
            try
            {
                var probeChunk = Path.Combine(probeDir, "probe_chunk.wav");
                await ExtractAudioChunkAsync(mediaPath, probeChunk, 0, 30.0, cancellationToken);
                probe.Result = await provider.DetectLanguageAsync(probeChunk, cancellationToken);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                probe.Result = null;
                _logger.LogWarning(ex, "Language detection failed for {ItemName}, proceeding with auto translation", item.Name);
            }
            finally
            {
                try { if (Directory.Exists(probeDir)) Directory.Delete(probeDir, true); } catch { }
            }

            probe.Ran = true;
            return probe.Result;
        }

        /// <summary>File names of every plugin-owned translated subtitle for this item (media + metadata dirs).</summary>
        [ExcludeFromCodeCoverage(Justification = "Globs the filesystem")]
        private static List<string> FindOwnedTranslatedFileNames(BaseItem item, string mediaPath, string label)
            => FindGeneratedFiles(item, Path.GetDirectoryName(mediaPath), Path.GetFileNameWithoutExtension(mediaPath) + ".*.srt")
                .Select(Path.GetFileName)
                .Where(n => n != null && SubtitleNaming.IsPluginOwnedSubtitle(n, label)
                            && SubtitleNaming.Classify(n, label) == SubtitleNaming.OwnedKind.Translated)
                .Select(n => n!)
                .ToList();

        /// <summary>
        /// Produces one translated subtitle per non-English target in <paramref name="targets"/> (the English
        /// one is <see cref="GenerateTranslatedSubtitleAsync"/>): the nightly list for a generate job, or the
        /// one target of a translate job (<paramref name="explicitRequest"/>, where audio that is not English
        /// fails the target instead of skipping it). Returns nothing, and touches nothing, when
        /// there are no targets. Each target is planned by the pure
        /// <see cref="PlanTranslationTargets"/>: skipped when already satisfied, failed with the route's
        /// reason when no engine can honour it (no file is written), otherwise run through Canary on
        /// the English audio track. The audio is extracted once and shared by every Canary target.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Orchestrates FFmpeg + crispasr processes for translation")]
        private async Task<List<(GenerationOutcome Outcome, Exception? Error)>> GenerateTargetTranslationsAsync(
            BaseItem item, ISubtitleProvider provider, string mediaPath, string requestedLanguage,
            List<string> resolvedLanguages, bool force, AudioLanguageProbe probe, ITranslationTargetEngines? engines,
            IReadOnlyList<string> targets, bool explicitRequest, CancellationToken cancellationToken)
        {
            var results = new List<(GenerationOutcome Outcome, Exception? Error)>();
            var config = Plugin.Instance?.Configuration;
            if (config == null || targets.Count == 0) return results;

            // Route the targets from what the audio really is. With a specific language setting,
            // resolvedLanguages is only that setting (no FFprobe ran), so read the tags here.
            var audioTags = TargetAudioEvidence(
                requestedLanguage,
                resolvedLanguages,
                IsAutoLanguage(requestedLanguage) ? null : await DetectAudioLanguagesAsync(mediaPath, cancellationToken));

            var label = config.SubtitleLabel ?? SubtitleNaming.DefaultLabel;
            var template = SubtitleNaming.EffectiveTemplate(config.SubtitleFilenameTemplate);
            var mediaBaseName = Path.GetFileNameWithoutExtension(mediaPath);
            var ownedTranslated = FindOwnedTranslatedFileNames(item, mediaPath, label);
            bool HasOwned(string lang) => HasOwnedTranslation(ownedTranslated, mediaBaseName, lang, perLanguage: true);
            bool HasUsable(string lang) => ShouldSkipForExistingSubtitle(item, lang);

            // Untagged audio needs the whisper probe to know whether it is English. A result remembered
            // for this file comes first; otherwise reuse the English pass's probe, or run it here if that
            // pass skipped before probing and a target still has work to do. A fresh result is remembered
            // so the sweep can classify this title without probing it again (see IsTranslationComplete).
            var untagged = audioTags.Count == 1
                && string.Equals(audioTags[0], "auto", StringComparison.OrdinalIgnoreCase);
            if (untagged)
            {
                var fileIdentity = AudioProbeCache.IdentityOf(item.Path);
                if (!probe.Ran && AudioProbeCache.Shared.TryGet(item.Id, fileIdentity) is { } remembered)
                {
                    probe.Ran = true;
                    probe.Result = remembered;
                }
                else
                {
                    if (!probe.Ran && targets.Any(t => !HasOwned(t) && (force || !HasUsable(t))))
                    {
                        await ProbeAudioLanguageOnceAsync(probe, item, provider, mediaPath, cancellationToken);
                    }
                    if (probe.Result is { } measured)
                    {
                        AudioProbeCache.Shared.Record(item.Id, fileIdentity, measured.Language, measured.Probability, _logger);
                    }
                }
            }

            engines ??= new LocalTargetEngines(config, _logger);
            var plans = PlanTranslationTargets(
                targets,
                AudioLanguagesForTargets(audioTags, probe.Result),
                ResolveTranslationSource(audioTags, probe.Result),
                engines.CanServe,
                HasOwned,
                HasUsable,
                force,
                localCanary: TranslationRoute.LocalCanary(
                    SubtitleProviderFactory.IsCanaryInstalled(config.CrispAsrBinaryPath, config.CanaryModelPath, File.Exists),
                    engines.LocalWorkerInPool,
                    config.Workers?.Count ?? 0,
                    config.Workers?.Count(w => w.Enabled && !string.IsNullOrWhiteSpace(w.ApiUrl)) ?? 0,
                    !string.IsNullOrWhiteSpace(config.RemoteWhisperApiUrl),
                    config.EnableLocalWorker),
                skipUnserved: engines.SkipUnservedTargets,
                failSourceNotEnglish: explicitRequest);

            // englishAudioPath is set only once a complete extraction exists, so every target reuses it.
            // tempAudioPath is named before FFmpeg starts, so the finally below also deletes a partial
            // file left by a cancel (PauseOnPlayback) or a failure mid-extraction. No unit test: the leak
            // lives in this FFmpeg orchestration, which has no pure seam.
            string? englishAudioPath = null;
            string? tempAudioPath = null;
            double effectiveAudioOffset = 0;
            try
            {
                foreach (var plan in plans)
                {
                    switch (PlannedOutcome(plan))
                    {
                        case GenerationOutcome.Skipped:
                            _logger.LogInformation("Skipping {Target} translation for {ItemName}: {Reason}", plan.Target, item.Name, plan.SkipReason);
                            results.Add((GenerationOutcome.Skipped, null));
                            continue;
                        case GenerationOutcome.Failed:
                            // A mislabelled subtitle is worse than none: fail the target, write nothing.
                            var cannot = new TranslationNotPossibleException(TargetFailureMessage(plan, item.Name));
                            _logger.LogError("{Message}", cannot.Message);
                            results.Add((GenerationOutcome.Failed, cannot));
                            continue;
                    }

                    try
                    {
                        // Take the engine before extracting audio, so a target no worker can take right now
                        // costs no extraction. Released at the end of this block.
                        using var engine = await engines.AcquireAsync(plan.Target, item.Name ?? string.Empty, cancellationToken);

                        if (englishAudioPath == null)
                        {
                            // A Canary route means the audio is English. Pick the English-tagged track when
                            // there is one; English known only from the probe has no tag to match, so it
                            // takes the default track, which is what an "en" lookup fell back to anyway.
                            var streamLanguage = HasEnglishAudioTag(audioTags) ? "en" : "auto";
                            var audioStreamIndex = await ResolveAudioStreamIndexAsync(mediaPath, streamLanguage, cancellationToken);
                            var audioStartTime = audioStreamIndex >= 0 && config.CompensateAudioOffset
                                ? await GetAudioStartTimeAsync(mediaPath, audioStreamIndex, cancellationToken)
                                : 0;
                            effectiveAudioOffset = EffectiveAudioOffset(config.CompensateAudioOffset, audioStartTime);
                            tempAudioPath ??= Path.Combine(Path.GetTempPath(), $"{item.Id}_{Guid.NewGuid()}_canary.wav");
                            SubtitleQueueService.Instance.ReportPhase("Extracting audio (translation)");
                            await ExtractAudioForTranscriptionAsync(mediaPath, tempAudioPath, streamLanguage, cancellationToken, audioStreamIndex: audioStreamIndex);
                            englishAudioPath = tempAudioPath;
                        }

                        _logger.LogInformation("Generating {Target} translation for {ItemName} with Canary on {Worker}", plan.Target, item.Name, engine.WorkerName);
                        SubtitleQueueService.Instance.ReportPhase($"Translating to {plan.Target}");
                        var srtContent = await engine.Provider.TranscribeAsync(englishAudioPath, "en", cancellationToken, translate: true, targetLanguage: plan.Target);
                        // The shared process runner returns a partial SRT on cancel, because whisper-cli's
                        // resume path wants it. Canary has no resume: a partial file saved here would count
                        // as an owned translation forever (PlanTranslationTargets skips owned files even
                        // under force). So a cancel must never reach the write. No unit test: the runner and
                        // the write are process and filesystem orchestration with no pure seam.
                        cancellationToken.ThrowIfCancellationRequested();
                        if (WhisperProvider.CountSrtEntries(srtContent) == 0)
                        {
                            throw new InvalidOperationException($"Canary produced no subtitle cues for '{plan.Target}'.");
                        }
                        srtContent = await ApplyTimingCorrectionsAsync(
                            srtContent,
                            mediaPath,
                            englishAudioPath,
                            isResume: false,
                            requiresOptIn: engine.Provider.RequiresSpeechAlignmentOptIn,
                            effectiveAudioOffset: effectiveAudioOffset,
                            ct: cancellationToken);

                        var srtPath = ResolveSubtitleSavePath(item, SubtitleNaming.BuildMediaAdjacentPath(mediaPath, template, plan.Target, label, type: "translated", ".srt"));
                        cancellationToken.ThrowIfCancellationRequested();
                        await WriteTextAtomicAsync(srtPath, srtContent, CancellationToken.None);
                        _logger.LogInformation("Saved {Target} translated subtitle to {SrtPath}", plan.Target, srtPath);
                        results.Add((GenerationOutcome.Succeeded, null));
                    }
                    catch (OperationCanceledException)
                    {
                        _logger.LogInformation("Cancelled {Target} translation for {ItemName}", plan.Target, item.Name);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error generating {Target} translated subtitle for {ItemName}", plan.Target, item.Name);
                        results.Add((GenerationOutcome.Failed, ex));
                    }
                }
            }
            finally
            {
                if (tempAudioPath != null && File.Exists(tempAudioPath))
                {
                    try { File.Delete(tempAudioPath); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete temp audio: {Path}", tempAudioPath); }
                }
            }

            return results;
        }

        /// <summary>One configured translation target and what the pass will do with it.</summary>
        internal sealed record TranslationTargetPlan(string Target, TranslationRouteDecision Route, string? SkipReason);

        /// <summary>
        /// The audio languages the extra targets are routed from, never the configured transcription
        /// language. With "auto" (or blank) the manager already read the FFprobe tags into
        /// <paramref name="resolvedLanguages"/>. With a specific language it did not: resolvedLanguages is
        /// just that setting, so a title with Spanish audio and the setting on "en" would reach Canary as
        /// English and get a mislabelled file. Then <paramref name="ffprobeTags"/> is the evidence. No
        /// known tag ("und" is not one) means ["auto"], which makes the pass ask the whisper probe. Pure.
        /// </summary>
        internal static List<string> TargetAudioEvidence(
            string? requestedLanguage, IReadOnlyList<string> resolvedLanguages, IReadOnlyList<string>? ffprobeTags)
        {
            var tags = IsAutoLanguage(requestedLanguage) ? resolvedLanguages : (ffprobeTags ?? Array.Empty<string>());
            var known = tags.Where(t => SubtitleInventory.NormalizeLang(t) != null).ToList();
            return known.Count > 0 ? known : new List<string> { "auto" };
        }

        /// <summary>
        /// True when any audio tag is English. The one English test for the target pass, its stream pick
        /// and the sweep's completeness gate, so a title cannot be English to one and not to the other. Pure.
        /// </summary>
        internal static bool HasEnglishAudioTag(IEnumerable<string?> audioTags)
            => audioTags.Any(t => SubtitleInventory.NormalizeLang(t) == "en");

        /// <summary>What the extra targets know about a title's audio language.</summary>
        internal enum TargetAudioVerdict
        {
            English,
            NotEnglish,

            /// <summary>No known tag and no probe result: the pass must probe before it can decide.</summary>
            Unknown,
        }

        /// <summary>
        /// The one rule for whether a title's audio is English for the extra targets, shared by the pass
        /// and the sweep. Known tags decide first (anything <see cref="SubtitleInventory.NormalizeLang"/>
        /// maps, so not "und", "auto" or blank): English when any is English. With no known tag the whisper
        /// probe decides: English only when it is confident (p ≥ 0.3, the English pass's bar) and says
        /// English, not English otherwise. No tag and no probe is <see cref="TargetAudioVerdict.Unknown"/>. Pure.
        /// </summary>
        internal static TargetAudioVerdict ClassifyTargetAudio(IEnumerable<string?> audioTags, (string Language, float Probability)? probe)
        {
            var known = audioTags.Where(t => SubtitleInventory.NormalizeLang(t) != null).ToList();
            if (known.Count > 0) return HasEnglishAudioTag(known) ? TargetAudioVerdict.English : TargetAudioVerdict.NotEnglish;
            if (probe is not { } p) return TargetAudioVerdict.Unknown;
            return p.Probability >= 0.3f && SubtitleInventory.NormalizeLang(p.Language) == "en"
                ? TargetAudioVerdict.English
                : TargetAudioVerdict.NotEnglish;
        }

        private static bool IsAutoLanguage(string? language)
            => string.IsNullOrWhiteSpace(language) || string.Equals(language.Trim(), "auto", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Normalizes the configured extra targets: trimmed, lower-case, de-duplicated, config order
        /// kept, English and blanks dropped (English is always the Whisper pass). Pure.
        /// </summary>
        internal static List<string> NormalizeTranslationTargets(IEnumerable<string>? configured)
        {
            var result = new List<string>();
            if (configured == null) return result;
            foreach (var raw in configured)
            {
                var code = (raw ?? "").Trim().ToLowerInvariant();
                if (code.Length == 0 || code == "en" || result.Contains(code)) continue;
                result.Add(code);
            }
            return result;
        }

        /// <summary>
        /// The source language the extra targets are routed from: "en" when any audio track is English
        /// (Canary then reads that track), the whisper probe's language for untagged audio when it is
        /// confident (p ≥ 0.3, the same bar the English pass uses), otherwise the first tagged
        /// language, or "auto" when nothing is known. Pure.
        /// </summary>
        internal static string ResolveTranslationSource(IReadOnlyList<string> resolvedLanguages, (string Language, float Probability)? probe)
        {
            if (ClassifyTargetAudio(resolvedLanguages, probe) == TargetAudioVerdict.English) return "en";

            var tagged = resolvedLanguages.FirstOrDefault(l => SubtitleInventory.NormalizeLang(l) != null);
            if (tagged != null) return tagged.ToLowerInvariant();

            return probe is { } p && p.Probability >= 0.3f && !string.IsNullOrWhiteSpace(p.Language)
                ? p.Language.Trim().ToLowerInvariant()
                : "auto";
        }

        /// <summary>
        /// Every language the title's audio is known to be in: the tagged tracks, plus the probe's
        /// language when it is confident. A target in this set needs no translation. Pure.
        /// </summary>
        internal static HashSet<string> AudioLanguagesForTargets(IReadOnlyList<string> resolvedLanguages, (string Language, float Probability)? probe)
        {
            // The audio codes come from the audio-tag table, which keeps "bul" as "bul" so output file
            // names never change. Comparing against a target needs the wider comparison table.
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in resolvedLanguages)
            {
                if (SubtitleInventory.NormalizeLang(l) is { } code) set.Add(code);
            }
            if (probe is { } p && p.Probability >= 0.3f && SubtitleInventory.NormalizeLang(p.Language) is { } probed) set.Add(probed);
            return set;
        }

        /// <summary>
        /// Plans the extra translation targets in order. For each target the first matching rule wins:
        /// skip when the audio is already in the target, when the plugin already made a translated
        /// subtitle in it (kept even under <paramref name="force"/>, like the English pass), or when a
        /// usable subtitle in it exists (bypassed by <paramref name="force"/>), or when the audio is not
        /// English (<see cref="TranslationEngine.SkipSourceNotEnglish"/>, unless
        /// <paramref name="failSourceNotEnglish"/>: an explicit translate job asked for this target, so audio
        /// that is not English, or cannot be determined, fails it with the route's reason); otherwise the target carries its
        /// <see cref="TranslationRoute"/> decision, and an EngineMissing or Unsupported route fails.
        /// With <paramref name="skipUnserved"/> (the scheduled sweep) an EngineMissing target is skipped
        /// instead: the sweep warns about it once per run, and failing it would fail every English title on
        /// every run. An explicit request keeps the failure, so it says why nothing was made.
        /// Pure: the filesystem and stream checks come in as predicates.
        /// </summary>
        internal static IReadOnlyList<TranslationTargetPlan> PlanTranslationTargets(
            IReadOnlyList<string> targets,
            IReadOnlySet<string> audioLanguages,
            string sourceLanguage,
            Func<string, bool> engineAvailable,
            Func<string, bool> hasOwnedTranslation,
            Func<string, bool> hasUsableSubtitle,
            bool force,
            LocalCanaryState localCanary = LocalCanaryState.NotInstalled,
            bool skipUnserved = false,
            bool failSourceNotEnglish = false)
        {
            var plans = new List<TranslationTargetPlan>(targets.Count);
            foreach (var target in targets)
            {
                var route = TranslationRoute.Decide(sourceLanguage, target, engineAvailable(target), localCanary);
                string? skip = null;
                if (audioLanguages.Contains(target))
                {
                    skip = $"the audio is already in '{target}'";
                }
                else if (hasOwnedTranslation(target))
                {
                    skip = $"a '{target}' translated subtitle already exists";
                }
                else if (!force && hasUsableSubtitle(target))
                {
                    skip = $"a usable '{target}' subtitle is already present";
                }
                else if (route.Engine == TranslationEngine.SkipSourceNotEnglish && !failSourceNotEnglish)
                {
                    // Most of a library is not English audio. That is not a fault: skip, never fail.
                    skip = route.Reason;
                }
                else if (skipUnserved && route.Engine == TranslationEngine.EngineMissing)
                {
                    skip = route.Reason;
                }
                plans.Add(new TranslationTargetPlan(target, route, skip));
            }
            return plans;
        }

        /// <summary>
        /// What a planned target does before any process runs: Skipped when it has a skip reason, Failed
        /// when no engine can honour it (EngineMissing, Unsupported), null when it runs through Canary and
        /// the run decides the outcome. Pure.
        /// </summary>
        internal static GenerationOutcome? PlannedOutcome(TranslationTargetPlan plan)
        {
            if (plan.SkipReason != null) return GenerationOutcome.Skipped;
            return plan.Route.Engine == TranslationEngine.Canary ? null : GenerationOutcome.Failed;
        }

        /// <summary>The per-item error for a target that cannot be produced. Pure.</summary>
        internal static string TargetFailureMessage(TranslationTargetPlan plan, string? itemName)
            => $"Cannot create a '{plan.Target}' subtitle for \"{itemName}\": {plan.Route.Reason}";

        /// <summary>
        /// Whether a plugin-owned translated subtitle already exists for <paramref name="language"/>.
        /// Without per-language matching (no extra targets configured) any owned translated file counts,
        /// which is the rule every existing install has always used. With it, the language must be a
        /// separate token in the part of the file name after the media's own name, so a name such as
        /// "It.en.WhisperSubs.translated.srt" is English, not Italian. Pure.
        /// </summary>
        internal static bool HasOwnedTranslation(IEnumerable<string> ownedTranslatedFileNames, string mediaBaseName, string language, bool perLanguage)
        {
            foreach (var fileName in ownedTranslatedFileNames)
            {
                if (!perLanguage) return true;
                var rest = fileName.StartsWith(mediaBaseName, StringComparison.OrdinalIgnoreCase)
                    ? fileName[mediaBaseName.Length..]
                    : fileName;
                var tokens = rest.Split(new[] { '.', '-', '_', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Any(t => string.Equals(t, language, StringComparison.OrdinalIgnoreCase))) return true;
            }
            return false;
        }

        /// <summary>
        /// True when the language code/name denotes English. whisper's <c>--translate</c> task can
        /// only ever target English, so forced subtitles translate foreign dialogue only for English
        /// primaries (see <see cref="GenerateForcedSubtitleAsync"/>). Accepts the ISO 639-1 "en", the
        /// 639-2 "eng", and the English display name; case-insensitive. (Issue #95.)
        /// </summary>
        internal static bool LanguageIsEnglish(string? language) =>
            string.Equals(language, "en", StringComparison.OrdinalIgnoreCase)
            || string.Equals(language, "eng", StringComparison.OrdinalIgnoreCase)
            || string.Equals(language, "english", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Effective audio window, in seconds from a chunk's start, to send for a language-DETECTION
        /// probe — as opposed to the full chunk used for actual transcription. Detection only needs a
        /// few seconds of speech; sending a whole ~30-62s chunk (especially noisy/music audio) invites
        /// a slow or runaway whisper decode past its per-call deadline (production logs showed chunks
        /// occasionally exceeding 372s and being skipped). <paramref name="configured"/> is
        /// <see cref="Configuration.PluginConfiguration.LanguageDetectionSampleSeconds"/>: 0 or negative
        /// means "no bound — use the whole chunk" (matches pre-fix behavior); otherwise the window is
        /// clamped to never exceed the chunk's own length. Pure — no I/O.
        /// </summary>
        internal static double ClampDetectionSeconds(int configured, double chunkSeconds)
        {
            if (configured <= 0 || chunkSeconds <= 0) return chunkSeconds;
            return Math.Min(configured, chunkSeconds);
        }

        /// <summary>
        /// True when a forced-subtitle chunk counts as foreign dialogue: its detected language differs
        /// from the primary one and whisper is at least <paramref name="minProbability"/> sure of it (the
        /// setting, 0.3 by default). Pure.
        /// </summary>
        internal static bool IsForeignDetection(string detectedLanguage, float probability, string primaryLanguage,
            float minProbability = EngineOptions.DefaultForcedLanguageMinProbability)
            => !string.Equals(detectedLanguage, primaryLanguage, StringComparison.OrdinalIgnoreCase)
               && probability >= minProbability;

        /// <summary>
        /// Runs one batched language detection over the chunks of a forced-subtitle batch and returns
        /// results index-aligned with <paramref name="chunkPaths"/>. A null path (its extraction failed)
        /// is not sent. A null result means "detect this chunk on its own": the chunk was not sent, the
        /// batch gave no answer for it, there is no batch detector (remote workers), or the batch run
        /// failed (logged). <c>Run</c> is what the batch run returned, or null when it did not run or
        /// threw. Only a caller cancellation propagates. (Issue #5.)
        /// </summary>
        internal static async Task<((string Language, float Probability)?[] Results, BatchDetectionResult? Run)> DetectBatchOrNullsAsync(
            Func<IReadOnlyList<string>, CancellationToken, Task<BatchDetectionResult>>? batchDetect,
            IReadOnlyList<string?> chunkPaths,
            ILogger logger,
            string itemName,
            CancellationToken cancellationToken)
        {
            var results = new (string Language, float Probability)?[chunkPaths.Count];
            var sent = Enumerable.Range(0, chunkPaths.Count).Where(k => chunkPaths[k] != null).ToList();
            if (batchDetect == null || sent.Count == 0) return (results, null);

            BatchDetectionResult? run = null;
            try
            {
                run = await batchDetect(sent.Select(k => chunkPaths[k]!).ToList(), cancellationToken);
                for (int j = 0; j < sent.Count && j < run.Results.Count; j++)
                {
                    results[sent[j]] = run.Results[j];
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Batched language detection failed for {Count} chunks of {ItemName}; detecting them one at a time",
                    sent.Count, itemName);
            }

            return (results, run);
        }

        /// <summary>
        /// Consecutive chunk detection failures after which forced-subtitle detection gives up on the item.
        /// </summary>
        internal const int MaxConsecutiveDetectionFailures = 3;

        /// <summary>
        /// Outcome of the forced-subtitle detection pass. <see cref="Aborted"/> means
        /// <see cref="MaxConsecutiveDetectionFailures"/> chunks failed in a row; <see cref="LastFailure"/>
        /// is the last of those failures.
        /// </summary>
        internal sealed record ForeignDetectionResult(
            List<(double Start, double End, string Language)> ForeignChunks,
            int SuccessfulDetections,
            int ConsecutiveFailures,
            Exception? LastFailure)
        {
            public bool Aborted => ConsecutiveFailures >= MaxConsecutiveDetectionFailures;
        }

        /// <summary>
        /// Detects the language of every chunk of at least one second and collects the foreign ones.
        /// Chunks go in batches of <see cref="WhisperProvider.DetectionBatchSize"/>: each batch is
        /// extracted, detected in one <paramref name="batchDetect"/> call, and every chunk the batch
        /// did not answer falls back to <paramref name="detectOne"/>. A batch that finishes without timing
        /// out but answers nothing turns batching off for the rest of the item. Results are handled in chunk
        /// order, so the consecutive-failure count runs across batch boundaries exactly as it did
        /// when each chunk was detected on its own. Only a caller cancellation propagates. (Issue #5.)
        /// </summary>
        internal static async Task<ForeignDetectionResult> DetectForeignChunksAsync(
            IReadOnlyList<(double Start, double End)> chunks,
            string primaryLanguage,
            Func<int, CancellationToken, Task<string>> extractChunk,
            Func<IReadOnlyList<string>, CancellationToken, Task<BatchDetectionResult>>? batchDetect,
            Func<string, CancellationToken, Task<(string Language, float Probability)>> detectOne,
            ILogger logger,
            string itemName,
            CancellationToken cancellationToken,
            int batchSize = WhisperProvider.DetectionBatchSize,
            float minProbability = EngineOptions.DefaultForcedLanguageMinProbability)
        {
            batchSize = EngineOptions.DetectionBatchSize(batchSize);
            minProbability = EngineOptions.ForcedLanguageMinProbability(minProbability);
            var foreignChunks = new List<(double Start, double End, string Language)>();
            int successfulDetections = 0;
            int consecutiveFailures = 0;
            Exception? lastFailure = null;

            // Skip very short chunks (< 1s) — unreliable detection
            var eligible = Enumerable.Range(0, chunks.Count).Where(i => chunks[i].End - chunks[i].Start >= 1.0).ToList();

            for (int batchStart = 0; batchStart < eligible.Count; batchStart += batchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var batch = eligible.Skip(batchStart).Take(batchSize).ToList();

                // Extract the whole batch first. A failed extraction is recorded and counted as that
                // chunk's failure, in order, below.
                var chunkPaths = new string?[batch.Count];
                var extractFailures = new Exception?[batch.Count];
                for (int k = 0; k < batch.Count; k++)
                {
                    try
                    {
                        chunkPaths[k] = await extractChunk(batch[k], cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        extractFailures[k] = ex;
                    }
                }

                var (batchResults, run) = await DetectBatchOrNullsAsync(batchDetect, chunkPaths, logger, itemName, cancellationToken);

                // A run that finished without timing out yet answered nothing means whisper-cli's output no
                // longer maps back to our files. Every later batch would do the same and then detect each
                // chunk on its own anyway, slower than not batching at all. So stop batching for the rest
                // of this item, and say why once.
                if (run is { TimedOut: false } && run.Results.Count > 0 && run.Results.All(r => r == null))
                {
                    logger.LogError("Batched language detection answered none of {Count} chunks of {ItemName}; detecting the rest of this item one chunk at a time. First unanswered whisper-cli line: {Line}",
                        run.Results.Count, itemName, run.FirstUnanswered ?? "(no processing line)");
                    batchDetect = null;
                }

                for (int k = 0; k < batch.Count; k++)
                {
                    var i = batch[k];
                    var chunk = chunks[i];

                    try
                    {
                        if (extractFailures[k] is { } extractFailure)
                        {
                            ExceptionDispatchInfo.Capture(extractFailure).Throw();
                        }

                        var (detectedLang, probability) = batchResults[k]
                            ?? await detectOne(chunkPaths[k]!, cancellationToken);
                        successfulDetections++;
                        consecutiveFailures = 0;

                        logger.LogDebug("Chunk {Index}/{Total}: {Start:F1}s-{End:F1}s → {Language} (p={Prob:F3})",
                            i + 1, chunks.Count, chunk.Start, chunk.End, detectedLang, probability);

                        if (IsForeignDetection(detectedLang, probability, primaryLanguage, minProbability))
                        {
                            foreignChunks.Add((chunk.Start, chunk.End, detectedLang));
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw; // a genuine caller cancellation must propagate, not count as a detection failure
                    }
                    catch (Exception ex)
                    {
                        consecutiveFailures++;
                        lastFailure = ex;
                        logger.LogWarning(ex, "Language detection failed for chunk {Index} ({Start:F1}s-{End:F1}s), skipping ({Consecutive}/{Max} consecutive)",
                            i, chunk.Start, chunk.End, consecutiveFailures, MaxConsecutiveDetectionFailures);

                        if (consecutiveFailures >= MaxConsecutiveDetectionFailures)
                        {
                            return new ForeignDetectionResult(foreignChunks, successfulDetections, consecutiveFailures, lastFailure);
                        }
                    }
                }
            }

            return new ForeignDetectionResult(foreignChunks, successfulDetections, consecutiveFailures, lastFailure);
        }

        /// <summary>
        /// Generates a forced subtitle file containing only foreign-language segments.
        /// Uses VAD-based chunking, per-chunk language detection, and selective transcription.
        /// Output: Movie.{lang}.forced.generated.srt
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Orchestrates FFmpeg VAD + whisper language detection processes")]
        private async Task<(GenerationOutcome Outcome, Exception? Error)> GenerateForcedSubtitleAsync(
            BaseItem item, ISubtitleProvider provider, string primaryLanguage,
            string mediaPath, CancellationToken cancellationToken)
        {
            // Resolve actual primary language if "auto"
            string resolvedPrimary = primaryLanguage;
            if (string.Equals(primaryLanguage, "auto", StringComparison.OrdinalIgnoreCase))
            {
                var detected = await DetectAudioLanguagesAsync(mediaPath, cancellationToken);
                if (detected.Count > 0)
                {
                    resolvedPrimary = detected[0];
                    _logger.LogInformation("Resolved primary language for forced subs via ffprobe: {Language}", resolvedPrimary);
                }
                else
                {
                    // Fallback: extract first 30s of audio and let whisper detect the language
                    _logger.LogInformation("No audio language tags for {ItemName}, using whisper to detect primary language", item.Name);
                    var probeDir = Path.Combine(Path.GetTempPath(), $"whispersubs_probe_{Guid.NewGuid():N}");
                    Directory.CreateDirectory(probeDir);
                    try
                    {
                        var probeAudio = Path.Combine(probeDir, "probe.wav");
                        await ExtractAudioAsync(mediaPath, probeAudio, null, cancellationToken);
                        // Take only the first 30s for detection
                        var probeChunk = Path.Combine(probeDir, "probe_chunk.wav");
                        await ExtractAudioChunkAsync(probeAudio, probeChunk, 0, 30.0, cancellationToken);
                        var (detectedLang, _) = await provider.DetectLanguageAsync(probeChunk, cancellationToken);
                        resolvedPrimary = detectedLang;
                        _logger.LogInformation("Resolved primary language for forced subs via whisper: {Language}", resolvedPrimary);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Cannot determine primary language for forced subtitles of {ItemName} — " +
                            "tag your audio streams or set a specific language in config", item.Name);
                        return (GenerationOutcome.Failed, ex);
                    }
                    finally
                    {
                        try { if (Directory.Exists(probeDir)) Directory.Delete(probeDir, true); } catch { }
                    }
                }
            }

            var label = Plugin.Instance?.Configuration?.SubtitleLabel ?? SubtitleNaming.DefaultLabel;
            var template = SubtitleNaming.EffectiveTemplate(Plugin.Instance?.Configuration?.SubtitleFilenameTemplate);
            var forcedSrtPath = ResolveSubtitleSavePath(item, SubtitleNaming.BuildMediaAdjacentPath(mediaPath, template, resolvedPrimary, label, type: "forced", ".srt"));
            var noForeignMarkerPath = ResolveSubtitleSavePath(item, Path.ChangeExtension(mediaPath, $".{resolvedPrimary}.forced.noforeignlang"));

            // Skip if a forced SRT already exists with content. Widened from a single-path File.Exists
            // so an upgraded install detects a LEGACY "<name>.<lang>.forced.generated.srt" OR the new
            // "<name>.<lang>.<label>.forced.srt" instead of re-transcribing forced dialogue. Globs media +
            // metadata dirs (issue #101) and filters with the naming engine (Classify == Forced); the
            // content check is preserved so an empty forced file still regenerates.
            var existingForced = FindGeneratedFiles(item, Path.GetDirectoryName(mediaPath), Path.GetFileNameWithoutExtension(mediaPath) + ".*.srt")
                .Where(f =>
                {
                    var n = Path.GetFileName(f);
                    return SubtitleNaming.IsPluginOwnedSubtitle(n, label) && SubtitleNaming.Classify(n, label) == SubtitleNaming.OwnedKind.Forced;
                })
                .ToList();
            foreach (var existingForcedPath in existingForced)
            {
                var existing = await File.ReadAllTextAsync(existingForcedPath, cancellationToken);
                if (!string.IsNullOrWhiteSpace(existing))
                {
                    _logger.LogInformation("Forced subtitle already exists for {ItemName} [{Language}], skipping",
                        item.Name, resolvedPrimary);
                    return (GenerationOutcome.Skipped, null);
                }
            }

            // Skip if previously analyzed and found no foreign dialogue
            if (NoForeignMarkerHolds(noForeignMarkerPath, Plugin.Instance?.Configuration?.UncoveredForcedLines ?? UncoveredForcedLineAction.Whisper))
            {
                _logger.LogInformation("No-foreign-language marker exists for {ItemName} [{Language}], skipping",
                    item.Name, resolvedPrimary);
                return (GenerationOutcome.Skipped, null);
            }

            var tempDir = Path.Combine(Path.GetTempPath(), $"whispersubs_{item.Id:N}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var fullAudioPath = Path.Combine(tempDir, "full.wav");

            try
            {
                _logger.LogInformation("Generating forced subtitle for {ItemName} [{Language}]", item.Name, resolvedPrimary);

                // Step 1: Extract full audio
                SubtitleQueueService.Instance.ReportPhase("Extracting audio");
                await ExtractAudioAsync(mediaPath, fullAudioPath, resolvedPrimary, cancellationToken);

                // Step 2: Get duration
                var totalDuration = await GetMediaDurationAsync(fullAudioPath, cancellationToken);
                if (totalDuration <= 0)
                {
                    totalDuration = await GetMediaDurationAsync(mediaPath, cancellationToken);
                }
                if (totalDuration <= 0)
                {
                    _logger.LogWarning("Cannot determine duration for {ItemName}, aborting forced subtitle", item.Name);
                    return (GenerationOutcome.Failed,
                        new InvalidOperationException($"Cannot determine media duration for forced subtitles: {item.Name}"));
                }

                // Step 3: VAD-based speech segmentation via silencedetect
                SubtitleQueueService.Instance.ReportPhase("Analyzing audio");
                var speechSegments = await DetectSpeechSegmentsAsync(fullAudioPath, totalDuration, cancellationToken);

                if (speechSegments.Count == 0)
                {
                    _logger.LogInformation("No speech segments detected via VAD for {ItemName}, falling back to fixed chunks", item.Name);
                    speechSegments = GenerateFixedChunks(totalDuration, 30.0);
                }

                // Step 4: Group speech into ~30s chunks
                var chunks = GroupSpeechIntoChunks(speechSegments, 30.0);
                _logger.LogInformation("Analyzing {Count} audio chunks for foreign language in {ItemName}", chunks.Count, item.Name);

                // Step 5: Language detection per chunk
                SubtitleQueueService.Instance.ReportPhase("Detecting languages");

                // First-run guarantee: the small detection model downloads in the background (kicked off
                // at provider creation, usually landing during the audio extraction above). Give it a
                // bounded head start so the FIRST forced run uses it too — otherwise early chunks fall
                // back to the slow transcription model. On timeout we proceed regardless. (Issue #95.)
                if (HostWhisper(provider) is { } whisperProvider)
                {
                    await whisperProvider.WaitForDetectionModelAsync(cancellationToken);
                }

                var detectionSampleConfig = Plugin.Instance?.Configuration?.LanguageDetectionSampleSeconds ?? 15;
                var detection = await DetectForeignChunksAsync(
                    chunks,
                    resolvedPrimary,
                    // Bound the audio sent for DETECTION to a short leading window (quality-neutral
                    // for detection; the later selective transcription of a confirmed-foreign segment
                    // still uses the full chunk — see the `mergedSegments` loop below). Avoids a long/
                    // noisy chunk driving a slow decode past its per-call deadline.
                    async (i, ct) =>
                    {
                        var chunkPath = Path.Combine(tempDir, $"chunk_{i:D4}.wav");
                        var detectionSeconds = ClampDetectionSeconds(detectionSampleConfig, chunks[i].End - chunks[i].Start);
                        await ExtractAudioChunkAsync(fullAudioPath, chunkPath, chunks[i].Start, detectionSeconds, ct);
                        return chunkPath;
                    },
                    // Only the local whisper-cli batches; a remote worker answers each chunk from a warm
                    // server already, so it keeps one request per chunk.
                    HostWhisper(provider) is { } batchProvider ? batchProvider.DetectLanguagesAsync : null,
                    provider.DetectLanguageAsync,
                    _logger,
                    item.Name,
                    cancellationToken,
                    Plugin.Instance?.Configuration?.DetectionBatchSize ?? WhisperProvider.DetectionBatchSize,
                    Plugin.Instance?.Configuration?.ForcedLanguageMinProbability ?? EngineOptions.DefaultForcedLanguageMinProbability);

                if (detection.Aborted)
                {
                    // Fail-fast: a worker/endpoint that fails this many chunks in a row is down. Abort the
                    // whole item now instead of grinding every remaining chunk × its per-call deadline —
                    // the behaviour that turned an unreachable endpoint into a multi-hour stuck task.
                    _logger.LogError("Aborting forced-subtitle detection for {ItemName}: {Count} consecutive language-detection failures (worker/endpoint likely down)",
                        item.Name, detection.ConsecutiveFailures);
                    // Keep the real cause as the inner exception: when it is whisper-cli failing to
                    // LAUNCH, the dispatcher reads that off the chain to pause the local worker rather
                    // than charge the item a retry. Discarding it made every cause look alike. (#185.)
                    return (GenerationOutcome.Failed, new InvalidOperationException(
                        $"Aborted forced-subtitle detection for {item.Name} after {detection.ConsecutiveFailures} consecutive language-detection failures (worker/endpoint likely down).",
                        detection.LastFailure));
                }

                var foreignChunks = detection.ForeignChunks;
                var successfulDetections = detection.SuccessfulDetections;

                if (foreignChunks.Count == 0 && successfulDetections == 0)
                {
                    _logger.LogWarning("All {Count} language detection attempts failed for {ItemName} — not writing marker (will retry next run)",
                        chunks.Count, item.Name);
                    return (GenerationOutcome.Failed,
                        new InvalidOperationException($"All language detection attempts failed for forced subtitles: {item.Name}"));
                }

                if (foreignChunks.Count == 0)
                {
                    // Write marker (not .srt) so the task won't reprocess but Jellyfin won't show an empty track
                    await File.WriteAllTextAsync(noForeignMarkerPath, "", CancellationToken.None);
                    _logger.LogInformation("No foreign language segments found in {ItemName} ({Checked} chunks checked), wrote no-foreign marker",
                        item.Name, successfulDetections);
                    return (GenerationOutcome.Skipped, null);
                }

                _logger.LogInformation("Found {Count} foreign language chunk(s) in {ItemName}, transcribing",
                    foreignChunks.Count, item.Name);

                // Step 6: Merge adjacent foreign chunks with same language
                var mergedSegments = MergeForeignChunks(foreignChunks);

                // Step 7: Transcribe foreign segments
                SubtitleQueueService.Instance.ReportPhase("Transcribing");
                var forcedSrt = new StringBuilder();
                int entryNum = 1;

                // Forced subtitles should read in the viewer's primary language, not the foreign
                // source. whisper can only translate INTO English, so when the primary language is
                // English (the common case — an English title with foreign-language inserts) we
                // translate each foreign chunk to English, so the .en.forced track actually contains
                // English instead of the source language. For a non-English primary, whisper has no
                // path to that language, so we keep the in-source transcription rather than write
                // mislabeled English into a .<lang>.forced file. (Issue #95.)
                var translateForced = ShouldTranslateForced(
                    Plugin.Instance?.Configuration?.TranslateForcedLinesToEnglish ?? true, resolvedPrimary);
                // Gate the turbo-model warning to local whisper runs — a remote provider can translate
                // fine and shouldn't trigger a warning about the local model path. (CodeRabbit.)
                if (translateForced
                    && HostWhisper(provider) != null
                    && !ModelCatalog.IsTranslationCapable(Plugin.Instance?.Configuration?.WhisperModelPath))
                {
                    _logger.LogWarning(
                        "Forced subtitles for {ItemName} will translate foreign dialogue to English, but the active " +
                        "whisper model \"{Model}\" is a turbo model not trained for translation and will emit the source " +
                        "language instead. Activate a non-turbo model (Large V3 or Medium) for English forced subtitles.",
                        item.Name, Path.GetFileName(Plugin.Instance?.Configuration?.WhisperModelPath));
                }

                var failedSegments = 0;
                var skippedSegments = 0;
                var skipUncovered = Plugin.Instance?.Configuration?.UncoveredForcedLines == UncoveredForcedLineAction.Skip;
                var qwenTranscribes = QwenTranscribes(provider);
                foreach (var segment in mergedSegments)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (skipUncovered && SkipsUncoveredForcedLine(qwenTranscribes, translateForced, segment.Language))
                    {
                        _logger.LogInformation(
                            "Leaving out foreign segment {Start:F1}s-{End:F1}s of {ItemName} [{Language}]: Qwen3-ASR does not cover that language, and the settings skip such lines",
                            segment.Start, segment.End, item.Name, segment.Language);
                        skippedSegments++;
                        continue;
                    }
                    var segDuration = segment.End - segment.Start;
                    var segmentPath = Path.Combine(tempDir, $"foreign_{segment.Start:F0}_{segment.End:F0}.wav");

                    try
                    {
                        await ExtractAudioChunkAsync(fullAudioPath, segmentPath, segment.Start, segDuration, cancellationToken);
                        var srtContent = await TranscribeForcedLineAsync(provider, segmentPath, segment.Language, translateForced, cancellationToken);

                        if (!string.IsNullOrWhiteSpace(srtContent))
                        {
                            var offsetContent = WhisperProvider.OffsetSrt(srtContent, segment.Start, entryNum);
                            forcedSrt.Append(offsetContent);
                            entryNum += WhisperProvider.CountSrtEntries(srtContent);
                        }
                    }
                    catch (Exception ex)
                    {
                        failedSegments++;
                        _logger.LogError(ex, "Failed to transcribe foreign segment {Start:F1}s-{End:F1}s [{Language}]",
                            segment.Start, segment.End, segment.Language);
                    }
                }

                // Step 8: Save forced SRT. A cancelled run must not read its empty buffer as "no speech" and
                // write the permanent marker: a killed whisper-cli returns what it had instead of throwing.
                cancellationToken.ThrowIfCancellationRequested();
                switch (EndOfForcedPass(forcedSrt.Length > 0, failedSegments))
                {
                    case ForcedPassEnd.Subtitle:
                        await WriteTextAtomicAsync(forcedSrtPath, forcedSrt.ToString(), CancellationToken.None);
                        _logger.LogInformation("Saved forced subtitle to {Path} ({Entries} entries)",
                            forcedSrtPath, entryNum - 1);
                        return (GenerationOutcome.Succeeded, null);
                    case ForcedPassEnd.NoForeignSpeech:
                        // Every foreign segment was transcribed and none held speech (music, effects, a stretch
                        // the detector misread): the title has no foreign dialogue to subtitle.
                        // A pass whose only foreign lines were left out by the skip setting says so in the marker,
                        // so switching the setting back to Whisper transcribes them on the next run.
                        await WriteTextAtomicAsync(noForeignMarkerPath, skippedSegments > 0 ? SkippedUncoveredMarker : "", CancellationToken.None);
                        _logger.LogInformation("Foreign segments of {ItemName} held no speech ({Count} transcribed), wrote no-foreign marker",
                            item.Name, mergedSegments.Count);
                        return (GenerationOutcome.Skipped, null);
                    default:
                        _logger.LogInformation("Foreign segments detected but no content transcribed for {ItemName} ({Failed} failed)", item.Name, failedSegments);
                        return (GenerationOutcome.Failed,
                            new InvalidOperationException($"Foreign segments were detected but produced no subtitle content: {item.Name}"));
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Cancelled forced subtitle generation for {ItemName}", item.Name);
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error generating forced subtitle for {ItemName}", item.Name);
                return (GenerationOutcome.Failed, ex);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempDir))
                    {
                        Directory.Delete(tempDir, recursive: true);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to cleanup temp directory: {Path}", tempDir);
                }
            }
        }

        /// <summary>
        /// Asks Jellyfin to pick up the new subtitle without making the job wait for it. A refresh lists the
        /// title's folder with Jellyfin's own enumeration, which follows every symbolic link there: in a flat
        /// movie folder full of links into a network share that took minutes per title, all of it while the job
        /// still held its worker. Queued, it runs in Jellyfin's refresh queue and the worker moves on.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Calls Jellyfin's provider manager")]
        private void QueueMetadataRefresh(BaseItem item)
        {
            try
            {
                BaseItem.ProviderManager.QueueRefresh(
                    item.Id, new MetadataRefreshOptions(new DirectoryService(BaseItem.FileSystem)), RefreshPriority.Normal);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not queue a metadata refresh for {ItemName}; Jellyfin shows the new subtitle after its next library scan", item.Name);
            }
        }

        /// <summary>
        /// Adapts a Jellyfin <see cref="Video"/> into a pure <see cref="VersionDescriptor"/> for
        /// same-cut comparison via <see cref="MediaVersionGrouping"/>.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Thin adapter over Jellyfin's Video entity")]
        internal static VersionDescriptor BuildVersionDescriptor(Video video)
            => new(
                video.Id,
                video.Path ?? string.Empty,
                MediaVersionGrouping.ParsePrimaryVersionId(video.PrimaryVersionId),
                video.RunTimeTicks,
                SubtitleStreamReader.GetAudioLanguages(video));

        /// <summary>
        /// Mirrors all plugin-owned <c>.srt</c> sidecars of <paramref name="primary"/> to every
        /// grouped alternate version that shares the same cut (runtime within 2 s, matching audio
        /// languages, matching edition tags). Different cuts are left alone so they can be
        /// transcribed independently. Best-effort: never fails the primary job.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Orchestrates Jellyfin library lookups and filesystem sidecar copies")]
        internal async Task MirrorSubtitlesToSameCutAlternatesAsync(Video primary, CancellationToken cancellationToken)
        {
            if (primary == null || string.IsNullOrEmpty(primary.Path))
            {
                return;
            }

            var alternates = ResolveAlternateVideos(primary);
            if (alternates.Count == 0)
            {
                return;
            }

            var primaryDesc = BuildVersionDescriptor(primary);
            foreach (var alternate in alternates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var altDesc = BuildVersionDescriptor(alternate);
                var (sameCut, reason) = MediaVersionGrouping.IsSameCut(primaryDesc, altDesc);
                if (!sameCut)
                {
                    _logger.LogDebug(
                        "Not mirroring subtitles from {Primary} to alternate {Alternate}: {Reason}",
                        primary.Path, alternate.Path, reason);
                    continue;
                }

                await MirrorSubtitlesToAlternateAsync(primary, alternate, cancellationToken);
            }
        }

        /// <summary>
        /// Copies any missing or updated plugin-owned <c>.srt</c> sidecars from
        /// <paramref name="primary"/> to <paramref name="alternate"/> and queues a metadata refresh
        /// on <paramref name="alternate"/> when at least one file was written. Serialized through
        /// <see cref="MirrorGate"/> so concurrent sweep and job mirrors never race a stale copy over
        /// a newer commit.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Filesystem sidecar copy and Jellyfin metadata refresh")]
        internal async Task<int> MirrorSubtitlesToAlternateAsync(Video primary, Video alternate, CancellationToken cancellationToken)
        {
            if (primary == null || alternate == null
                || string.IsNullOrEmpty(primary.Path) || string.IsNullOrEmpty(alternate.Path))
            {
                return 0;
            }

            var primaryDir = Path.GetDirectoryName(primary.Path);
            var primaryBase = Path.GetFileNameWithoutExtension(primary.Path);
            if (string.IsNullOrEmpty(primaryDir) || string.IsNullOrEmpty(primaryBase))
            {
                return 0;
            }

            await MirrorGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            var copied = 0;
            try
            {
                var config = Plugin.Instance?.Configuration;
                var label = config?.SubtitleLabel ?? SubtitleNaming.DefaultLabel;
                var template = SubtitleNaming.EffectiveTemplate(config?.SubtitleFilenameTemplate);
                var searchPattern = MediaVersionGrouping.SourceSubtitleSearchPattern(primaryBase, template);
                var primarySubs = FindGeneratedFiles(primary, primaryDir, searchPattern)
                    .Where(f => MediaVersionGrouping.IsPrimaryOwnedSubtitle(primary.Path, f, label, template))
                    .ToList();

                foreach (var sourcePath in primarySubs)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var mediaAdjacentTarget = MediaVersionGrouping.BuildMirroredSubtitlePath(
                        primary.Path, sourcePath, alternate.Path, label, template);
                    if (string.IsNullOrEmpty(mediaAdjacentTarget))
                    {
                        continue;
                    }

                    var targetPath = ResolveSubtitleSavePath(alternate, mediaAdjacentTarget);
                    if (string.Equals(sourcePath, targetPath, MediaVersionGrouping.DefaultPathComparison))
                    {
                        continue;
                    }

                    if (TryCopySidecarIfNewer(sourcePath, targetPath))
                    {
                        copied++;
                        _logger.LogInformation(
                            "Mirrored subtitle {Source} to same-cut alternate {Target}",
                            Path.GetFileName(sourcePath), targetPath);
                    }
                }

                // Also mirror .forced.noforeignlang markers so a same-cut alternate does not repeat
                // the forced-subtitle language-detection scan when the primary already confirmed no
                // foreign speech exists.
                var noForeignMarkers = FindGeneratedFiles(primary, primaryDir, primaryBase + ".*.forced.noforeignlang");
                foreach (var markerSource in noForeignMarkers)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var mediaAdjacentMarker = MediaVersionGrouping.BuildMirroredNoForeignMarkerPath(
                        primary.Path, markerSource, alternate.Path);
                    if (string.IsNullOrEmpty(mediaAdjacentMarker))
                    {
                        continue;
                    }

                    var markerTarget = ResolveSubtitleSavePath(alternate, mediaAdjacentMarker);
                    if (string.Equals(markerSource, markerTarget, MediaVersionGrouping.DefaultPathComparison))
                    {
                        continue;
                    }

                    TryCopySidecarIfNewer(markerSource, markerTarget);
                }
            }
            finally
            {
                if (copied > 0)
                {
                    QueueMetadataRefresh(alternate);
                }

                MirrorGate.Release();
            }

            return copied;
        }

        [ExcludeFromCodeCoverage(Justification = "Filesystem copy helper")]
        private bool TryCopySidecarIfNewer(string sourcePath, string targetPath)
        {
            try
            {
                var srcInfo = new FileInfo(sourcePath);
                if (!srcInfo.Exists)
                {
                    return false;
                }

                var dstInfo = new FileInfo(targetPath);
                if (!MediaVersionGrouping.NeedsMirrorWrite(
                        srcInfo.Length, srcInfo.LastWriteTimeUtc,
                        dstInfo.Exists, dstInfo.Exists ? dstInfo.Length : 0,
                        dstInfo.Exists ? dstInfo.LastWriteTimeUtc : DateTime.MinValue))
                {
                    return false;
                }

                var tmp = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.Copy(sourcePath, tmp, overwrite: true);
                    File.Move(tmp, targetPath, overwrite: true);
                    try { File.SetLastWriteTimeUtc(targetPath, srcInfo.LastWriteTimeUtc); } catch { /* best-effort */ }
                }
                catch
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best-effort */ }
                    throw;
                }

                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex, "Failed to mirror sidecar {Source} to same-cut alternate {Target}",
                    sourcePath, targetPath);
                return false;
            }
        }

        [ExcludeFromCodeCoverage(Justification = "Reads Jellyfin Video alternate links via ILibraryManager")]
        private List<Video> ResolveAlternateVideos(Video primary)
        {
            var result = new List<Video>();
            var seen = new HashSet<Guid> { primary.Id };

            void AddIfVideo(BaseItem? candidate)
            {
                if (candidate is Video alt && !string.IsNullOrEmpty(alt.Path) && seen.Add(alt.Id))
                {
                    result.Add(alt);
                }
            }

            try
            {
                if (primary.LinkedAlternateVersions != null)
                {
                    foreach (var linked in primary.LinkedAlternateVersions)
                    {
                        if (linked == null) continue;
                        BaseItem? found = null;
                        if (linked.ItemId.HasValue && linked.ItemId.Value != Guid.Empty)
                        {
                            found = _libraryManager.GetItemById(linked.ItemId.Value);
                        }
                        if (found == null && !string.IsNullOrEmpty(linked.Path))
                        {
                            found = _libraryManager.FindByPath(linked.Path, false);
                        }
                        AddIfVideo(found);
                    }
                }

                if (primary.LocalAlternateVersions != null)
                {
                    foreach (var altPath in primary.LocalAlternateVersions)
                    {
                        if (string.IsNullOrWhiteSpace(altPath)) continue;
                        AddIfVideo(_libraryManager.FindByPath(altPath, false));
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not resolve alternate versions for {ItemName}", primary.Name);
            }

            return result;
        }

        /// <summary>
        /// The transcript of one foreign line of a forced subtitle. A line in a language Qwen3-ASR does not
        /// cover goes to this server's Whisper (through the engine switch or the host-assisted row), on the
        /// full-model gate like every Whisper run. applyVad:false: the chunk is already an edge-trimmed speech window (it may span a few merged
        /// utterances); re-running whisper's VAD can filter a short window to zero segments and write an
        /// empty subtitle. Only the local engines run a VAD pass; a remote provider ignores it.
        /// </summary>
        internal static async Task<string> TranscribeForcedLineAsync(
            ISubtitleProvider provider, string segmentPath, string language, bool translateForced, CancellationToken cancellationToken)
        {
            return provider switch
            {
                WhisperProvider whisperProv => await whisperProv.TranscribeAsync(segmentPath, language, cancellationToken, translateForced, applyVad: false),
                EngineSwitchProvider switchProv => await switchProv.TranscribeAsync(segmentPath, language, cancellationToken, translateForced, applyVad: false),
                // A Qwen3-ASR server row: the host's Whisper translates the foreign lines of an English
                // title, and like every local run it must not re-run VAD on the chunk.
                // So does a line in a language the server's model does not cover.
                HostAssistedProvider assisted when translateForced || !QwenCovers(language)
                    => await assisted.Whisper.TranscribeAsync(segmentPath, language, cancellationToken, translateForced, applyVad: false),
                _ => await provider.TranscribeAsync(segmentPath, language, cancellationToken, translate: translateForced),
            };
        }

        /// <summary>True unless <paramref name="language"/> names a language Qwen3-ASR does not cover. Pure.</summary>
        internal static bool QwenCovers(string? language)
            => Qwen3Provider.NormalizeLanguage(language) is not { } code || Qwen3Catalog.Supports(code);

        /// <summary>
        /// Whether a forced pass translates its foreign lines into English: only on an English title (Whisper
        /// translates into English alone) and only while the setting is on. Pure.
        /// </summary>
        internal static bool ShouldTranslateForced(bool translateSetting, string? primaryLanguage)
            => translateSetting && LanguageIsEnglish(primaryLanguage);

        /// <summary>
        /// True when Qwen3-ASR transcribes this title: the local engine with Qwen3-ASR selected, or a
        /// Qwen3-ASR or akou server row.
        /// </summary>
        internal static bool QwenTranscribes(ISubtitleProvider? provider)
            => provider is HostAssistedProvider
                || provider is EngineSwitchProvider { Current: Qwen3Provider };

        /// <summary>
        /// A forced line that a Qwen3-ASR title leaves out when the settings skip uncovered lines: one in a
        /// language the model does not cover, that is not being translated into English (Qwen3-ASR has no
        /// translate task, so those always go to Whisper). Pure.
        /// </summary>
        internal static bool SkipsUncoveredForcedLine(bool qwenTranscribes, bool translate, string? language)
            => qwenTranscribes
                && !translate
                && Qwen3Provider.NormalizeLanguage(language) is { } code
                && !Qwen3Catalog.Supports(code);

        /// <summary>
        /// The no-foreign marker's content when the pass found foreign lines but the "lines Qwen3-ASR cannot
        /// transcribe" setting left them all out. An empty marker means no foreign speech at all.
        /// </summary>
        internal const string SkippedUncoveredMarker = "uncovered-lines-skipped";

        /// <summary>
        /// Whether a no-foreign marker still settles the forced pass: always for an empty marker, and for one
        /// written because uncovered lines were skipped only while the setting still skips them. Reads the
        /// marker; false when there is none.
        /// </summary>
        internal static bool NoForeignMarkerHolds(string markerPath, UncoveredForcedLineAction uncoveredLines)
        {
            try
            {
                if (!File.Exists(markerPath)) return false;
                return uncoveredLines == UncoveredForcedLineAction.Skip
                    || File.ReadAllText(markerPath).Trim() != SkippedUncoveredMarker;
            }
            catch (IOException) { return File.Exists(markerPath); }
            catch (UnauthorizedAccessException) { return true; }
        }

        /// <summary>How a forced pass that transcribed its foreign segments ends.</summary>
        internal enum ForcedPassEnd { Subtitle, NoForeignSpeech, Failed }

        /// <summary>
        /// Cues make a subtitle. No cues with every segment answered means those segments held no speech, so
        /// the title has no foreign dialogue and gets the no-foreign marker instead of failing on every run.
        /// No cues with a segment that failed is a failure, so the next run tries again. Pure.
        /// </summary>
        internal static ForcedPassEnd EndOfForcedPass(bool hasCues, int failedSegments)
            => hasCues ? ForcedPassEnd.Subtitle
                : failedSegments == 0 ? ForcedPassEnd.NoForeignSpeech
                : ForcedPassEnd.Failed;

        // ────────────────────────────────────────────────────────────
        //  Lyrics (LRC) generation for Audio items
        // ────────────────────────────────────────────────────────────

        /// <summary>
        /// Resolve and validate the media file path for a library item.
        /// Handles macOS Unicode normalization (NFD vs NFC) and provides
        /// diagnostic logging when the file cannot be found.
        /// </summary>
        private string? ResolveMediaPath(BaseItem item)
        {
            var rawPath = item.Path;

            if (string.IsNullOrEmpty(rawPath))
            {
                _logger.LogWarning(
                    "Media path is null/empty for item \"{ItemName}\" (Id={ItemId}, Type={ItemType})",
                    item.Name, item.Id, item.GetType().Name);
                return null;
            }

            // Try the path as-is first
            if (File.Exists(rawPath))
                return rawPath;

            // macOS APFS stores filenames in NFD (decomposed Unicode), but .NET
            // strings are NFC (composed). Normalize and retry.
            var normalized = rawPath.Normalize(System.Text.NormalizationForm.FormD);
            if (normalized != rawPath && File.Exists(normalized))
            {
                _logger.LogInformation(
                    "Resolved media path via Unicode normalization (NFD) for \"{ItemName}\"",
                    item.Name);
                return normalized;
            }

            // File genuinely not found — log diagnostics
            var dir = Path.GetDirectoryName(rawPath);
            var dirExists = !string.IsNullOrEmpty(dir) && Directory.Exists(dir);
            _logger.LogWarning(
                "Media file not found for item \"{ItemName}\": Path=\"{MediaPath}\", "
                + "DirectoryExists={DirExists}, ItemType={ItemType}",
                item.Name, rawPath, dirExists, item.GetType().Name);

            return null;
        }

        /// <summary>
        /// Generates LRC lyrics for an audio item by transcribing with whisper
        /// and converting the SRT output to LRC format.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Orchestrates FFmpeg + whisper processes for lyrics")]
        private async Task GenerateLyricsAsync(BaseItem item, ISubtitleProvider provider, string language, CancellationToken cancellationToken)
        {
            var mediaPath = ResolveMediaPath(item);
            if (mediaPath == null) return;

            // Resolve transcription language (use first detected or configured).
            // Jellyfin expects a single track.lrc sidecar, not per-language files.
            var languages = await ResolveLanguagesAsync(mediaPath, language, cancellationToken);
            var transcriptionLang = languages.FirstOrDefault() ?? "auto";

            var (outcome, error) = await GenerateLyricsForTrackAsync(item, provider, transcriptionLang, mediaPath, cancellationToken);

            if (outcome == GenerationOutcome.Failed)
            {
                throw new InvalidOperationException(
                    $"Lyrics generation failed for \"{item.Name}\".", error);
            }

            QueueMetadataRefresh(item);
        }

        [ExcludeFromCodeCoverage(Justification = "Orchestrates FFmpeg + whisper processes for lyrics track")]
        private async Task<(GenerationOutcome Outcome, Exception? Error)> GenerateLyricsForTrackAsync(
            BaseItem item, ISubtitleProvider provider, string lang,
            string mediaPath, CancellationToken cancellationToken)
        {
            var baseName = Path.GetFileNameWithoutExtension(mediaPath);
            var dir = Path.GetDirectoryName(mediaPath)!;
            // Jellyfin's LyricResolver expects track.lrc (matching the audio filename)
            var lrcPath = Path.Combine(dir, $"{baseName}.lrc");

            if (File.Exists(lrcPath))
            {
                _logger.LogInformation("Lyrics already exist for {ItemName}, skipping", item.Name);
                return (GenerationOutcome.Skipped, null);
            }

            var tempAudioPath = Path.Combine(Path.GetTempPath(), $"{item.Id}_{Guid.NewGuid()}.wav");
            _logger.LogInformation("Generating lyrics for {ItemName} [{Language}]", item.Name, lang);

            try
            {
                SubtitleQueueService.Instance.ReportPhase("Extracting audio");
                await ExtractAudioForTranscriptionAsync(mediaPath, tempAudioPath, lang, cancellationToken);
                SubtitleQueueService.Instance.ReportPhase("Transcribing");
                string srtContent = await provider.TranscribeAsync(tempAudioPath, lang, cancellationToken);
                string lrcContent = ConvertSrtToLrc(srtContent, item.Name);

                await WriteTextAtomicAsync(lrcPath, lrcContent, CancellationToken.None);
                _logger.LogInformation("Saved lyrics to {LrcPath}", lrcPath);
                return (GenerationOutcome.Succeeded, null);
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Cancelled lyrics generation for {ItemName} [{Language}]", item.Name, lang);
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error generating lyrics for {ItemName} [{Language}]", item.Name, lang);
                return (GenerationOutcome.Failed, ex);
            }
            finally
            {
                if (File.Exists(tempAudioPath))
                {
                    try { File.Delete(tempAudioPath); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete temp audio: {Path}", tempAudioPath); }
                }
            }
        }

        /// <summary>
        /// Converts SRT subtitle content to LRC lyrics format.
        /// LRC uses [MM:SS.cc] timestamps (start only, no end timestamps).
        /// </summary>
        /// <summary>
        /// The local whisper-cli provider behind <paramref name="provider"/>, or null for a remote one.
        /// This server's provider is an <see cref="EngineSwitchProvider"/> that wraps it; the detection
        /// paths (batched chunk detection, the small detection-model wait) run on Whisper whatever the
        /// transcription engine is, so they must see through the wrapper. Pure.
        /// </summary>
        internal static WhisperProvider? AsWhisper(ISubtitleProvider? provider)
            => provider as WhisperProvider ?? (provider as EngineSwitchProvider)?.Whisper;

        /// <summary>
        /// The host's Whisper provider involved in <paramref name="provider"/>: the local one behind this
        /// server's engine switch, or the one a Qwen3-ASR server row borrows for detection and English
        /// translation (<see cref="HostAssistedProvider"/>). Null for a worker that does both on its own.
        /// The detection paths and the turbo-model warning use it; <see cref="AsWhisper"/> says only
        /// whether the local Whisper transcribes. Pure.
        /// </summary>
        internal static WhisperProvider? HostWhisper(ISubtitleProvider? provider)
            => AsWhisper(provider) ?? (provider as HostAssistedProvider)?.Whisper;

        /// <summary>
        /// Seconds for an FFmpeg <c>-ss</c> / <c>-t</c> argument, always with a dot. The plain
        /// <c>ToString("F1")</c> follows the server culture, and a Spanish Jellyfin wrote
        /// <c>-ss 1213,9</c>, which FFmpeg refuses ("Invalid duration for option ss"), so every resume
        /// from a partial subtitle failed on that server. Pure.
        /// </summary>
        internal static string FfmpegSeconds(double seconds, int decimals)
            => seconds.ToString("F" + decimals.ToString(System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>
        /// R2 back-compat: when a run resumed from a LEGACY-named owned file that differs from the
        /// canonical path, the write that just succeeded holds its content at <paramref name="srtPath"/>,
        /// so the old sidecar goes, or an upgraded install keeps two owned full tracks for the language.
        /// Only after a successful save, and never throws: a failed delete leaves a harmless duplicate.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Filesystem delete with logging; the condition is the same one the single-pass path always used")]
        private void RemoveLegacyResumeSource(string? existingSrtPath, string srtPath)
        {
            if (existingSrtPath is null
                || string.Equals(existingSrtPath, srtPath, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(existingSrtPath))
            {
                return;
            }
            try
            {
                File.Delete(existingSrtPath);
                _logger.LogInformation("Removed legacy resume-source subtitle {LegacyPath} after writing {SrtPath}", existingSrtPath, srtPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete legacy resume-source subtitle {LegacyPath}; leaving it in place", existingSrtPath);
            }
        }

        /// <summary>
        /// The duration cap for one extraction: the window while more windows follow, none for the last
        /// one, which reads to the end of the file so the slack <see cref="WindowReachesEnd"/> allows is
        /// still transcribed. Pure.
        /// </summary>
        internal static double ExtractionCapSeconds(bool moreRemains, double windowSeconds)
            => moreRemains && windowSeconds > 0 ? windowSeconds : 0;

        /// <summary>Seconds of audio per window for an engine that keeps no partial output.</summary>
        internal const double EngineWindowSeconds = 600;

        /// <summary>
        /// The window length for <paramref name="provider"/>, or 0 for one pass over the whole title.
        /// This server's Qwen3-ASR engine takes <paramref name="localQwen3WindowSeconds"/>: crispasr writes its
        /// subtitle only when it finishes, so playback would cancel a whole title. An akou row takes its own
        /// setting: an akou job is never stopped for a later one, so a whole title would hold the server from
        /// its other clients for as long as it takes. whisper-cli writes as it goes, and other remote workers
        /// are not paused by playback. Pure.
        /// </summary>
        internal static double WindowSecondsFor(ISubtitleProvider? provider, double localQwen3WindowSeconds = EngineWindowSeconds)
            => provider switch
            {
                EngineSwitchProvider { Current: Qwen3Provider } => localQwen3WindowSeconds,
                HostAssistedProvider { Remote: RemoteWhisperProvider { Dialect: WorkerDialect.Akou } akou } => akou.AkouWindowSeconds,
                _ => 0,
            };

        /// <summary>True when this window is the last one: no windows at all, or it covers the end (within the 30 s the completeness check allows). Pure.</summary>
        internal static bool WindowReachesEnd(double windowStartSeconds, double windowSeconds, double mediaDurationSeconds)
            => windowSeconds <= 0 || mediaDurationSeconds <= 0 || windowStartSeconds + windowSeconds >= mediaDurationSeconds - 30;

        /// <summary>The pad before a held-back cue at which the next window starts.</summary>
        internal const double HeldCuePadSeconds = 0.2;

        /// <summary>
        /// Splits the last cue off an SRT: the text without it, that cue's start in seconds, how many
        /// cues there were, and the held cue's own text and length. With fewer than two cues nothing is
        /// split and the start is -1. Pure.
        /// </summary>
        internal static (string Head, double LastCueStartSeconds, int CueCount, string? LastCueText, double LastCueDurationSeconds) SplitOffLastCue(string? srt)
        {
            if (string.IsNullOrWhiteSpace(srt)) return (srt ?? "", -1, 0, null, 0);
            var blocks = System.Text.RegularExpressions.Regex
                .Split(srt.Replace("\r\n", "\n").Trim(), @"\n[ \t]*\n")
                .Where(b => b.Contains("-->", StringComparison.Ordinal))
                .ToList();
            if (blocks.Count < 2) return (srt, -1, blocks.Count, null, 0);
            var last = blocks[^1];
            var m = System.Text.RegularExpressions.Regex.Match(last,
                @"(\d{2}):(\d{2}):(\d{2})[,.](\d{3})\s*-->\s*(\d{2}):(\d{2}):(\d{2})[,.](\d{3})[^\n]*\n?");
            if (!m.Success) return (srt, -1, blocks.Count, null, 0);
            static double T(System.Text.RegularExpressions.Match x, int g)
                => int.Parse(x.Groups[g].Value, System.Globalization.CultureInfo.InvariantCulture) * 3600
                 + int.Parse(x.Groups[g + 1].Value, System.Globalization.CultureInfo.InvariantCulture) * 60
                 + int.Parse(x.Groups[g + 2].Value, System.Globalization.CultureInfo.InvariantCulture)
                 + int.Parse(x.Groups[g + 3].Value, System.Globalization.CultureInfo.InvariantCulture) / 1000.0;
            var start = T(m, 1);
            var end = T(m, 5);
            var text = last[(m.Index + m.Length)..].Trim();
            return (string.Join("\n\n", blocks.Take(blocks.Count - 1)), start, blocks.Count, text, Math.Max(0, end - start));
        }

        /// <summary>
        /// Puts a held-back cue back at the head of the window that was meant to transcribe it again,
        /// when that window did not: it has no cues, or its first cue starts more than a second after the
        /// held cue would have ended. The window starts <see cref="HeldCuePadSeconds"/> before the held
        /// cue, so in window time the cue runs from the pad for its own length. Otherwise the window is
        /// returned unchanged, because it carries the stretch itself. Pure.
        /// </summary>
        internal static string RestoreHeldCue(string? windowSrt, string? heldCueText, double heldCueDurationSeconds)
        {
            var window = windowSrt ?? "";
            if (string.IsNullOrWhiteSpace(heldCueText)) return window;
            var heldEnd = HeldCuePadSeconds + Math.Max(heldCueDurationSeconds, 0.5);
            var first = System.Text.RegularExpressions.Regex.Match(window, @"(\d{2}):(\d{2}):(\d{2})[,.](\d{3})\s*-->");
            if (first.Success)
            {
                var firstStart = int.Parse(first.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) * 3600
                    + int.Parse(first.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) * 60
                    + int.Parse(first.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture)
                    + int.Parse(first.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture) / 1000.0;
                if (firstStart <= heldEnd + 1.0) return window;   // the window covers the held stretch
            }
            static string Stamp(double seconds)
            {
                var ms = (long)Math.Round(seconds * 1000);
                return string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00},{3:000}",
                    ms / 3600000, ms / 60000 % 60, ms / 1000 % 60, ms % 1000);
            }
            var held = $"1\n{Stamp(HeldCuePadSeconds)} --> {Stamp(heldEnd)}\n{heldCueText.Trim()}";
            if (!first.Success) return held;
            return held + "\n\n" + Providers.WhisperProvider.OffsetSrt(window, 0, 2).Trim();
        }

        /// <summary>
        /// Where the next window starts. With two or more cues the last one is held back and the next
        /// window starts 0.2 s before it, at a cue boundary, as long as that moves forward by more than a
        /// second; otherwise (silence, one cue, or a cue that fills the window) the next window starts
        /// where this one ended, so a run always advances. Times are media seconds;
        /// <paramref name="lastCueStartInWindow"/> is relative to the window. Pure.
        /// </summary>
        internal static (double NextStartSeconds, bool DropLastCue) PlanNextWindow(
            double windowStartSeconds, double windowSeconds, int cueCount, double lastCueStartInWindow)
        {
            const double pad = HeldCuePadSeconds;
            if (cueCount >= 2 && lastCueStartInWindow - pad > 1.0)
            {
                return (windowStartSeconds + lastCueStartInWindow - pad, true);
            }
            return (windowStartSeconds + windowSeconds, false);
        }

        internal static string ConvertSrtToLrc(string srtContent, string? title = null)
        {
            var sb = new StringBuilder();

            if (!string.IsNullOrEmpty(title))
                sb.AppendLine($"[ti:{title}]");
            sb.AppendLine("[by:WhisperSubs]");
            sb.AppendLine();

            var entries = Regex.Split(srtContent.Trim(), @"\r?\n\r?\n");
            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry)) continue;

                var lines = entry.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length < 3) continue;

                // Line 0: sequence number
                // Line 1: timestamp (00:01:23,456 --> 00:01:25,789)
                // Line 2+: text
                var timestampMatch = Regex.Match(lines[1], @"(\d{2}):(\d{2}):(\d{2})[,.](\d{3})");
                if (!timestampMatch.Success) continue;

                int hours = int.Parse(timestampMatch.Groups[1].Value);
                int minutes = int.Parse(timestampMatch.Groups[2].Value);
                int seconds = int.Parse(timestampMatch.Groups[3].Value);
                int millis = int.Parse(timestampMatch.Groups[4].Value);

                int totalMinutes = hours * 60 + minutes;
                int centiseconds = millis / 10;

                var text = string.Join(" ", lines.Skip(2)).Trim();
                if (!string.IsNullOrEmpty(text))
                {
                    sb.AppendLine($"[{totalMinutes:D2}:{seconds:D2}.{centiseconds:D2}]{text}");
                }
            }

            return sb.ToString();
        }

        // ────────────────────────────────────────────────────────────
        //  VAD / Chunking helpers
        // ────────────────────────────────────────────────────────────

        /// <summary>
        /// Uses FFmpeg silencedetect to find speech segments in an audio file.
        /// Returns a list of (start, end) time ranges where speech is present.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Spawns FFmpeg silencedetect process")]
        private async Task<List<(double Start, double End)>> DetectSpeechSegmentsAsync(
            string audioPath, double totalDuration, CancellationToken cancellationToken)
        {
            var ffmpegPath = FindFfmpegExecutable();
            if (ffmpegPath == null)
            {
                _logger.LogWarning("FFmpeg not found, cannot run VAD");
                return new List<(double, double)>();
            }

            // silencedetect: noise threshold -30dB, minimum silence duration 0.5s
            var startInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add(audioPath);
            startInfo.ArgumentList.Add("-af");
            startInfo.ArgumentList.Add("silencedetect=noise=-30dB:d=0.5");
            startInfo.ArgumentList.Add("-f");
            startInfo.ArgumentList.Add("null");
            startInfo.ArgumentList.Add("-");
            using var process = new Process { StartInfo = startInfo };

            var errorBuilder = new StringBuilder();
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) errorBuilder.AppendLine(e.Data); };

            process.Start();
            using var tracked = EngineProcessSuspender.Default.Track(process.Id);   // pause-on-playback stops it, never kills it
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            // Flush async pipe buffers
            process.WaitForExit();

            var output = errorBuilder.ToString();

            // Parse silence intervals from ffmpeg stderr
            var silenceIntervals = new List<(double Start, double End)>();
            double? currentSilenceStart = null;

            foreach (var line in output.Split('\n'))
            {
                var startMatch = Regex.Match(line, @"silence_start:\s*([\d.]+)");
                if (startMatch.Success)
                {
                    currentSilenceStart = double.Parse(startMatch.Groups[1].Value,
                        System.Globalization.CultureInfo.InvariantCulture);
                    continue;
                }

                var endMatch = Regex.Match(line, @"silence_end:\s*([\d.]+)");
                if (endMatch.Success && currentSilenceStart.HasValue)
                {
                    var silenceEnd = double.Parse(endMatch.Groups[1].Value,
                        System.Globalization.CultureInfo.InvariantCulture);
                    silenceIntervals.Add((currentSilenceStart.Value, silenceEnd));
                    currentSilenceStart = null;
                }
            }

            // Handle trailing silence (silence_start without matching silence_end)
            if (currentSilenceStart.HasValue)
            {
                silenceIntervals.Add((currentSilenceStart.Value, totalDuration));
            }

            // Invert silence intervals to get speech segments
            var speechSegments = new List<(double Start, double End)>();
            double lastEnd = 0;

            foreach (var silence in silenceIntervals)
            {
                if (silence.Start > lastEnd + 0.1) // Min 100ms speech segment
                {
                    speechSegments.Add((lastEnd, silence.Start));
                }
                lastEnd = silence.End;
            }

            if (lastEnd < totalDuration - 0.1)
            {
                speechSegments.Add((lastEnd, totalDuration));
            }

            // If no silence was detected, treat the entire audio as one speech segment
            if (silenceIntervals.Count == 0 && totalDuration > 0)
            {
                speechSegments.Add((0, totalDuration));
            }

            _logger.LogInformation("VAD: {SilenceCount} silence intervals → {SpeechCount} speech segments in {Duration:F0}s audio",
                silenceIntervals.Count, speechSegments.Count, totalDuration);

            return speechSegments;
        }

        /// <summary>
        /// Groups speech segments into chunks of approximately targetDuration seconds,
        /// splitting only at silence boundaries (between speech segments).
        /// </summary>
        private static List<(double Start, double End)> GroupSpeechIntoChunks(
            List<(double Start, double End)> speechSegments, double targetDuration = 30.0)
        {
            var chunks = new List<(double Start, double End)>();
            if (speechSegments.Count == 0) return chunks;

            double chunkStart = speechSegments[0].Start;
            double chunkEnd = speechSegments[0].End;

            for (int i = 1; i < speechSegments.Count; i++)
            {
                var segment = speechSegments[i];

                if (segment.End - chunkStart <= targetDuration)
                {
                    // Extend current chunk
                    chunkEnd = segment.End;
                }
                else
                {
                    // Finalize current chunk
                    chunks.Add((chunkStart, chunkEnd));
                    chunkStart = segment.Start;
                    chunkEnd = segment.End;
                }
            }

            // Don't forget the last chunk
            chunks.Add((chunkStart, chunkEnd));

            return chunks;
        }

        /// <summary>
        /// Fallback: generate fixed-duration chunks when VAD is unavailable.
        /// </summary>
        private static List<(double Start, double End)> GenerateFixedChunks(double totalDuration, double chunkDuration)
        {
            var chunks = new List<(double Start, double End)>();
            for (double start = 0; start < totalDuration; start += chunkDuration)
            {
                chunks.Add((start, Math.Min(start + chunkDuration, totalDuration)));
            }
            return chunks;
        }

        /// <summary>
        /// Merges consecutive foreign chunks with the same language and small gaps (&lt;5s).
        /// </summary>
        private static List<(double Start, double End, string Language)> MergeForeignChunks(
            List<(double Start, double End, string Language)> chunks)
        {
            if (chunks.Count == 0) return new List<(double, double, string)>();

            var merged = new List<(double Start, double End, string Language)>();
            var current = chunks[0];

            for (int i = 1; i < chunks.Count; i++)
            {
                if (string.Equals(chunks[i].Language, current.Language, StringComparison.OrdinalIgnoreCase)
                    && chunks[i].Start - current.End < 5.0)
                {
                    // Merge: extend current segment
                    current = (current.Start, chunks[i].End, current.Language);
                }
                else
                {
                    merged.Add(current);
                    current = chunks[i];
                }
            }
            merged.Add(current);

            return merged;
        }

        /// <summary>
        /// Extracts an audio chunk from a WAV file using FFmpeg.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Spawns FFmpeg process for audio extraction")]
        private async Task ExtractAudioChunkAsync(
            string sourceAudioPath, string outputPath,
            double startSeconds, double durationSeconds,
            CancellationToken cancellationToken)
        {
            var ffmpegPath = FindFfmpegExecutable();
            if (ffmpegPath == null) throw new InvalidOperationException("FFmpeg not found");

            var startInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-ss");
            startInfo.ArgumentList.Add(FfmpegSeconds(startSeconds, 3));
            startInfo.ArgumentList.Add("-t");
            startInfo.ArgumentList.Add(FfmpegSeconds(durationSeconds, 3));
            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add(sourceAudioPath);
            startInfo.ArgumentList.Add("-acodec");
            startInfo.ArgumentList.Add("pcm_s16le");
            startInfo.ArgumentList.Add("-ac");
            startInfo.ArgumentList.Add("1");
            startInfo.ArgumentList.Add("-ar");
            startInfo.ArgumentList.Add("16000");
            startInfo.ArgumentList.Add("-y");
            startInfo.ArgumentList.Add(outputPath);

            using var process = new Process { StartInfo = startInfo };

            process.Start();
            using var tracked = EngineProcessSuspender.Default.Track(process.Id);   // pause-on-playback stops it, never kills it
            process.BeginErrorReadLine();

            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            process.WaitForExit();

            if (process.ExitCode != 0 || !File.Exists(outputPath))
            {
                throw new InvalidOperationException(
                    $"Failed to extract audio chunk at {startSeconds:F1}s ({durationSeconds:F1}s)");
            }
        }

        // ────────────────────────────────────────────────────────────
        //  Existing helpers (language detection, audio extraction, etc.)
        // ────────────────────────────────────────────────────────────

        /// <summary>
        /// Resolves the target language(s) for subtitle generation.
        /// "auto" detects languages from the media's audio streams via FFprobe.
        /// A specific language code (e.g. "es") is returned as-is.
        /// </summary>
        public async Task<List<string>> ResolveLanguagesAsync(string mediaPath, string language, CancellationToken cancellationToken)
        {
            if (!string.Equals(language, "auto", StringComparison.OrdinalIgnoreCase))
            {
                return new List<string> { language };
            }

            var detected = await DetectAudioLanguagesAsync(mediaPath, cancellationToken);
            if (detected.Count > 0)
            {
                return detected;
            }

            // FFprobe could not determine the language — let whisper auto-detect
            _logger.LogInformation("No audio language tags found in {Path}, falling back to whisper auto-detection", mediaPath);
            return new List<string> { "auto" };
        }

        /// <summary>
        /// Uses FFprobe to extract audio stream language tags from a media file.
        /// Returns distinct ISO 639-1 language codes (e.g. "es", "en").
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Spawns FFprobe process")]
        public async Task<List<string>> DetectAudioLanguagesAsync(string mediaPath, CancellationToken cancellationToken)
        {
            var ffprobePath = FindFfprobeExecutable();
            if (ffprobePath == null)
            {
                _logger.LogWarning("FFprobe not found, cannot detect audio languages");
                return new List<string>();
            }

            var probeInfo = new ProcessStartInfo
            {
                FileName = ffprobePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            probeInfo.ArgumentList.Add("-v");
            probeInfo.ArgumentList.Add("quiet");
            probeInfo.ArgumentList.Add("-print_format");
            probeInfo.ArgumentList.Add("json");
            probeInfo.ArgumentList.Add("-show_streams");
            probeInfo.ArgumentList.Add("-select_streams");
            probeInfo.ArgumentList.Add("a");
            probeInfo.ArgumentList.Add(mediaPath);

            using var process = new Process { StartInfo = probeInfo };

            var outputBuilder = new StringBuilder();
            process.OutputDataReceived += (_, e) => { if (e.Data != null) outputBuilder.AppendLine(e.Data); };

            process.Start();
            process.BeginOutputReadLine();

            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            process.WaitForExit();

            if (process.ExitCode != 0)
            {
                _logger.LogWarning("FFprobe exited with code {Code} for {Path}", process.ExitCode, mediaPath);
                return new List<string>();
            }

            List<string> languages;
            try
            {
                languages = ParseAudioLanguages(outputBuilder.ToString());
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Failed to parse FFprobe output for {Path}", mediaPath);
                languages = new List<string>();
            }

            _logger.LogInformation("Detected audio languages for {Path}: [{Languages}]", mediaPath, string.Join(", ", languages));
            return languages;
        }

        /// <summary>
        /// The distinct whisper languages in FFprobe's <c>-show_streams</c> JSON, in stream order. A tag
        /// that names no single language whisper knows ("und", "mul", "zxx", "mis", blank, or a code
        /// whisper-cli rejects) is left out, so a title with only such tags resolves to "auto" and
        /// whisper detects the language itself. Throws <see cref="JsonException"/> on malformed JSON. Pure.
        /// </summary>
        internal static List<string> ParseAudioLanguages(string ffprobeJson)
        {
            var languages = new List<string>();
            using var doc = JsonDocument.Parse(ffprobeJson);
            if (!doc.RootElement.TryGetProperty("streams", out var streams)) return languages;
            foreach (var stream in streams.EnumerateArray())
            {
                if (stream.TryGetProperty("tags", out var tags)
                    && tags.TryGetProperty("language", out var langProp)
                    && langProp.ValueKind == JsonValueKind.String
                    && SubtitleInventory.WhisperLanguageForAudioTag(langProp.GetString()) is { } code
                    && !languages.Contains(code))
                {
                    languages.Add(code);
                }
            }
            return languages;
        }

        [ExcludeFromCodeCoverage(Justification = "Spawns FFprobe process")]
        private async Task<int> FindAudioStreamIndexAsync(string mediaPath, string language, CancellationToken cancellationToken)
        {
            var ffprobePath = FindFfprobeExecutable();
            if (ffprobePath == null) return -1;

            var probeInfo = new ProcessStartInfo
            {
                FileName = ffprobePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            probeInfo.ArgumentList.Add("-v");
            probeInfo.ArgumentList.Add("quiet");
            probeInfo.ArgumentList.Add("-print_format");
            probeInfo.ArgumentList.Add("json");
            probeInfo.ArgumentList.Add("-show_streams");
            probeInfo.ArgumentList.Add("-select_streams");
            probeInfo.ArgumentList.Add("a");
            probeInfo.ArgumentList.Add(mediaPath);

            using var process = new Process { StartInfo = probeInfo };

            var outputBuilder = new StringBuilder();
            process.OutputDataReceived += (_, e) => { if (e.Data != null) outputBuilder.AppendLine(e.Data); };

            process.Start();
            process.BeginOutputReadLine();

            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            process.WaitForExit();

            if (process.ExitCode != 0) return -1;

            return ResolveAudioStreamIndex(outputBuilder.ToString(), language);
        }

        internal static int ResolveAudioStreamIndex(string ffprobeJson, string language)
        {
            try
            {
                using var doc = JsonDocument.Parse(ffprobeJson);
                if (doc.RootElement.TryGetProperty("streams", out var streams))
                {
                    int audioIndex = 0;
                    int defaultIndex = -1;
                    foreach (var stream in streams.EnumerateArray())
                    {
                        if (stream.TryGetProperty("disposition", out var disposition)
                            && disposition.TryGetProperty("default", out var defaultProperty)
                            && defaultProperty.TryGetInt32(out var isDefault)
                            && isDefault == 1)
                        {
                            defaultIndex = audioIndex;
                        }
                        if (!string.Equals(language, "auto", StringComparison.OrdinalIgnoreCase)
                            && stream.TryGetProperty("tags", out var tags) &&
                            tags.TryGetProperty("language", out var langProp))
                        {
                            var lang = langProp.GetString();
                            if (!string.IsNullOrEmpty(lang) &&
                                string.Equals(NormalizeLanguageCode(lang), language, StringComparison.OrdinalIgnoreCase))
                            {
                                return audioIndex;
                            }
                        }
                        audioIndex++;
                    }
                    return defaultIndex >= 0 ? defaultIndex : (audioIndex > 0 ? 0 : -1);
                }
            }
            catch (JsonException) { }

            return -1;
        }

        [ExcludeFromCodeCoverage(Justification = "Orchestrates FFprobe stream lookup")]
        private async Task<int> ResolveAudioStreamIndexAsync(
            string mediaPath, string? targetLanguage, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(targetLanguage)
                || string.Equals(targetLanguage, "auto", StringComparison.OrdinalIgnoreCase))
            {
                return await FindAudioStreamIndexAsync(mediaPath, "auto", cancellationToken);
            }

            var streamIndex = await FindAudioStreamIndexAsync(mediaPath, targetLanguage, cancellationToken);
            return streamIndex;
        }

        [ExcludeFromCodeCoverage(Justification = "Spawns FFmpeg process for audio extraction")]
        private async Task ExtractAudioAsync(
            string videoPath,
            string outputAudioPath,
            string? targetLanguage,
            CancellationToken cancellationToken,
            double startOffsetSeconds = 0,
            int audioStreamIndex = -1,
            int sampleRate = 16000,
            double maxDurationSeconds = 0)
        {
            var ffmpegPath = FindFfmpegExecutable();
            if (ffmpegPath == null)
            {
                throw new InvalidOperationException(
                    "FFmpeg not found. Ensure ffmpeg is installed and available in PATH or at /usr/lib/jellyfin-ffmpeg/ffmpeg");
            }

            var extractInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            if (startOffsetSeconds > 0)
            {
                extractInfo.ArgumentList.Add("-ss");
                extractInfo.ArgumentList.Add(FfmpegSeconds(startOffsetSeconds, 1));
            }
            // An input-side -t: FFmpeg stops reading the container after the window, so a ten-minute
            // window of a 30 GB remux costs minutes of disk, not the whole file.
            if (maxDurationSeconds > 0)
            {
                extractInfo.ArgumentList.Add("-t");
                extractInfo.ArgumentList.Add(FfmpegSeconds(maxDurationSeconds, 1));
            }

            extractInfo.ArgumentList.Add("-i");
            extractInfo.ArgumentList.Add(videoPath);

            var streamIndex = audioStreamIndex;
            if (streamIndex < 0
                && !string.IsNullOrEmpty(targetLanguage)
                && !string.Equals(targetLanguage, "auto", StringComparison.OrdinalIgnoreCase))
            {
                streamIndex = await FindAudioStreamIndexAsync(videoPath, targetLanguage, cancellationToken);
            }
            if (streamIndex >= 0)
            {
                extractInfo.ArgumentList.Add("-map");
                extractInfo.ArgumentList.Add($"0:a:{streamIndex}");
                _logger.LogInformation("Selected audio stream {Index} for language {Language}", streamIndex, targetLanguage);
            }

            extractInfo.ArgumentList.Add("-vn");
            extractInfo.ArgumentList.Add("-acodec");
            extractInfo.ArgumentList.Add("pcm_s16le");
            extractInfo.ArgumentList.Add("-ac");
            extractInfo.ArgumentList.Add("1");
            extractInfo.ArgumentList.Add("-ar");
            extractInfo.ArgumentList.Add(sampleRate.ToString());
            extractInfo.ArgumentList.Add("-y");
            extractInfo.ArgumentList.Add(outputAudioPath);

            _logger.LogInformation("Running FFmpeg: {Path} {Arguments}", ffmpegPath,
                string.Join(" ", extractInfo.ArgumentList));

            using var process = new Process { StartInfo = extractInfo };

            var errorBuilder = new StringBuilder();
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    errorBuilder.AppendLine(e.Data);
                    _logger.LogDebug("FFmpeg: {Output}", e.Data);
                }
            };

            process.Start();
            using var tracked = EngineProcessSuspender.Default.Track(process.Id);   // pause-on-playback stops it, never kills it
            process.BeginErrorReadLine();

            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            process.WaitForExit();

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"FFmpeg failed with exit code {process.ExitCode}. Error: {errorBuilder}");
            }

            if (!File.Exists(outputAudioPath))
            {
                throw new FileNotFoundException($"Audio extraction failed. Output not found: {outputAudioPath}");
            }

            _logger.LogInformation("Extracted audio to {AudioPath}", outputAudioPath);
        }

        /// <summary>
        /// Wraps <see cref="ExtractAudioAsync"/> with an optional vocal-separation pass: when
        /// <see cref="PluginConfiguration.EnableVocalSeparation"/> is on, audio is extracted at the
        /// 44.1 kHz BSRoformer.cpp requires, separated into an isolated vocal track, then downsampled
        /// to the plugin's standard 16 kHz mono — so <paramref name="outputAudioPath"/> always ends up
        /// in the same format whisper expects, whether or not separation ran. Separation is best-effort:
        /// if the binary/model aren't configured, or the process fails, transcription proceeds on the
        /// original (unseparated) audio instead of failing the job. Not used for the shorter
        /// forced-subtitle/language-detection probes, which stay on the original extraction path.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Orchestrates FFmpeg extraction and the bs_roformer-cli process")]
        private async Task ExtractAudioForTranscriptionAsync(
            string videoPath,
            string outputAudioPath,
            string? targetLanguage,
            CancellationToken cancellationToken,
            double startOffsetSeconds = 0,
            int audioStreamIndex = -1,
            double maxDurationSeconds = 0)
        {
            var config = Plugin.Instance?.Configuration;
            if (config?.EnableVocalSeparation != true)
            {
                await ExtractAudioAsync(videoPath, outputAudioPath, targetLanguage, cancellationToken, startOffsetSeconds, audioStreamIndex, maxDurationSeconds: maxDurationSeconds);
                return;
            }

            var separationProvider = new VocalSeparationProvider(
                _logger, config.VocalSeparationBinaryPath, config.VocalSeparationModelPath,
                config.VocalSeparationOverlap, config.VocalSeparationChunkSize,
                config.JobTimeoutRealtimeFactor, config.JobMinTimeoutSeconds, config.JobMaxTimeoutHours);
            if (!separationProvider.IsConfigured)
            {
                _logger.LogDebug("Vocal separation enabled but binary/model not configured; using original audio.");
                await ExtractAudioAsync(videoPath, outputAudioPath, targetLanguage, cancellationToken, startOffsetSeconds, audioStreamIndex, maxDurationSeconds: maxDurationSeconds);
                return;
            }

            await VocalSeparationGate.WaitAsync(cancellationToken);
            try
            {
                var rawPath = outputAudioPath + ".raw.wav";
                var vocalsPath = outputAudioPath + ".vocals.wav";
                try
                {
                    await ExtractAudioAsync(
                        videoPath, rawPath, targetLanguage, cancellationToken, startOffsetSeconds, audioStreamIndex,
                        sampleRate: VocalSeparationProvider.RequiredSampleRate, maxDurationSeconds: maxDurationSeconds);

                    SubtitleQueueService.Instance.ReportPhase("Separating vocals");
                    var separated = await separationProvider.SeparateAsync(rawPath, vocalsPath, cancellationToken);

                    var sourceForResample = separated ? vocalsPath : rawPath;
                    try
                    {
                        await ExtractAudioAsync(sourceForResample, outputAudioPath, null, cancellationToken, sampleRate: 16000);
                    }
                    catch (Exception ex) when (separated && ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex,
                            "Separated audio could not be converted for transcription; retrying with the original audio.");
                        if (File.Exists(outputAudioPath))
                        {
                            try { File.Delete(outputAudioPath); } catch { /* FFmpeg will overwrite best-effort */ }
                        }
                        await ExtractAudioAsync(rawPath, outputAudioPath, null, cancellationToken, sampleRate: 16000);
                    }
                }
                finally
                {
                    if (File.Exists(rawPath)) { try { File.Delete(rawPath); } catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete temp audio: {Path}", rawPath); } }
                    if (File.Exists(vocalsPath)) { try { File.Delete(vocalsPath); } catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete temp audio: {Path}", vocalsPath); } }
                }
            }
            finally
            {
                VocalSeparationGate.Release();
            }
        }

        [ExcludeFromCodeCoverage(Justification = "Spawns FFprobe process for duration query")]
        private async Task<double> GetMediaDurationAsync(string mediaPath, CancellationToken cancellationToken)
        {
            var ffprobePath = FindFfprobeExecutable();
            if (ffprobePath == null) return 0;

            var durationInfo = new ProcessStartInfo
            {
                FileName = ffprobePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            durationInfo.ArgumentList.Add("-v");
            durationInfo.ArgumentList.Add("quiet");
            durationInfo.ArgumentList.Add("-print_format");
            durationInfo.ArgumentList.Add("json");
            durationInfo.ArgumentList.Add("-show_format");
            durationInfo.ArgumentList.Add(mediaPath);

            using var process = new Process { StartInfo = durationInfo };

            var outputBuilder = new StringBuilder();
            process.OutputDataReceived += (_, e) => { if (e.Data != null) outputBuilder.AppendLine(e.Data); };

            process.Start();
            process.BeginOutputReadLine();

            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            process.WaitForExit();

            if (process.ExitCode != 0) return 0;

            try
            {
                using var doc = JsonDocument.Parse(outputBuilder.ToString());
                if (doc.RootElement.TryGetProperty("format", out var format) &&
                    format.TryGetProperty("duration", out var durationProp))
                {
                    if (double.TryParse(durationProp.GetString(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var duration))
                    {
                        return duration;
                    }
                }
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Failed to parse FFprobe duration for {Path}", mediaPath);
            }

            return 0;
        }

        /// <summary>
        /// Uses FFprobe to read the selected audio stream's start_time (seconds).
        /// Returns the value, or 0 on any failure / unparseable / negative.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Spawns FFprobe process for audio start_time query")]
        private async Task<double> GetAudioStartTimeAsync(
            string mediaPath, int audioStreamIndex, CancellationToken cancellationToken)
        {
            var ffprobePath = FindFfprobeExecutable();
            if (ffprobePath == null) return 0;

            var startTimeInfo = new ProcessStartInfo
            {
                FileName = ffprobePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startTimeInfo.ArgumentList.Add("-v");
            startTimeInfo.ArgumentList.Add("error");
            startTimeInfo.ArgumentList.Add("-select_streams");
            startTimeInfo.ArgumentList.Add($"a:{Math.Max(0, audioStreamIndex)}");
            startTimeInfo.ArgumentList.Add("-show_entries");
            startTimeInfo.ArgumentList.Add("stream=start_time");
            startTimeInfo.ArgumentList.Add("-of");
            startTimeInfo.ArgumentList.Add("default=noprint_wrappers=1:nokey=1");
            startTimeInfo.ArgumentList.Add(mediaPath);

            using var process = new Process { StartInfo = startTimeInfo };

            var outputBuilder = new StringBuilder();
            process.OutputDataReceived += (_, e) => { if (e.Data != null) outputBuilder.AppendLine(e.Data); };
            // Drain stderr too so a full pipe can never deadlock WaitForExitAsync (consistent with
            // GetMediaDurationAsync / DetectSpeechSegmentsAsync). Content is unused (-v error).
            process.ErrorDataReceived += (_, _) => { };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            process.WaitForExit();

            if (process.ExitCode != 0) return 0;

            if (double.TryParse(outputBuilder.ToString().Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var startTime)
                && startTime > 0)
            {
                return startTime;
            }

            return 0;
        }

        [ExcludeFromCodeCoverage(Justification = "Spawns FFprobe process for container start_time query")]
        private async Task<double> GetContainerStartTimeAsync(
            string mediaPath, CancellationToken cancellationToken)
        {
            var ffprobePath = FindFfprobeExecutable();
            if (ffprobePath == null) return 0;

            var startTimeInfo = new ProcessStartInfo
            {
                FileName = ffprobePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startTimeInfo.ArgumentList.Add("-v");
            startTimeInfo.ArgumentList.Add("error");
            startTimeInfo.ArgumentList.Add("-show_entries");
            startTimeInfo.ArgumentList.Add("format=start_time");
            startTimeInfo.ArgumentList.Add("-of");
            startTimeInfo.ArgumentList.Add("default=noprint_wrappers=1:nokey=1");
            startTimeInfo.ArgumentList.Add(mediaPath);

            using var process = new Process { StartInfo = startTimeInfo };
            var outputBuilder = new StringBuilder();
            process.OutputDataReceived += (_, e) => { if (e.Data != null) outputBuilder.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, _) => { };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            process.WaitForExit();
            if (process.ExitCode != 0) return 0;
            return double.TryParse(
                    outputBuilder.ToString().Trim(),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var startTime)
                && double.IsFinite(startTime)
                ? startTime
                : 0;
        }

        /// <summary>
        /// Pure: whether to run the FFmpeg speech-onset forward-snap. Runs when the user enabled
        /// <c>AlignSubtitlesToSpeech</c> AND either the provider permits the normal fallback, or the
        /// admin opted into layering it on provider-owned/VAD timing.
        /// </summary>
        internal static bool ShouldAlignToSpeech(bool alignEnabled, bool requiresOptIn, bool alignWithVad)
            => alignEnabled && (!requiresOptIn || alignWithVad);

        /// <summary>
        /// Pure: the stream offset actually applied to a fresh SRT. Small timestamp noise and
        /// implausibly large offsets are deliberately ignored.
        /// </summary>
        internal static double EffectiveAudioOffset(bool enabled, double audioStartTime)
            => enabled && audioStartTime > 0.05 && audioStartTime < 600
                ? audioStartTime
                : 0;

        /// <summary>
        /// Pure: convert a compensated SRT playback timestamp to FFmpeg input-side <c>-ss</c>.
        /// Input seeking is relative to <paramref name="containerStartTime"/>, while the selected
        /// stream may start elsewhere and the existing SRT may include an effective compensation.
        /// </summary>
        internal static double ResumeExtractionOffset(
            double resumePlaybackSeconds,
            double audioStartTime,
            double containerStartTime,
            double effectiveCompensation)
            => Math.Max(
                0,
                resumePlaybackSeconds
                    - effectiveCompensation
                    + audioStartTime
                    - containerStartTime);

        /// <summary>
        /// Applies timing corrections to a fresh transcription. Speech alignment runs while both
        /// the SRT and detected segments are in the extracted WAV's zero-based timebase; container
        /// offset compensation then maps the result into playback time exactly once.
        ///
        /// The correction runs on the locally extracted WAV, so it works for both local whisper-cli
        /// output and timestamped remote/worker output.
        /// </summary>
        /// <param name="isResume">True when this is a resumed partial transcription. The audio was
        /// extracted with <c>-ss</c> so it starts at ~0:00 and the caller re-anchors it via
        /// <see cref="WhisperProvider.OffsetSrt"/>; applying the container start_time here too would
        /// double-shift the appended tail, so offset compensation is skipped (alignment still runs
        /// on the 0-based fresh SRT, which matches the 0-based silence segments).</param>
        [ExcludeFromCodeCoverage(Justification = "Orchestrates FFprobe/FFmpeg processes for timing correction")]
        private async Task<string> ApplyTimingCorrectionsAsync(
            string srtContent,
            string mediaPath,
            string audioPath,
            bool isResume,
            bool requiresOptIn,
            double effectiveAudioOffset,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(srtContent)) return srtContent;

            var config = Plugin.Instance?.Configuration;

            // Align first while both inputs are zero-based against the extracted WAV.
            if (ShouldAlignToSpeech(
                    config?.AlignSubtitlesToSpeech == true,
                    requiresOptIn,
                    config?.AlignSubtitlesToSpeechWithVad == true))
            {
                try
                {
                    var duration = await GetMediaDurationAsync(audioPath, ct);
                    var segments = await DetectSpeechSegmentsAsync(audioPath, duration, ct);
                    if (segments.Count > 0)
                    {
                        srtContent = WhisperProvider.AlignSrtToSpeech(srtContent, segments);
                        _logger.LogInformation("Aligned subtitle starts to {Count} detected speech segments for {ItemName}",
                            segments.Count, Path.GetFileName(mediaPath));
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Speech alignment failed for {ItemName}, leaving subtitle timings unchanged",
                        Path.GetFileName(mediaPath));
                }
            }

            // Map the aligned fresh SRT into playback time. On resume the caller anchors the tail at
            // resumeOffsetSeconds, so applying the selected stream's offset here would shift it twice.
            if (config?.CompensateAudioOffset == true && !isResume)
            {
                // Ignore container-timestamp noise (< 50ms). Cap at 600s to reject absurd/corrupt
                // metadata while still covering long broadcast/transport-stream pre-rolls.
                if (effectiveAudioOffset > 0)
                {
                    srtContent = WhisperProvider.OffsetSrt(srtContent, effectiveAudioOffset, 1);
                    _logger.LogInformation("Shifted subtitles by {Offset:F3}s to compensate audio start offset for {ItemName}",
                        effectiveAudioOffset, Path.GetFileName(mediaPath));
                }
            }

            return srtContent;
        }

        private string? FindFfmpegExecutable()
        {
            return FindExecutable(new[]
            {
                "/usr/lib/jellyfin-ffmpeg/ffmpeg",
                "ffmpeg",
                "/usr/bin/ffmpeg"
            });
        }

        private string? FindFfprobeExecutable()
        {
            return FindExecutable(new[]
            {
                "/usr/lib/jellyfin-ffmpeg/ffprobe",
                "ffprobe",
                "/usr/bin/ffprobe"
            });
        }

        private string? FindExecutable(string[] candidates)
        {
            foreach (var candidate in candidates)
            {
                // For absolute paths, trust File.Exists without probing
                if (Path.IsPathRooted(candidate))
                {
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                    continue;
                }

                try
                {
                    using var process = new Process
                    {
                        StartInfo = new ProcessStartInfo
                        {
                            FileName = candidate,
                            Arguments = "-version",
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false,
                            CreateNoWindow = true
                        }
                    };

                    process.Start();

                    // Drain redirected streams to avoid deadlock
                    process.StandardOutput.ReadToEnd();
                    process.StandardError.ReadToEnd();

                    if (!process.WaitForExit(5000))
                    {
                        try { process.Kill(); } catch { }
                        continue;
                    }

                    if (process.ExitCode == 0)
                    {
                        return candidate;
                    }
                }
                catch
                {
                    // Continue to next candidate
                }
            }

            return null;
        }

        /// <summary>
        /// Normalizes ISO 639-2/B or 639-2/T three-letter codes to ISO 639-1 two-letter codes
        /// used by whisper.cpp. Falls through to the original code if no mapping exists.
        /// </summary>
        private static string NormalizeLanguageCode(string code)
        {
            // Delegates to the audio-tag table in SubtitleInventory.NormalizeAudioTag (which also
            // handles English word-forms and region tags like "pt-BR"). It is deliberately not the wider
            // comparison table NormalizeLang: this result names output files, so widening it would rename
            // the subtitles of existing titles. The `?? code.ToLowerInvariant()` preserves this method's
            // non-null contract: callers expect a usable code back, and placeholder tags ("auto"/"und",
            // which the table maps to null) round-trip unchanged.
            return SubtitleInventory.NormalizeAudioTag(code) ?? (code ?? "").ToLowerInvariant();
        }
    }
}
