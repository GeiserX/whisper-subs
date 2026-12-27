using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;

namespace WhisperSubs.Controller
{
    /// <summary>How a queue job ended.</summary>
    internal enum JobResult
    {
        /// <summary>It wrote at least one subtitle.</summary>
        Made,
        /// <summary>It ran and nothing was needed, for example because the subtitle was already there.</summary>
        NothingNew,
        /// <summary>It failed for good.</summary>
        Failed
    }

    /// <summary>
    /// What the item page shows about the jobs for one title, season, show or album: how many titles are in each
    /// state, for one target. Each title counts once, by its live job when it has one and else by its last result.
    /// </summary>
    public sealed class ItemJobs
    {
        /// <summary>Null for subtitles in the spoken language, else the language of a translate job.</summary>
        public string? Target { get; init; }
        public int Waiting { get; set; }
        public int Running { get; set; }
        public int Made { get; set; }
        public int NothingNew { get; set; }
        public int Failed { get; set; }

        /// <summary>Whether a waiting job has failed before and is tried again.</summary>
        public bool Retrying { get; set; }

        /// <summary>Percent done of the running job; 0 when that is not known.</summary>
        public int Progress { get; set; }

        /// <summary>Why jobs wait or failed, when there is a reason to give. For the admin only.</summary>
        public string? Reason { get; set; }

        /// <summary>When the last of the counted results came in (UTC).</summary>
        public DateTime? EndedAt { get; set; }
    }

    /// <summary>
    /// The last result of each job, for a day and in memory only: after a restart the page shows the live jobs and
    /// nothing older. Not thread-safe; <see cref="SubtitleQueueService"/> uses it under its gate.
    /// </summary>
    internal sealed class JobHistory
    {
        internal static readonly TimeSpan Kept = TimeSpan.FromDays(1);
        internal const int MaxEntries = 5000;

        internal sealed record Entry(Guid ItemId, Guid[] Within, string? Target, JobResult Result, string? Reason, DateTime At);

        private readonly Dictionary<string, Entry> _entries = new();

        internal void Record(string key, BaseItem item, string? target, JobResult result, string? reason, DateTime now)
        {
            _entries[key] = new Entry(item.Id, Containers(item), target, result, Shorten(reason), now);
            if (_entries.Count <= MaxEntries) return;
            // Drop a tenth at once, so a long queue does not sort the whole list for every job.
            foreach (var old in _entries.OrderBy(e => e.Value.At).Take(MaxEntries / 10).Select(e => e.Key).ToList())
                _entries.Remove(old);
        }

        internal Entry[] Entries() => _entries.Values.ToArray();

        /// <summary>
        /// Sums up the jobs for <paramref name="itemId"/>, one row per target, subtitles in the spoken language
        /// first. <paramref name="live"/> holds the queued and running jobs, <paramref name="ended"/> the results.
        /// </summary>
        internal static List<ItemJobs> Summarize(
            Guid itemId, IEnumerable<(SubtitleWorkItem Job, bool Running)> live, IEnumerable<Entry> ended, int progress,
            string? waitReason, DateTime now)
        {
            var rows = new Dictionary<string, ItemJobs>();
            ItemJobs Row(string? target)
            {
                if (!rows.TryGetValue(target ?? "", out var row)) rows[target ?? ""] = row = new ItemJobs { Target = target };
                return row;
            }

            var counted = new HashSet<(Guid, string?)>();
            foreach (var (job, running) in live.Where(l => Covers(itemId, l.Job.Item))
                         .OrderByDescending(l => l.Running))
            {
                if (!counted.Add((job.Item.Id, job.Target))) continue;
                var row = Row(job.Target);
                if (running)
                {
                    row.Running++;
                    row.Progress = progress;
                }
                else
                {
                    row.Waiting++;
                    row.Retrying |= job.RetryCount > 0;
                    row.Reason ??= job.WaitReason ?? waitReason;
                }
            }

            foreach (var e in ended.Where(e => now - e.At < Kept && (e.ItemId == itemId || e.Within.Contains(itemId)))
                         .OrderByDescending(e => e.At))
            {
                if (!counted.Add((e.ItemId, e.Target))) continue;
                var row = Row(e.Target);
                row.EndedAt ??= e.At;
                if (e.Result == JobResult.Made) row.Made++;
                else if (e.Result == JobResult.NothingNew) row.NothingNew++;
                else
                {
                    row.Failed++;
                    row.Reason ??= e.Reason;
                }
            }

            return rows.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => r.Value).ToList();
        }

        // The same question as Containers answers, without an array for each of thousands of queued jobs.
        private static bool Covers(Guid asked, BaseItem item)
            => asked == item.Id || asked == item.ParentId || (item is Episode e && (asked == e.SeasonId || asked == e.SeriesId));

        private static Guid[] Containers(BaseItem item)
            => item is Episode e ? new[] { e.SeasonId, e.SeriesId, e.ParentId } : new[] { item.ParentId };

        /// <summary>
        /// The first line of a reason, short enough for one line on a page. FFmpeg starts with its version and says
        /// what went wrong last, so its last line replaces the version.
        /// </summary>
        internal static string? Shorten(string? reason)
        {
            var lines = (reason ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var line = lines.FirstOrDefault();
            var banner = line?.IndexOf("ffmpeg version", StringComparison.Ordinal) ?? -1;
            if (banner >= 0 && lines.Length > 1) line = line![..banner] + lines[^1];
            return string.IsNullOrEmpty(line) ? null : line.Length <= 300 ? line : line[..299] + "…";
        }
    }
}
