using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using WhisperSubs.Configuration;
using WhisperSubs.Providers;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace WhisperSubs.Controller
{
    /// <summary>
    /// Turns an approved (or auto-approved) user request into queued work (#112): re-resolves the item,
    /// expands a container to its leaves, enqueues each NON-FORCED at the request's tier, and starts the
    /// drain worker. Shared by the auto-approve path (request controller) and the admin-approve path so
    /// both enqueue identically. Non-forced means a user request never regenerates over a good subtitle.
    /// </summary>
    [ExcludeFromCodeCoverage(Justification = "Orchestrates Jellyfin runtime services (library manager, queue, provider)")]
    public static class SubtitleRequestService
    {
        /// <summary>
        /// Queues an approved request (see <see cref="QueueTitles"/>) and starts the drain worker. Returns the
        /// number of newly queued jobs.
        /// </summary>
        public static int EnqueueRequest(
            SubtitleRequest request,
            PluginConfiguration config,
            ILibraryManager libraryManager,
            ILoggerFactory loggerFactory,
            ILogger logger)
        {
            var queued = QueueTitles(request, config, libraryManager, logger);
            var manager = new SubtitleManager(libraryManager, loggerFactory.CreateLogger<SubtitleManager>());
            SubtitleQueueService.Instance.EnsureDispatching(manager, config, loggerFactory, logger, CancellationToken.None);
            return queued;
        }

        /// <summary>
        /// Expands an approved request to its titles and queues one job for each at the request's tier; with a
        /// target, one translate job per video. The request closes when its last job ends, and at once, as
        /// Failed, when there is nothing to queue or queueing throws.
        /// </summary>
        private static int QueueTitles(
            SubtitleRequest request,
            PluginConfiguration config,
            ILibraryManager libraryManager,
            ILogger logger)
        {
            var store = SubtitleRequestStore.Instance;
            try
            {
                var leaves = TitlesOf(request, config, libraryManager);
                var queue = SubtitleQueueService.Instance;
                int queued;
                lock (queue.Gate)   // so a job already running cannot end between the two steps
                {
                    if (!Track(request, leaves)) return 0;

                    // Never forced: a user request keeps an existing subtitle or translation.
                    queued = leaves.Count(leaf => queue.Enqueue(leaf, LanguageOf(request), request.Tier, target: request.Target));
                }

                logger.LogInformation("[Request] Enqueued {Queued} of {Total} item(s) for {ItemId} [{Tier}]",
                    queued, leaves.Count, request.ItemId, request.Tier);
                return queued;
            }
            catch
            {
                store.TryTransition(request.Id, RequestState.Queued, RequestState.Failed, DateTime.UtcNow.Ticks, out _);
                throw;
            }
        }

        private static List<BaseItem> TitlesOf(SubtitleRequest request, PluginConfiguration config, ILibraryManager libraryManager)
        {
            var item = Guid.TryParse(request.ItemId, out var guid) ? libraryManager.GetItemById(guid) : null;
            return item == null
                ? new List<BaseItem>()
                : MediaItemResolver.ResolveLeafItems(item, request.Target == null && config.EnableLyricsGeneration, libraryManager);
        }

        // A translate job reads the language from the audio.
        private static string LanguageOf(SubtitleRequest request) => request.Target == null ? request.Language : "auto";

        private static bool Track(SubtitleRequest request, List<BaseItem> titles)
            => SubtitleRequestStore.Instance.TrackJobs(
                request.Id,
                titles.Select(t => SubtitleQueueService.IdentityKey(t.Id, LanguageOf(request), request.Target)),
                DateTime.UtcNow.Ticks);

        /// <summary>
        /// Puts back what was queued when Jellyfin last stopped: the saved queue, then the jobs that approved
        /// requests still wait for. A request from a version that kept no job list gets one first, so it hears
        /// when the restore gives up on a job. A job that was given up on, because it stops Jellyfin on every
        /// run, must not come back. What fails is tried again at the next run. The caller starts the drain.
        /// </summary>
        public static void RestoreSavedWork(
            PluginConfiguration config,
            ILibraryManager libraryManager,
            ILogger logger)
        {
            var queue = SubtitleQueueService.Instance;
            var store = SubtitleRequestStore.Instance;

            foreach (var (request, jobs) in store.Interrupted())
            {
                if (jobs != null) continue;
                try
                {
                    Track(request, TitlesOf(request, config, libraryManager));
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "[Request] Could not read the titles of the request for {Item}", request.ItemName);
                }
            }

            if (!queue.RestoreQueue(libraryManager, logger, config.JobMaxRetries)) return;

            foreach (var (request, jobs) in store.Interrupted())
            {
                if (jobs == null) continue;
                try
                {
                    foreach (var job in jobs)
                    {
                        var item = SubtitleQueueService.ItemIdOf(job) is { } id ? libraryManager.GetItemById(id) : null;
                        lock (queue.Gate)
                        {
                            if (!store.WaitsFor(request.Id, job)) continue;   // it ended meanwhile
                            if (item != null) queue.Enqueue(item, LanguageOf(request), request.Tier, target: request.Target);
                            else queue.JobEnded(job, true);   // no longer in the library
                        }
                    }

                    store.Resumed(request.Id);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "[Request] Could not resume the request for {Item}", request.ItemName);
                }
            }
        }
    }
}
