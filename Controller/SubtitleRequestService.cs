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
                var item = Guid.TryParse(request.ItemId, out var guid) ? libraryManager.GetItemById(guid) : null;
                var leaves = item == null
                    ? new List<BaseItem>()
                    : MediaItemResolver.ResolveLeafItems(item, request.Target == null && config.EnableLyricsGeneration, libraryManager);

                // A translate job reads the language from the audio.
                var language = request.Target == null ? request.Language : "auto";
                if (!store.TrackJobs(request.Id,
                        leaves.Select(l => SubtitleQueueService.IdentityKey(l.Id, language, request.Target)), DateTime.UtcNow.Ticks))
                {
                    return 0;
                }

                // Never forced: a user request keeps an existing subtitle or translation.
                var queued = leaves.Count(leaf => SubtitleQueueService.Instance.Enqueue(leaf, language, request.Tier, target: request.Target));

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

        /// <summary>
        /// Queues the approved requests again that were still open when Jellyfin last stopped. Runs once per
        /// start, after the saved queue is restored, so a job already in it keeps its retry count. Only the jobs
        /// a request still waits for are queued: one that was given up on, because it stops Jellyfin on every
        /// run, must not come back. The caller starts the drain.
        /// </summary>
        public static void ResumeInterrupted(
            PluginConfiguration config,
            ILibraryManager libraryManager,
            ILogger logger)
        {
            var queue = SubtitleQueueService.Instance;
            foreach (var (request, jobs) in SubtitleRequestStore.Instance.TakeInterrupted())
            {
                if (jobs == null)
                {
                    try
                    {
                        QueueTitles(request, config, libraryManager, logger);   // saved by an older version
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "[Request] Could not resume the request for {Item}", request.ItemName);
                    }

                    continue;
                }

                var language = request.Target == null ? request.Language : "auto";
                foreach (var job in jobs)
                {
                    BaseItem? item = null;
                    try
                    {
                        item = SubtitleQueueService.ItemIdOf(job) is { } id ? libraryManager.GetItemById(id) : null;
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "[Request] Could not look up a title of the request for {Item}", request.ItemName);
                    }

                    if (item != null) queue.Enqueue(item, language, request.Tier, target: request.Target);
                    else queue.JobEnded(job, true);   // no longer in the library
                }
            }
        }
    }
}
