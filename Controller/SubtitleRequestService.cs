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
        /// Expands an approved request to its titles and queues one job for each at the request's tier; with a
        /// target, one translate job per video. Returns the number of newly queued jobs. The request closes when
        /// its last job ends, and at once, as Failed, when there is nothing to queue or queueing throws.
        /// </summary>
        public static int EnqueueRequest(
            SubtitleRequest request,
            PluginConfiguration config,
            ILibraryManager libraryManager,
            ILoggerFactory loggerFactory,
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
                store.TrackJobs(request.Id,
                    leaves.Select(l => SubtitleQueueService.IdentityKey(l.Id, language, request.Target)), DateTime.UtcNow.Ticks);
                if (leaves.Count == 0) return 0;

                var queue = SubtitleQueueService.Instance;
                // Never forced: a user request keeps an existing subtitle or translation.
                var queued = leaves.Count(leaf => queue.Enqueue(leaf, language, request.Tier, target: request.Target));

                var manager = new SubtitleManager(libraryManager, loggerFactory.CreateLogger<SubtitleManager>());
                queue.EnsureDispatching(manager, config, loggerFactory, logger, CancellationToken.None);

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
        /// start, after the saved queue is restored, so a job already in it keeps its retry count.
        /// </summary>
        public static void ResumeInterrupted(
            PluginConfiguration config,
            ILibraryManager libraryManager,
            ILoggerFactory loggerFactory,
            ILogger logger)
        {
            foreach (var request in SubtitleRequestStore.Instance.TakeInterrupted())
            {
                try
                {
                    EnqueueRequest(request, config, libraryManager, loggerFactory, logger);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "[Request] Could not resume the request for {Item}", request.ItemName);
                }
            }
        }
    }
}
