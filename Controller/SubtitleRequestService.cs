using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using WhisperSubs.Configuration;
using WhisperSubs.Providers;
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
        /// Expands <paramref name="itemId"/> to leaf media and enqueues each at <paramref name="tier"/>.
        /// Returns the number of newly-queued items. A vanished item or empty container is a safe no-op.
        /// With <paramref name="target"/> set it queues one translate job per video instead.
        /// </summary>
        public static int EnqueueRequest(
            string itemId,
            string language,
            PriorityTier tier,
            PluginConfiguration config,
            ILibraryManager libraryManager,
            ILoggerFactory loggerFactory,
            ILogger logger,
            string? target = null)
        {
            if (!Guid.TryParse(itemId, out var guid)) return 0;

            var item = libraryManager.GetItemById(guid);
            if (item == null) return 0;

            var leaves = MediaItemResolver.ResolveLeafItems(item, target == null && config.EnableLyricsGeneration, libraryManager);
            if (leaves.Count == 0) return 0;

            var queue = SubtitleQueueService.Instance;
            int queued = 0;
            if (target != null)
            {
                // Non-forced, like every user request: an existing translation is kept.
                queued = queue.EnqueueTranslations(leaves, target, tier, force: false).Queued;
            }
            else
            {
                foreach (var leaf in leaves)
                {
                    if (queue.Enqueue(leaf, language, tier)) queued++;
                }
            }

            var manager = new SubtitleManager(libraryManager, loggerFactory.CreateLogger<SubtitleManager>());
            queue.EnsureDispatching(manager, config, loggerFactory, logger, CancellationToken.None);

            logger.LogInformation("[Request] Enqueued {Queued} of {Total} item(s) for {ItemId} [{Tier}]",
                queued, leaves.Count, itemId, tier);
            return queued;
        }

        /// <summary>
        /// Closes approved requests the queue has finished with. Called before requests are read or a new one
        /// is counted against the limits, so it also closes those an older version left open.
        /// </summary>
        /// <param name="userId">Only this user's requests; null for everyone's.</param>
        public static void SettleFinished(
            PluginConfiguration config,
            ILibraryManager libraryManager,
            ILoggerFactory loggerFactory,
            ILogger logger,
            string? userId = null)
        {
            var queue = SubtitleQueueService.Instance;
            if (queue.RestoreQueueOnce(libraryManager, logger, config.JobMaxRetries) > 0)
            {
                var manager = new SubtitleManager(libraryManager, loggerFactory.CreateLogger<SubtitleManager>());
                queue.EnsureDispatching(manager, config, loggerFactory, logger, CancellationToken.None);
            }

            var settled = SubtitleRequestStore.Instance.Settle(request =>
            {
                var item = Guid.TryParse(request.ItemId, out var guid) ? libraryManager.GetItemById(guid) : null;
                if (item == null) return RequestState.Failed;

                // The same titles and language as EnqueueRequest.
                var leaves = MediaItemResolver.ResolveLeafItems(item, request.Target == null && config.EnableLyricsGeneration, libraryManager);
                var language = request.Target == null ? request.Language : "auto";
                return queue.OutcomeOf(leaves.Select(l => SubtitleQueueService.IdentityKey(l.Id, language, request.Target)).ToList());
            }, DateTime.UtcNow.Ticks, userId);
            if (settled > 0) logger.LogInformation("[Request] Closed {Count} finished request(s)", settled);
        }
    }
}
