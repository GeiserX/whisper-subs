using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WhisperSubs.Controller;
using WhisperSubs.Controller.Workers;
using WhisperSubs.Providers;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace WhisperSubs.ScheduledTasks
{
    // Orchestration over Jellyfin runtime services (library manager, session manager, live filesystem)
    // + the whisper pipeline; the unit-testable decision logic lives in pure helpers
    // (SubtitleManager.IsSubtitleSetComplete, SubtitleSkipCache, SubtitleInventory). Excluded from
    // coverage as a whole — coverlet.runsettings excludes this type locally, but CI's --collect ignores
    // runsettings, so the attribute is what makes the exclusion effective in both places.
    [ExcludeFromCodeCoverage(Justification = "Scheduled-task orchestration over Jellyfin runtime; logic lives in unit-tested pure helpers")]
    public class SubtitleGenerationTask : IScheduledTask
    {
        private readonly ILibraryManager _libraryManager;
        private readonly ISessionManager _sessionManager;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger<SubtitleGenerationTask> _logger;

        public SubtitleGenerationTask(
            ILibraryManager libraryManager,
            ISessionManager sessionManager,
            ILogger<SubtitleGenerationTask> logger,
            ILoggerFactory loggerFactory)
        {
            _libraryManager = libraryManager;
            _sessionManager = sessionManager;
            _logger = logger;
            _loggerFactory = loggerFactory;
        }

        public string Name => "Generate Subtitles";
        public string Key => "WhisperSubsGenerator";
        public string Description => "Scans enabled libraries and generates subtitles for items that lack them. Resumes automatically after restart.";
        public string Category => "WhisperSubs";

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            return new[]
            {
                new TaskTriggerInfo
                {
                    Type = TaskTriggerInfoType.DailyTrigger,
                    TimeOfDayTicks = TimeSpan.FromHours(2).Ticks
                },
                new TaskTriggerInfo
                {
                    Type = TaskTriggerInfoType.StartupTrigger
                }
            };
        }

        public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        {
            _logger.LogInformation("Starting subtitle generation task");

            var config = Plugin.Instance.Configuration;

            // A job killed with Jellyfin left its audio and work folder behind; every live job was started
            // by this process, so anything of ours from before it started is a leftover.
            if (config.CleanTempLeftoversAtStart)
            {
                TempLeftovers.Sweep(System.IO.Path.GetTempPath(),
                    System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime(), _logger);
            }
            if (!config.EnableAutoGeneration)
            {
                _logger.LogInformation("Auto-generation is disabled in configuration");
                return;
            }

            if (!WorkerPlan.HasTranscriber(config))
            {
                _logger.LogWarning("Nothing transcribes: no local model path, no remote API URL and no enabled worker, aborting task");
                return;
            }

            var queue = SubtitleQueueService.Instance;

            // Mark the task running up front so the shared worker pool isn't rebuilt underneath it (v4.0),
            // then run the generation inside a try/finally that ALWAYS clears the flag — even if setup
            // (GetPool, library enumeration, the restored-items drain) throws before the main loop — so a
            // stuck flag never freezes the pool-rebuild gate or the queue UI. ReportTaskComplete is idempotent.
            queue.MarkTaskStarted();
            try
            {
                await RunGenerationAsync(config, queue, progress, cancellationToken);
            }
            finally
            {
                queue.ReportTaskComplete();
            }
        }

        private async Task RunGenerationAsync(
            Configuration.PluginConfiguration config,
            SubtitleQueueService queue,
            IProgress<double> progress,
            CancellationToken cancellationToken)
        {
            var manager = new SubtitleManager(_libraryManager, _loggerFactory.CreateLogger<SubtitleManager>());
            var language = config.DefaultLanguage;
            var pool = queue.GetPool(config, _loggerFactory, forTask: true);
            // What the pool can do this run: with no worker that makes English, translation is off; with no
            // worker that can detect per-chunk languages, so is the forced pass. Each is said once, here.
            await pool.RefreshAsync(cancellationToken);
            var requirements = SubtitleQueueService.RunRequirements(config, pool, _logger);
            var poolTranslates = requirements.TranslateTarget != null;
            var forcedPossible = pool.AnyItemWorker(w => SubtitleManager.DetectsForced(w.Provider));
            var mode = SubtitleManager.EffectiveMode(config.SubtitleMode, forcedPossible, poolTranslates);

            // Restore persisted queue from disk (survives restarts). Pass the retry cap so an in-flight lease
            // that was killed mid-transcription is restored as one consumed attempt (RetryCount+1) and given
            // up on once out of budget — otherwise an item that OOM-kills every run boot-loops the queue.
            var restored = queue.RestoreQueue(_libraryManager, _logger, config.JobMaxRetries);
            if (restored > 0)
            {
                _logger.LogInformation("Draining {Count} restored priority items before auto-generation", restored);
                await queue.DrainPriorityAsync(manager, pool, requirements, config.JobMaxRetries, _logger, cancellationToken);
            }

            if (mode == null)
            {
                _logger.LogWarning("Subtitle mode {Mode} has nothing to make with the configured workers; the sweep is skipped", config.SubtitleMode);
                progress.Report(100);
                return;
            }

            // Collect items — the query is fast (DB lookup), no bulk in-memory storage needed
            var enabledLibraryIds = config.EnabledLibraries
                .Where(id => !string.IsNullOrEmpty(id))
                .Select(id => Guid.Parse(id))
                .Distinct()   // tolerate a duplicated ID in hand-edited config — items must dispatch once
                .ToList();

            if (enabledLibraryIds.Count == 0)
            {
                var allLibraries = _libraryManager.GetVirtualFolders();
                enabledLibraryIds = allLibraries
                    .Select(vf => Guid.Parse(vf.ItemId))
                    .ToList();
                _logger.LogInformation("No libraries explicitly enabled, scanning all {Count} libraries", enabledLibraryIds.Count);
            }

            // In ForcedOnly/FullAndForced modes, items with full subtitles but no forced
            // subtitles must still be considered. Only filter by HasSubtitles in Full mode.
            var needsForced = mode == Configuration.SubtitleMode.ForcedOnly
                || mode == Configuration.SubtitleMode.FullAndForced;
            var translationTargets = SubtitleManager.NormalizeTranslationTargets(config.TranslationTargetLanguages);
            var needsTranslation = WorkerJob.TranslationOn(mode.Value, config.EnableTranslation, poolTranslates);

            var includeKinds = new List<BaseItemKind> { BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.Video };
            if (config.EnableLyricsGeneration)
            {
                includeKinds.Add(BaseItemKind.Audio);
            }

            var allItems = new List<(BaseItem Item, string LibraryName)>();
            var seenItemIds = new HashSet<Guid>();   // dispatch each item once, even when two libraries reach it
            var videosById = new Dictionary<Guid, Video>();
            foreach (var libraryId in enabledLibraryIds)
            {
                var library = _libraryManager.GetItemById(libraryId);
                var libraryName = library?.Name ?? "Unknown";

                var items = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    ParentId = libraryId,
                    IncludeItemTypes = includeKinds.ToArray(),
                    Recursive = true
                });

                foreach (var queryItem in items)
                {
                    // Skip virtual/placeholder items with no media file
                    if (string.IsNullOrEmpty(queryItem.Path)) continue;

                    // The same item can be reachable through two enabled (nested/overlapping) libraries.
                    // Sequentially the duplicate was a cheap "existing .srt" skip; with N slots it would
                    // now transcribe CONCURRENTLY (both copies see no .srt yet) — same output either way
                    // (atomic sidecar writes), but hours of duplicated compute. Enumerate each item once.
                    if (!seenItemIds.Add(queryItem.Id)) continue;

                    if (queryItem is Video video)
                    {
                        // Remember every enumerated video before the HasSubtitles filter so a secondary
                        // version can still resolve its primary even when the primary already has subs.
                        videosById[video.Id] = video;
                        if (!needsForced && !needsTranslation && video.HasSubtitles) continue;
                        allItems.Add((video, libraryName));
                    }
                    else if (queryItem is MediaBrowser.Controller.Entities.Audio.Audio)
                    {
                        allItems.Add((queryItem, libraryName));
                    }
                }
            }

            // Identify grouped alternate versions that share the same cut as their primary (e.g. a
            // 720p encode alongside a 1080p/4K original). Order primaries ahead of their same-cut
            // alternates rather than dropping alternates upfront: each alternate waits for its
            // primary (if in flight), mirrors any plugin-owned sidecars from the primary, and then
            // runs the standard completeness check. That avoids duplicate transcription whenever the
            // primary has or produces WhisperSubs output, while keeping an alternate eligible when
            // its primary was skipped only because of embedded subtitles.
            IReadOnlyDictionary<Guid, Guid> sameCutPrimaryByAlternateId = new Dictionary<Guid, Guid>();
            if (config.ShareSubtitlesAcrossSameCutVersions && allItems.Count > 0)
            {
                var descriptorCache = new Dictionary<Guid, VersionDescriptor>();
                VersionDescriptor GetDescriptor(Video v)
                {
                    if (!descriptorCache.TryGetValue(v.Id, out var desc))
                    {
                        desc = SubtitleManager.BuildVersionDescriptor(v);
                        descriptorCache[v.Id] = desc;
                    }
                    return desc;
                }

                Video? ResolvePrimaryVideo(Guid primaryId)
                {
                    if (videosById.TryGetValue(primaryId, out var cached)) return cached;
                    if (_libraryManager.GetItemById(primaryId) is Video fetched && !string.IsNullOrEmpty(fetched.Path))
                    {
                        videosById[primaryId] = fetched;
                        return fetched;
                    }
                    return null;
                }

                // Only inspect videos that actually declare a PrimaryVersionId so single-version
                // libraries pay zero stream-lookup overhead.
                var secondaryCandidates = new List<VersionDescriptor>();
                foreach (var (item, _) in allItems)
                {
                    if (item is Video v && MediaVersionGrouping.ParsePrimaryVersionId(v.PrimaryVersionId).HasValue)
                    {
                        secondaryCandidates.Add(GetDescriptor(v));
                    }
                }

                if (secondaryCandidates.Count > 0)
                {
                    var dedupPlan = MediaVersionGrouping.BuildDeduplicationPlan(
                        secondaryCandidates,
                        primaryId =>
                        {
                            var pv = ResolvePrimaryVideo(primaryId);
                            return pv != null ? GetDescriptor(pv) : null;
                        });

                    if (dedupPlan.SkippedAlternateToPrimaryId.Count > 0)
                    {
                        sameCutPrimaryByAlternateId = dedupPlan.SkippedAlternateToPrimaryId;
                        allItems = MediaVersionGrouping.OrderPrimariesBeforeSameCutAlternates(
                            allItems,
                            entry => entry.Item.Id,
                            sameCutPrimaryByAlternateId);
                        _logger.LogInformation(
                            "Deferred {Count} same-cut alternate version(s) behind their primary so subtitles are reused instead of re-transcribed",
                            sameCutPrimaryByAlternateId.Count);
                    }
                }
            }

            _logger.LogInformation("Found {Count} candidate items across {LibCount} libraries",
                allItems.Count, enabledLibraryIds.Count);

            if (allItems.Count == 0)
            {
                progress.Report(100);
                return;
            }

            var completed = 0;
            var failed = 0;
            queue.ReportTaskProgress(null, 0, allItems.Count, 0);

            // Issue #110: the skip-cache lets repeat runs skip the per-item filesystem probe for
            // unchanged, already-satisfied items. Keyed on the item change token (DateLastSaved) + a
            // settings signature; persisted in the finally below so an interrupted run keeps the
            // progress it made (each entry is independently valid — no global high-water mark).
            // Targets no engine can serve (nothing installed, or this server is not a pool worker) are
            // named once here and left out of the completeness gate and the pass, so they never fail
            // every English title on every run. The pool was built at the start of this run.
            var unservedTargets = needsTranslation && translationTargets.Count > 0
                ? SubtitleManager.WarnUnservedTargets(translationTargets, t => pool.HasCapableWorker(WorkerJob.ForTarget(t)), _logger)
                : Array.Empty<string>();

            var cachePath = SubtitleSkipCache.DefaultPath();
            // Anything this run cannot do lets titles be cached as complete without it, so installing the
            // engine later must drop those entries: the signature names what is missing, only while it is.
            var degraded = SubtitleSkipCache.Degraded(
                forcedMissing: mode != config.SubtitleMode,
                englishMissing: WorkerJob.TranslationPossible(config.SubtitleMode, config.EnableTranslation) && !poolTranslates,
                // Only while no other worker takes the titles such a row cannot: adding one drops the entries.
                hostWhisperMissing: pool.AnyItemWorker(w => w.Provider is HostAssistedProvider h && !h.HostWhisperInstalled)
                    && !pool.HasCapableWorker(WorkerJob.AnyLanguage));
            var cacheSignature = SubtitleSkipCache.ComputeSignature(config, unservedTargets, degraded);
            // Titles in a language no worker here covers: remembered at the end of the run, so the sweep
            // does not extract and send them again every night.
            var notCovered = new System.Collections.Concurrent.ConcurrentDictionary<Guid, long>();
            var skipCache = (config.CacheSkippedItems && !string.IsNullOrEmpty(cachePath))
                ? SubtitleSkipCache.Load(cachePath, cacheSignature, _logger)
                : null;
            var nowTicks = DateTime.UtcNow.Ticks;
            var candidateIds = new HashSet<Guid>(allItems.Select(a => a.Item.Id));
            if (skipCache != null)
            {
                _logger.LogInformation("Skip cache active: {Count} remembered item(s)", skipCache.Count);
            }

            // v4.1: the sweep is a bounded-concurrency producer over the shared worker pool. The loop
            // below dispatches each item that needs generation as a tracked task instead of awaiting it
            // inline; AcquireAsync blocks while every slot is busy, so at most pool.TotalCapacity swept
            // items are ever in flight. With the default one local worker (TotalCapacity 1) the producer
            // cannot dispatch item k+1 until item k releases its slot — transcriptions stay strictly
            // one-at-a-time in enumeration order, exactly like the old inline await.
            var sweepDeadline = SweepBudget.Deadline(config.TaskMaxRuntimeHours, DateTime.UtcNow);
            if (sweepDeadline.HasValue)
            {
                _logger.LogInformation("Sweep budget: {Hours}h (stops cleanly between items; next run resumes)", config.TaskMaxRuntimeHours);
            }

            // Every pre-dispatch wait below (playback idle, priority drain, parking on AcquireAsync)
            // can outlast a budget that was still valid at loop entry, so the check is re-run after
            // each of them rather than once per item. Logs only on the call that actually stops.
            bool SweepBudgetExhausted()
            {
                if (!SweepBudget.Expired(sweepDeadline, DateTime.UtcNow)) return false;
                _logger.LogWarning(
                    "Stopping this sweep after {Hours}h (TaskMaxRuntimeHours): {Done}/{Total} item(s) processed. " +
                    "Finished work is kept and the next scheduled run continues from here.",
                    config.TaskMaxRuntimeHours, Volatile.Read(ref completed), allItems.Count);
                return true;
            }

            var inFlight = new List<Task>();
            var inFlightByItemId = new Dictionary<Guid, Task>();
            if (pool.TotalCapacity > 1)
            {
                _logger.LogInformation("Worker pool allows up to {Capacity} concurrent transcription(s) — sweeping in parallel", pool.TotalCapacity);
            }

            try
            {
            for (int i = 0; i < allItems.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Stop cleanly at the sweep budget rather than running into the day. Breaking (not
                // throwing) lets the finally below persist the skip cache, so the next scheduled run
                // resumes from here instead of re-probing everything already done.
                if (SweepBudgetExhausted()) break;

                // Wait for active playback to finish before processing the next item, when every worker
                // is this server. With a remote worker in the pool the producer keeps feeding it: that
                // machine is not the one transcoding. A job that lands on this server waits for idle
                // itself (TranscribeWithPlaybackMonitorAsync).
                var playbackHold = new PlaybackHold();
                if (GateProducerOnPlayback(config.PauseOnPlayback, queue.SnapshotWorkers().Any(w => !w.IsLocal)))
                {
                    await WaitForPlaybackIdleAsync(cancellationToken, playbackHold);
                }

                // Drain any priority (manual) requests first
                if (queue.PriorityCount > 0)
                {
                    _logger.LogInformation("Pausing auto-generation to process {Count} priority request(s)", queue.PriorityCount);
                    await queue.DrainPriorityAsync(manager, pool, requirements, config.JobMaxRetries, _logger, cancellationToken);
                }

                // Either wait above can run for hours; do not start another item past the budget.
                if (SweepBudgetExhausted()) break;

                var (item, libName) = allItems[i];
                var itemType = item.GetType().Name;

                // Issue #110 fast-path: if a previous run recorded this (unchanged) video as already
                // satisfied under the current settings, skip the filesystem/stream probe entirely.
                if (skipCache != null && item is Video cacheVideo)
                {
                    var token = cacheVideo.DateLastSaved.Ticks;
                    if (SubtitleSkipCache.CanSkip(skipCache.TryGet(item.Id), token, nowTicks, config.SkipCacheExpiryDays))
                    {
                        var done = Interlocked.Increment(ref completed);
                        _logger.LogInformation("[{Current}/{Total}] Skipping {ItemName}: already satisfied (cached)",
                            done, allItems.Count, item.Name);
                        queue.ReportTaskProgress(null, done, allItems.Count, failed);
                        progress.Report((double)done / allItems.Count * 100);
                        continue;
                    }
                }

                // If this item is a same-cut alternate of a primary version, wait for any in-flight
                // primary transcription to finish and mirror the primary's WhisperSubs sidecars
                // before probing completeness below. If mirroring satisfies the alternate, it skips
                // with zero transcription; if the primary had no mirrorable sidecar (e.g. embedded
                // subtitles only), the alternate stays eligible instead of being left unsubtitled.
                if (item is Video sameCutAlt && sameCutPrimaryByAlternateId.TryGetValue(sameCutAlt.Id, out var sameCutPrimaryId))
                {
                    if (inFlightByItemId.TryGetValue(sameCutPrimaryId, out var primaryTask) && !primaryTask.IsCompleted)
                    {
                        try
                        {
                            await primaryTask;
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch
                        {
                            // Primary failure is already logged and counted by RunSweptItemAsync.
                        }

                        if (SweepBudgetExhausted()) break;
                    }

                    if (videosById.TryGetValue(sameCutPrimaryId, out var sameCutPrimaryVid))
                    {
                        await manager.MirrorSubtitlesToAlternateAsync(sameCutPrimaryVid, sameCutAlt, cancellationToken);
                    }
                }

                // For Audio items (lyrics), skip if .lrc already exists
                if (item is MediaBrowser.Controller.Entities.Audio.Audio)
                {
                    try
                    {
                        var audioPath = item.Path;
                        if (!string.IsNullOrEmpty(audioPath))
                        {
                            var audioDir = System.IO.Path.GetDirectoryName(audioPath);
                            var audioBase = System.IO.Path.GetFileNameWithoutExtension(audioPath);
                            if (audioDir != null)
                            {
                                // Check Jellyfin-standard track.lrc and language-tagged track.*.lrc
                                var exactLrc = System.IO.Path.Combine(audioDir, audioBase + ".lrc");
                                if (System.IO.File.Exists(exactLrc) || MediaFolder.GetFiles(audioDir, audioBase + ".*.lrc").Length > 0)
                                {
                                    var done = Interlocked.Increment(ref completed);
                                    queue.ReportTaskProgress(null, done, allItems.Count, failed);
                                    progress.Report((double)done / allItems.Count * 100);
                                    continue;
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Error checking lyrics for {ItemName}, will attempt generation", item.Name);
                    }
                }

                // Skip if subtitle was already generated (e.g. from a previous run before restart)
                var mediaPath = item.Path;
                if (!string.IsNullOrEmpty(mediaPath))
                {
                    var baseName = System.IO.Path.GetFileNameWithoutExtension(mediaPath);
                    var dir = System.IO.Path.GetDirectoryName(mediaPath);
                    if (dir != null)
                    {
                        // Issue #101: subtitles may live in the media folder OR the item's internal
                        // metadata path (read-only / save-with-media-off libraries), so look in both.
                        // Configurable naming: widen the glob to any .srt and keep only the plugin's own
                        // sidecars (new label-anchored names OR the legacy .generated./.translated. anchors).
                        var label = Plugin.Instance?.Configuration?.SubtitleLabel ?? SubtitleNaming.DefaultLabel;
                        var existingFiles = SubtitleManager.FindGeneratedFiles(item, dir, baseName + ".*.srt")
                            .Where(f => SubtitleNaming.IsPluginOwnedSubtitle(System.IO.Path.GetFileName(f), label))
                            .ToArray();
                        var noForeignMarkers = SubtitleManager.FindGeneratedFiles(item, dir, baseName + ".*.forced.noforeignlang")
                            .Where(m => SubtitleManager.NoForeignMarkerHolds(m, config.UncoveredForcedLines))
                            .ToArray();
                        // Only a FULL owned sub satisfies the full pass — a ".translated." owned file is
                        // NOT full (it's an English translation). Classify restores the pre-feature behavior
                        // where the "*.generated.srt" glob excluded translated files.
                        var hasFullSrt = existingFiles.Any(f => SubtitleNaming.Classify(System.IO.Path.GetFileName(f), label) == SubtitleNaming.OwnedKind.Full);

                        // Also check for user-provided external subtitle files (non-forced, non-generated).
                        // Issue #83: image sidecars (.sub/.sup) only count when CountImageSubtitlesAsPresent
                        // is on — otherwise a text subtitle should still be generated. Shared helper keeps
                        // this in lockstep with the translation "auto" fallback and the stream predicate.
                        if (!hasFullSrt)
                        {
                            var subtitleExts = SubtitleInventory.UsableSubtitleExtensions(!config.CountImageSubtitlesAsPresent);
                            hasFullSrt = MediaFolder.GetFiles(dir, baseName + ".*")
                                .Any(f =>
                                {
                                    var name = System.IO.Path.GetFileName(f);
                                    var ext = System.IO.Path.GetExtension(f).ToLowerInvariant();
                                    return subtitleExts.Contains(ext)
                                        && !name.Contains(".forced.")
                                        && !SubtitleNaming.IsPluginOwnedSubtitle(name, label);
                                });
                        }

                        // Check for embedded subtitle streams (MKV, MP4, etc.)
                        if (!hasFullSrt && item is Video embeddedCheck && embeddedCheck.HasSubtitles)
                        {
                            // Issue #82: HasSubtitles is language- and type-blind, so a forced-only
                            // or image-only embedded track would wrongly satisfy the full pass. When
                            // SkipIfSubtitleExists is on, prefer a stream-aware check that requires a
                            // text track (and a non-forced one when IgnoreForcedSubtitles is on).
                            // Bias toward generating — if no usable track is found, leave it false.
                            if (config.SkipIfSubtitleExists)
                            {
                                hasFullSrt = HasUsableSubtitleStream(item,
                                    ignoreForced: config.IgnoreForcedSubtitles,
                                    requireText: !config.CountImageSubtitlesAsPresent);
                            }
                            else
                            {
                                hasFullSrt = true;
                            }
                        }
                        var hasForcedSrt = existingFiles.Any(f => System.IO.Path.GetFileName(f).Contains(".forced.")) || noForeignMarkers.Length > 0;

                        var hasTranslatedSrt = false;
                        if (needsTranslation && dir != null)
                        {
                            // Configurable naming: any owned translated sidecar counts (legacy
                            // .en.translated.srt OR a new label-anchored .translated. name).
                            var ownedTranslated = SubtitleManager.FindGeneratedFiles(item, dir, baseName + ".*.srt")
                                .Select(f => System.IO.Path.GetFileName(f))
                                .Where(name => SubtitleNaming.IsPluginOwnedSubtitle(name, label)
                                    && SubtitleNaming.Classify(name, label) == SubtitleNaming.OwnedKind.Translated)
                                .ToList();
                            hasTranslatedSrt = ownedTranslated.Count > 0;

                            // Issue #82: an existing usable English subtitle stream (embedded OR
                            // external) satisfies the translation need just as a .en.translated.srt
                            // would — so a foreign-audio movie that already ships English subs is not
                            // needlessly re-translated (~7h saved per item).
                            if (!hasTranslatedSrt && config.SkipIfSubtitleExists)
                            {
                                hasTranslatedSrt = SubtitleInventory.HasUsableSubtitle(
                                    SubtitleStreamReader.GetSubtitleStreams(item), "en",
                                    ignoreForced: config.IgnoreForcedSubtitles,
                                    requireText: !config.CountImageSubtitlesAsPresent);
                            }

                            // Extra translation targets: an English title is not done until every target
                            // has its subtitle, or the sweep would never give it the new languages. Same
                            // per-target rules as the translation pass (owned file per language, or a
                            // usable subtitle when SkipIfSubtitleExists is on).
                            if (hasTranslatedSrt && translationTargets.Count > 0)
                            {
                                var streams = SubtitleStreamReader.GetSubtitleStreams(item);
                                var audioTags = SubtitleStreamReader.GetAudioLanguages(item);
                                // Untagged audio: the pass's remembered whisper probe is the evidence, read
                                // only when the tags cannot answer, so tagged titles cost no file stat.
                                var cachedProbe = SubtitleManager.ClassifyTargetAudio(audioTags, null) == SubtitleManager.TargetAudioVerdict.Unknown
                                    ? AudioProbeCache.Shared.TryGet(item.Id, AudioProbeCache.IdentityOf(mediaPath))
                                    : null;
                                hasTranslatedSrt = SubtitleManager.IsTranslationComplete(
                                    englishDone: true,
                                    translationTargets,
                                    audioTags,
                                    target => SubtitleManager.HasOwnedTranslation(ownedTranslated, baseName, target, perLanguage: true),
                                    target => config.SkipIfSubtitleExists && SubtitleInventory.HasUsableSubtitle(
                                        streams, target,
                                        ignoreForced: config.IgnoreForcedSubtitles,
                                        requireText: !config.CountImageSubtitlesAsPresent),
                                    target => !unservedTargets.Contains(target),
                                    cachedProbe);
                            }
                        }

                        bool alreadyComplete = SubtitleManager.IsSubtitleSetComplete(
                            mode.Value, needsTranslation, hasFullSrt, hasForcedSrt, hasTranslatedSrt);

                        // Issue #110: remember the verdict for unchanged future runs. Record only a
                        // positive (complete) result; a not-complete video is removed so it is always
                        // re-evaluated until generated (bias toward generating). Videos only — audio
                        // lyrics keep their own cheap .lrc fast-path above.
                        if (skipCache != null && item is Video)
                        {
                            if (alreadyComplete)
                            {
                                skipCache.Record(item.Id, new SubtitleSkipCache.Entry
                                {
                                    Token = item.DateLastSaved.Ticks,
                                    Full = hasFullSrt,
                                    Forced = hasForcedSrt,
                                    Translated = hasTranslatedSrt,
                                    CachedAtTicks = nowTicks
                                });
                            }
                            else
                            {
                                skipCache.Remove(item.Id);
                            }
                        }

                        if (alreadyComplete)
                        {
                            var done = Interlocked.Increment(ref completed);
                            // Log WHY so users (esp. large libraries) can see skips aren't a no-op.
                            _logger.LogInformation(
                                "[{Current}/{Total}] Skipping {ItemName}: already satisfied (full={Full}, forced={Forced}, translated={Translated})",
                                done, allItems.Count, item.Name, hasFullSrt, hasForcedSrt, hasTranslatedSrt);
                            queue.ReportTaskProgress(null, done, allItems.Count, failed);
                            progress.Report((double)done / allItems.Count * 100);
                            continue;
                        }
                    }
                }

                try
                {
                    // No worker can serve this job's requirements (e.g. translation enabled but every
                    // configured worker is transcribe-only) — surface it via the same failure path below.
                    if (!pool.HasCapableWorker(requirements))
                    {
                        throw new InvalidOperationException("No configured worker can serve this job");
                    }

                    // Acquire a slot on the shared worker pool (the global concurrency gate that replaced the
                    // old TranscriptionLock). This is the sweep's backpressure: it blocks while every slot is
                    // busy, so with the default one local worker the dispatch below serialises exactly like
                    // the old inline await; with N workers the sweep shares the pool with the background
                    // dispatcher up to ΣMaxConcurrency.
                    var lease = await pool.AcquireAsync(requirements, cancellationToken);

                    // A user/admin request that arrived while we were parked on AcquireAsync must not be
                    // demoted behind the next swept item: this producer's waiter is FIFO-queued AHEAD of
                    // the background dispatcher's, so the sweep would win every freed slot. Hand the slot
                    // back, drain the priority lanes, then re-acquire. NEVER drain while still holding the
                    // lease — at capacity 1, DrainPriorityAsync would wait forever on the very slot this
                    // producer holds.
                    while (queue.PriorityCount > 0)
                    {
                        pool.Release(lease.Key);
                        _logger.LogInformation("Yielding worker slot to {Count} priority request(s) before the next swept item", queue.PriorityCount);
                        await queue.DrainPriorityAsync(manager, pool, requirements, config.JobMaxRetries, _logger, cancellationToken);
                        lease = await pool.AcquireAsync(requirements, cancellationToken);
                    }

                    // Parking on AcquireAsync (and any priority drain above) can outlast the budget.
                    // Hand the slot straight back instead of starting a transcription past the deadline.
                    if (SweepBudgetExhausted())
                    {
                        pool.Release(lease.Key);
                        break;
                    }

                    // Report AFTER the slot is won, so the panel names the item that is actually starting —
                    // not the next one parked behind a long transcription (at capacity 1 the pre-acquire
                    // report mislabeled the whole run). Reset so the bar reads 0 during audio extraction
                    // (before whisper runs); WhisperProvider also resets at each whisper run — idempotent.
                    _logger.LogInformation("[{Current}/{Total}] Processing {ItemName}",
                        completed + 1, allItems.Count, item.Name);
                    queue.ResetFileProgress();
                    queue.ReportTaskProgress(item.Name, completed, allItems.Count, failed, itemType, libName);
                    pool.SetCurrent(lease.Key, item.Name);   // "what's running where" — surfaced in the status panel

                    // v4.1: run the item on its leased worker WITHOUT awaiting it inline, so the producer
                    // can line up the next item on another free worker. The task owns the lease release and
                    // its own failure/progress accounting (Interlocked — it races the producer's skip paths).
                    var itemTask = RunSweptItemAsync(item, lease, playbackHold);
                    inFlight.Add(itemTask);
                    inFlightByItemId[item.Id] = itemTask;
                    InFlightTasks.PruneCompleted(inFlight);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    _logger.LogError(ex, "Failed to generate subtitle for {ItemName}", item.Name);
                    CountSweptItem();
                }
            }

            // Everything is dispatched — wait for the in-flight tail so the completion report below sees
            // the final counts. WhenAll only settles after EVERY task completes, so a cancelled tail still
            // reaches the finally with nothing orphaned (and its cancellation propagates from here).
            await Task.WhenAll(inFlight);

            queue.ReportTaskProgress(null, completed, allItems.Count, failed);
            queue.ReportTaskComplete();
            _logger.LogInformation("Subtitle generation task complete. Processed: {Processed}, Failed: {Failed}",
                completed, failed);
            }
            finally
            {
                // A cancelled (or failed) producer can leave dispatched items still running — settle them
                // FIRST, so the skip-cache save below happens after the last in-flight item is done (each
                // one saves its partial SRT on cancel via its own token) and none is ever orphaned. The
                // catch keeps the producer's own exception propagating; a no-op when the WhenAll above ran.
                try
                {
                    await Task.WhenAll(inFlight);
                }
                catch (OperationCanceledException)
                {
                    // Expected on cancellation — the in-flight items were cancelled with us.
                }
                catch (Exception ex)
                {
                    // A task can only end Faulted here if its own finally threw (not a known path). The
                    // tail WhenAll above is the real propagation point — a settle-time fault must never
                    // skip the skip-cache save below nor replace the producer's own exception.
                    _logger.LogWarning(ex, "In-flight sweep item threw while settling; continuing so the skip-cache still saves");
                }

                // Persist even on cancellation / pause-timeout so the run keeps the progress it made.
                // Prune to the enumerated candidate set (not the reached set) so items not yet visited
                // this run keep their prior entry — the reason per-item state beats a global watermark.
                // (The task-running flag is cleared by ExecuteAsync's outer finally.)
                if (skipCache != null)
                {
                    foreach (var (id, token) in notCovered)
                    {
                        skipCache.Record(id, new SubtitleSkipCache.Entry { Token = token, CachedAtTicks = nowTicks });
                    }
                    skipCache.PruneTo(candidateIds);
                    skipCache.Save(cachePath, cacheSignature, _logger);
                }
                if (needsTranslation && translationTargets.Count > 0)
                {
                    AudioProbeCache.Shared.PruneTo(candidateIds, _logger);
                }
            }

            // The per-item transcription task the producer dispatches after leasing a worker slot. Mirrors
            // the old inline body: same PauseOnPlayback branch (each in-flight item monitors playback
            // independently via its own linked CTS), cancellation propagates (marking the task cancelled
            // for the WhenAlls above), any other failure is logged + counted, and the slot is ALWAYS
            // released. Counters/reports use Interlocked because N of these complete concurrently.
            async Task RunSweptItemAsync(BaseItem item, WorkerLease lease, PlaybackHold playbackHold)
            {
                try
                {
                    if (config.PauseOnPlayback)
                    {
                        await TranscribeWithPlaybackMonitorAsync(manager, item, lease.Worker.Provider, new PoolTargetEngines(pool, lease, skipUnservedTargets: true), language, cancellationToken,
                            isLocalWorker: lease.Worker.Capabilities.IsLocal, hold: playbackHold);
                    }
                    else
                    {
                        await manager.GenerateSubtitleAsync(item, lease.Worker.Provider, language, cancellationToken,
                            targetEngines: new PoolTargetEngines(pool, lease, skipUnservedTargets: true));
                    }
                    CountSweptItem();
                }
                catch (LanguageNotCoveredException)
                {
                    // Logged by the manager, and thrown only when no worker in the pool takes the language
                    // (SubtitleManager.OnAnotherWorkerAsync): a skip, not a failure, remembered for the next runs.
                    notCovered[item.Id] = item.DateLastSaved.Ticks;
                    CountSweptItem();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Real cancellation: rethrow WITHOUT counting, matching the old inline loop (a
                    // cancelled item was never "Processed"). The filter keeps a third-party OCE (e.g. a
                    // remote worker's HTTP timeout surfacing as TaskCanceledException) on the failure path
                    // below, instead of marking the finished run Cancelled from the tail WhenAll.
                    throw;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    _logger.LogError(ex, "Failed to generate subtitle for {ItemName}", item.Name);
                    CountSweptItem();
                }
                finally
                {
                    pool.Release(lease.Key, item.Name);
                }
            }

            // Shared "one more item is done" accounting for the producer's failure path and the per-item
            // tasks (success + failure). Interlocked because N of these complete concurrently; cancelled
            // items are deliberately NOT counted (identical to the old inline loop's semantics).
            void CountSweptItem()
            {
                var done = Interlocked.Increment(ref completed);
                queue.ReportTaskProgress(null, done, allItems.Count, failed);
                progress.Report((double)done / allItems.Count * 100);
            }
        }

        /// <summary>
        /// Issue #82: true if the item has at least one usable, non-forced subtitle stream in ANY
        /// language, excluding the plugin's own generated output. Used to refine the language- and
        /// type-blind <c>Video.HasSubtitles</c> so a forced-only (or, by default, image-only)
        /// embedded track no longer counts as a complete full subtitle. When
        /// <paramref name="requireText"/> is false (CountImageSubtitlesAsPresent on), image tracks
        /// count too — hence "stream", not "text", in the name. Language-agnostic on purpose (the
        /// full pass targets the audio languages, which may be auto-detected): we only filter out
        /// the forced/image false-positives here and let the per-language skip (SubtitleManager)
        /// make the precise per-language decision.
        /// </summary>
        private static bool HasUsableSubtitleStream(BaseItem item, bool ignoreForced, bool requireText = true)
        {
            // Reuse the shared usability predicate (non-forced, not our own output, text unless the
            // image toggle is on) so this any-language pre-filter never drifts from IsUsableStream.
            return SubtitleStreamReader.GetSubtitleStreams(item)
                .Any(s => SubtitleInventory.IsUsableStream(s, ignoreForced, requireText));
        }

        /// <summary>
        /// How long playback has held one job back, across every way it can: the producer's wait, the
        /// job's own wait before it starts, and its suspension. One four-hour budget for all of them, so
        /// a job is held four hours in total and then runs to its end without another pause.
        /// </summary>
        internal sealed class PlaybackHold
        {
            private long _heldTicks;

            public TimeSpan Held => TimeSpan.FromTicks(Interlocked.Read(ref _heldTicks));

            public bool Spent => Held >= MaxSuspend;

            public void Add(TimeSpan time) => Interlocked.Add(ref _heldTicks, time.Ticks);
        }

        internal async Task WaitForPlaybackIdleAsync(CancellationToken cancellationToken, PlaybackHold? hold = null)
        {
            bool logged = false;
            // Without a job's own budget (the tests, older callers) this wait keeps its own four hours.
            hold ??= new PlaybackHold();
            var poll = TimeSpan.FromSeconds(15);
            var queue = SubtitleQueueService.Instance;
            // Measured, not nominal: a delay that resumes late still counts in full against the budget.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var counted = TimeSpan.Zero;
            while (_sessionManager.Sessions.Any(s => IsPlaying(s.NowPlayingItem != null, s.PlayState?.IsPaused)))
            {
                if (hold.Spent)
                {
                    _logger.LogWarning("Playback still active after 4 hours — resuming subtitle generation to avoid indefinite stall");
                    break;
                }
                if (!logged)
                {
                    _logger.LogInformation("Active playback detected — pausing subtitle generation until idle");
                    queue.ReportPhase("Waiting for playback to stop");
                    logged = true;
                }
                await Task.Delay(poll, cancellationToken);
                var now = clock.Elapsed;
                hold.Add(now - counted);
                counted = now;
            }
            if (logged)
            {
                queue.ReportPhase(null!);
                _logger.LogInformation("Playback stopped — resuming subtitle generation");
            }
        }

        /// <summary>
        /// Runs transcription while monitoring for playback. If playback starts mid-transcription,
        /// cancels whisper (saving partial SRT), waits for playback to end, then retries.
        /// Resume logic in SubtitleManager picks up from where the partial SRT left off.
        /// </summary>
        private async Task TranscribeWithPlaybackMonitorAsync(
            SubtitleManager manager, BaseItem item, ISubtitleProvider provider, ITranslationTargetEngines targetEngines,
            string language, CancellationToken cancellationToken, bool isLocalWorker = true, PlaybackHold? hold = null)
        {
            hold ??= new PlaybackHold();

            // A remote worker is another machine: playback here does not need its GPU, so its job starts at
            // once and its requests keep running. What the job runs on this server is this server's load,
            // though: the FFmpeg extraction, and this server's Whisper detecting languages for a Qwen3-ASR or
            // akou row. With several remote workers that is several such jobs at once, so where processes can
            // be stopped they are suspended during playback exactly like a local job's.
            var plan = PlanForPlayback(isLocalWorker, EngineProcessSuspender.Default.Supported,
                Plugin.Instance?.Configuration?.SuspendRemoteJobsDuringPlayback ?? true);
            if (plan == PlaybackPlan.RunThrough)
            {
                await manager.GenerateSubtitleAsync(item, provider, language, cancellationToken, targetEngines: targetEngines);
                return;
            }

            // Where the engine processes can be stopped and continued, a pause costs no work at all:
            // the job is not cancelled, its processes are suspended until playback ends.
            if (plan != PlaybackPlan.CancelAndRetry)
            {
                if (plan == PlaybackPlan.WaitThenSuspend) await WaitForPlaybackIdleAsync(cancellationToken, hold);
                // The scope belongs to this job alone: only the processes this job starts are stopped,
                // never another job's.
                using var scope = EngineProcessSuspender.Default.BeginScope();
                using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var suspendMonitor = SuspendWhilePlayingAsync(scope, item.Name, hold, monitorCts.Token);
                try
                {
                    await manager.GenerateSubtitleAsync(item, provider, language, cancellationToken, targetEngines: targetEngines);
                }
                finally
                {
                    await monitorCts.CancelAsync();
                    try { await suspendMonitor; } catch (OperationCanceledException) { }
                }
                return;
            }

            // The producer no longer waits for idle when a remote worker is in the pool, so a job on
            // this server waits here before it starts: started during playback it would run for a few
            // seconds and be cancelled.
            await WaitForPlaybackIdleAsync(cancellationToken, hold);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Held four hours in total: run to the end, playback or not, with no further cancel.
                if (hold.Spent)
                {
                    await manager.GenerateSubtitleAsync(item, provider, language, cancellationToken, targetEngines: targetEngines);
                    return;
                }

                using var playbackCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var monitorTask = MonitorPlaybackAsync(playbackCts.Token);
                var transcribeTask = manager.GenerateSubtitleAsync(item, provider, language, playbackCts.Token,
                    targetEngines: targetEngines);

                var finished = await Task.WhenAny(transcribeTask, monitorTask);

                if (finished == transcribeTask)
                {
                    // Transcription completed (or threw) before playback started — cancel monitor and propagate
                    await playbackCts.CancelAsync();
                    try { await monitorTask; } catch (OperationCanceledException) { }
                    await transcribeTask; // propagate exceptions
                    return;
                }

                // Playback detected — cancel the transcription (whisper saves partial SRT)
                _logger.LogInformation("Playback started during transcription of {ItemName} — interrupting", item.Name);
                await playbackCts.CancelAsync();

                try
                {
                    await transcribeTask;
                }
                catch (OperationCanceledException)
                {
                    // Expected — whisper was killed, partial SRT saved
                }

                // Wait for playback to finish, then retry (resume picks up from partial)
                await WaitForPlaybackIdleAsync(cancellationToken, hold);
                _logger.LogInformation("Retrying transcription for {ItemName} (will resume from partial)", item.Name);
            }
        }

        /// <summary>
        /// Polls sessions every 10 seconds. Returns (completes) when playback is detected.
        /// </summary>
        /// <summary>
        /// Whether the sweep's producer itself waits for playback to stop before dispatching the next
        /// item: only with the setting on and no remote worker to keep busy. Pure.
        /// </summary>
        internal static bool GateProducerOnPlayback(bool pauseOnPlayback, bool poolHasRemoteWorker)
            => pauseOnPlayback && !poolHasRemoteWorker;

        /// <summary>How a job in the sweep meets playback on this server.</summary>
        internal enum PlaybackPlan
        {
            /// <summary>Wait until nobody is playing, then run with this job's processes suspended during playback.</summary>
            WaitThenSuspend,
            /// <summary>Start at once; this job's processes on this server are suspended during playback.</summary>
            Suspend,
            /// <summary>Wait until nobody is playing, run, and cancel and retry when playback starts.</summary>
            CancelAndRetry,
            /// <summary>Run to the end whatever happens.</summary>
            RunThrough,
        }

        /// <summary>
        /// A local job waits for idle, then has its processes suspended through playback, or where processes
        /// cannot be stopped is cancelled and retried. A remote job starts at once, since its transcription
        /// runs on another machine, but its processes here (FFmpeg, this server's Whisper detecting for it)
        /// are suspended through playback like a local job's; where they cannot be stopped it runs through,
        /// as before, and also when <paramref name="suspendRemoteJobs"/> (the setting) is off. Pure.
        /// </summary>
        internal static PlaybackPlan PlanForPlayback(bool isLocalWorker, bool suspendSupported, bool suspendRemoteJobs = true)
            => (isLocalWorker, suspendSupported) switch
            {
                (true, true) => PlaybackPlan.WaitThenSuspend,
                (true, false) => PlaybackPlan.CancelAndRetry,
                (false, true) => suspendRemoteJobs ? PlaybackPlan.Suspend : PlaybackPlan.RunThrough,
                (false, false) => PlaybackPlan.RunThrough,
            };

        /// <summary>The phase the status panel shows while a job is held for playback.</summary>
        private const string WaitingForPlayback = "Waiting for playback to stop";

        /// <summary>What the suspend monitor does on one poll.</summary>
        public enum PauseAction { None, Suspend, Resume }

        /// <summary>The longest playback holds one job back in total, across waiting and suspension.</summary>
        internal static readonly TimeSpan MaxSuspend = TimeSpan.FromHours(4);

        /// <summary>
        /// One poll of the suspend monitor, on the job's total hold: stop the engine when playback
        /// starts and the budget is not used up; continue it when playback ends or the budget runs out.
        /// Once it has run out the job is never stopped again, or a server that is never idle would hold
        /// it for ever. Pure.
        /// </summary>
        internal static PauseAction DecidePause(bool playing, bool suspended, TimeSpan heldInTotal)
        {
            var spent = heldInTotal >= MaxSuspend;
            if (!suspended) return playing && !spent ? PauseAction.Suspend : PauseAction.None;
            return !playing || spent ? PauseAction.Resume : PauseAction.None;
        }

        /// <summary>
        /// Polls sessions every 10 seconds while a job runs on this server and suspends or continues
        /// that job's engine processes, through the job's own scope. Always leaves them running when it ends.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "A session-polling loop over the unit-tested DecidePause and EngineProcessSuspender")]
        private async Task SuspendWhilePlayingAsync(EngineProcessSuspender.Scope suspender, string itemName, PlaybackHold hold, CancellationToken cancellationToken)
        {
            var queue = SubtitleQueueService.Instance;
            var poll = TimeSpan.FromSeconds(10);
            var suspended = false;
            string? phaseBefore = null;
            // Measured, not nominal, as in WaitForPlaybackIdleAsync.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var counted = TimeSpan.Zero;
            try
            {
                while (true)
                {
                    await Task.Delay(poll, cancellationToken);
                    var now = clock.Elapsed;
                    if (suspended) hold.Add(now - counted);
                    counted = now;
                    var playing = _sessionManager.Sessions.Any(s => IsPlaying(s.NowPlayingItem != null, s.PlayState?.IsPaused));
                    switch (DecidePause(playing, suspended, hold.Held))
                    {
                        case PauseAction.Suspend:
                            suspender.Suspend();
                            suspended = true;
                            // Several jobs can be suspended at once now that remote jobs are too: do not take another
                            // job's waiting text as the phase to go back to.
                            phaseBefore = queue.CurrentPhase == WaitingForPlayback ? null : queue.CurrentPhase;
                            queue.ReportPhase(WaitingForPlayback);
                            _logger.LogInformation("Playback started during transcription of {ItemName} — suspending", itemName);
                            break;
                        case PauseAction.Resume:
                            suspender.Resume();
                            suspended = false;
                            if (phaseBefore != null && queue.CurrentPhase == WaitingForPlayback) queue.ReportPhase(phaseBefore);
                            if (playing)
                            {
                                _logger.LogWarning("Playback still active after {Hours} hours — continuing {ItemName} to avoid an indefinite stall", MaxSuspend.TotalHours, itemName);
                            }
                            else
                            {
                                _logger.LogInformation("Playback stopped — continuing {ItemName}", itemName);
                            }
                            break;
                    }
                }
            }
            finally
            {
                if (suspended) suspender.Resume();
            }
        }

        /// <summary>
        /// Whether a session counts as playback for "Pause generation during playback": it holds an item
        /// and is not paused. A client parked on a paused title (TV apps keep reporting one for hours)
        /// uses neither the GPU nor the disk, and counting it stalled generation for as long as the TV
        /// sat there. A session that does not report its pause state counts as playing. Pure.
        /// </summary>
        internal static bool IsPlaying(bool hasNowPlayingItem, bool? isPaused)
            => hasNowPlayingItem && isPaused != true;

        private async Task MonitorPlaybackAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                if (_sessionManager.Sessions.Any(s => IsPlaying(s.NowPlayingItem != null, s.PlayState?.IsPaused)))
                {
                    return;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
