using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace WhisperSubs.Controller
{
    /// <summary>
    /// Lightweight, Jellyfin-free description of one video version in a multi-version group.
    /// Decoupled from <c>MediaBrowser.Controller.Entities.Video</c> so same-cut matching and
    /// sweep deduplication are pure and unit-testable.
    /// </summary>
    internal sealed record VersionDescriptor(
        Guid Id,
        string Path,
        Guid? PrimaryVersionId,
        long? RunTimeTicks,
        IReadOnlyCollection<string?> AudioLanguages);

    /// <summary>
    /// Result of partitioning a set of candidate video versions into items that need independent
    /// transcription vs. same-cut alternate versions whose subtitles should be mirrored from their
    /// primary version.
    /// </summary>
    internal sealed record VersionDeduplicationPlan(
        IReadOnlyDictionary<Guid, Guid> SkippedAlternateToPrimaryId,
        IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> SameCutAlternatesByPrimaryId);

    /// <summary>
    /// Pure helpers for multi-version media deduplication and subtitle sidecar mirroring.
    /// <para>
    /// When a title has grouped alternate versions (e.g. a 4K/1080p original plus a 720p encode),
    /// transcribing every version duplicates GPU/CPU work for identical audio. At the same time,
    /// a secondary version can legitimately be a different cut (e.g. Director's Cut vs. Theatrical,
    /// Extended vs. Standard, or PAL vs. NTSC) whose timestamps diverge and therefore needs its own
    /// transcription.
    /// </para>
    /// <para>
    /// This class classifies each grouped alternate against its primary version:
    /// <list type="bullet">
    /// <item><b>Same cut</b>: known positive runtimes within <see cref="DefaultMaxRuntimeDiffSeconds"/>
    /// (default 2 s), matching normalized audio language sets, and matching edition markers in their
    /// filenames. Transcribe only the primary and mirror its plugin-owned <c>.srt</c> sidecars to
    /// the alternate.</item>
    /// <item><b>Different cut</b> (or unknown runtime): transcribe independently so subtitles stay
    /// in sync.</item>
    /// </list>
    /// </para>
    /// </summary>
    internal static class MediaVersionGrouping
    {
        /// <summary>
        /// Maximum runtime difference (in seconds) between a primary version and an alternate encode
        /// of the same cut. Re-encoding (e.g. x264/AAC MP4 from MKV) can shift container duration by
        /// a few hundred milliseconds due to audio frame padding or GOP alignment, whereas different
        /// cuts or PAL/NTSC speedups differ by far more.
        /// </summary>
        internal const double DefaultMaxRuntimeDiffSeconds = 2.0;

        /// <summary>
        /// Multi-word and single-word cut/edition markers normalized to canonical tokens.
        /// Order matters: multi-word phrases are checked before single words, though all tokens are
        /// matched on normalized whitespace boundaries. Quality/encode tags (720p, 1080p, 4K, HDR,
        /// Remastered, BluRay, WEB-DL) are intentionally excluded so different encodes of the same
        /// cut produce identical edition sets.
        /// </summary>
        private static readonly (string Phrase, string CanonicalToken)[] EditionPatterns =
        {
            ("director s cut", "directors-cut"),
            ("directors cut", "directors-cut"),
            ("director cut", "directors-cut"),
            ("extended cut", "extended"),
            ("extended edition", "extended"),
            ("extended", "extended"),
            ("theatrical cut", "theatrical"),
            ("theatrical edition", "theatrical"),
            ("theatrical", "theatrical"),
            ("final cut", "final-cut"),
            ("ultimate cut", "ultimate-cut"),
            ("ultimate edition", "ultimate-cut"),
            ("special edition", "special-edition"),
            ("producer s cut", "producers-cut"),
            ("producers cut", "producers-cut"),
            ("producer cut", "producers-cut"),
            ("assembly cut", "assembly-cut"),
            ("alternate cut", "alternate-cut"),
            ("alternate ending", "alternate-cut"),
            ("unrated", "unrated"),
            ("uncut", "uncut"),
            ("uncensored", "uncensored"),
            ("redux", "redux"),
            ("workprint", "workprint"),
        };

        /// <summary>
        /// Parses Jellyfin's <c>Video.PrimaryVersionId</c> string into a non-empty <see cref="Guid"/>,
        /// returning <c>null</c> when the video is a primary (or ungrouped) version.
        /// </summary>
        internal static Guid? ParsePrimaryVersionId(string? primaryVersionId)
        {
            if (string.IsNullOrWhiteSpace(primaryVersionId))
            {
                return null;
            }

            return Guid.TryParse(primaryVersionId, out var id) && id != Guid.Empty ? id : null;
        }

        /// <summary>
        /// Normalizes a collection of audio stream language tags into a canonical ISO 639-1 set
        /// (via <see cref="SubtitleInventory.NormalizeLang"/>). Null, empty, and undetermined
        /// (<c>"und"</c>) tags are ignored; duplicate tracks in the same language collapse to one.
        /// </summary>
        internal static HashSet<string> NormalizeAudioLanguageSet(IEnumerable<string?>? languages)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (languages == null)
            {
                return set;
            }

            foreach (var raw in languages)
            {
                var norm = SubtitleInventory.NormalizeLang(raw);
                if (!string.IsNullOrEmpty(norm))
                {
                    set.Add(norm!);
                }
            }

            return set;
        }

        /// <summary>
        /// Extracts canonical cut/edition markers (such as <c>directors-cut</c>, <c>extended</c>,
        /// <c>theatrical</c>, <c>unrated</c>) from a media file's name without extension.
        /// Encode/resolution tags (720p, 1080p, HDR, BluRay, etc.) are ignored.
        /// </summary>
        internal static HashSet<string> ExtractEditionMarkers(string? path)
        {
            var markers = new HashSet<string>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(path))
            {
                return markers;
            }

            var stem = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrWhiteSpace(stem))
            {
                return markers;
            }

            var normalized = NormalizeForTokenMatch(stem);
            if (normalized.Length == 0)
            {
                return markers;
            }

            // Pad with single spaces so word-boundary checks are simple substring matches.
            var padded = " " + normalized + " ";
            foreach (var (phrase, token) in EditionPatterns)
            {
                if (padded.Contains(" " + phrase + " ", StringComparison.Ordinal))
                {
                    markers.Add(token);
                }
            }

            return markers;
        }

        /// <summary>
        /// Replaces non-alphanumeric separators with single spaces and lowercases ASCII characters
        /// so punctuation variants (<c>Director's.Cut</c>, <c>Director_s_Cut</c>, <c>(Extended)</c>)
        /// normalize identically.
        /// </summary>
        private static string NormalizeForTokenMatch(string stem)
        {
            var sb = new StringBuilder(stem.Length);
            var lastWasSpace = true;
            foreach (var ch in stem)
            {
                if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(char.ToLowerInvariant(ch));
                    lastWasSpace = false;
                }
                else if (!lastWasSpace)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
            }

            if (sb.Length > 0 && sb[^1] == ' ')
            {
                sb.Length--;
            }

            return sb.ToString();
        }

        /// <summary>
        /// Decides whether <paramref name="alternate"/> is the same cut as <paramref name="primary"/>
        /// so that subtitles generated from <paramref name="primary"/> can be mirrored directly to
        /// <paramref name="alternate"/> without re-transcribing.
        /// </summary>
        internal static (bool SameCut, string Reason) IsSameCut(
            VersionDescriptor? primary,
            VersionDescriptor? alternate,
            double maxRuntimeDiffSeconds = DefaultMaxRuntimeDiffSeconds)
        {
            if (primary == null || alternate == null)
            {
                return (false, "missing descriptor");
            }

            if (primary.Id == alternate.Id)
            {
                return (false, "same item");
            }

            if (string.IsNullOrWhiteSpace(primary.Path) || string.IsNullOrWhiteSpace(alternate.Path))
            {
                return (false, "missing path");
            }

            if (string.Equals(primary.Path, alternate.Path, StringComparison.OrdinalIgnoreCase))
            {
                return (false, "same path");
            }

            if (!primary.RunTimeTicks.HasValue || primary.RunTimeTicks.Value <= 0
                || !alternate.RunTimeTicks.HasValue || alternate.RunTimeTicks.Value <= 0)
            {
                return (false, "unknown runtime");
            }

            var diffTicks = Math.Abs(primary.RunTimeTicks.Value - alternate.RunTimeTicks.Value);
            var maxTicks = (long)(Math.Max(0, maxRuntimeDiffSeconds) * TimeSpan.TicksPerSecond);
            if (diffTicks > maxTicks)
            {
                return (false, $"runtime differs by {diffTicks / (double)TimeSpan.TicksPerSecond:F1}s");
            }

            var primaryAudio = NormalizeAudioLanguageSet(primary.AudioLanguages);
            var alternateAudio = NormalizeAudioLanguageSet(alternate.AudioLanguages);
            if (!primaryAudio.SetEquals(alternateAudio))
            {
                return (false, "audio languages differ");
            }

            var primaryEditions = ExtractEditionMarkers(primary.Path);
            var alternateEditions = ExtractEditionMarkers(alternate.Path);
            if (!primaryEditions.SetEquals(alternateEditions))
            {
                return (false, "edition markers differ");
            }

            return (true, "same cut");
        }

        /// <summary>
        /// Builds a deduplication plan across a batch of candidate video versions. Any secondary
        /// version (<see cref="VersionDescriptor.PrimaryVersionId"/> set) whose primary can be
        /// resolved via <paramref name="resolvePrimary"/> and matches <see cref="IsSameCut"/> is
        /// marked to be skipped from transcription and mirrored from its primary instead.
        /// </summary>
        internal static VersionDeduplicationPlan BuildDeduplicationPlan(
            IEnumerable<VersionDescriptor> candidates,
            Func<Guid, VersionDescriptor?> resolvePrimary,
            double maxRuntimeDiffSeconds = DefaultMaxRuntimeDiffSeconds)
        {
            var skippedToPrimary = new Dictionary<Guid, Guid>();
            var byPrimary = new Dictionary<Guid, List<Guid>>();

            foreach (var candidate in candidates)
            {
                if (!candidate.PrimaryVersionId.HasValue)
                {
                    continue;
                }

                var primaryId = candidate.PrimaryVersionId.Value;
                if (primaryId == candidate.Id)
                {
                    continue;
                }

                var primary = resolvePrimary(primaryId);
                if (primary == null)
                {
                    continue;
                }

                var (sameCut, _) = IsSameCut(primary, candidate, maxRuntimeDiffSeconds);
                if (!sameCut)
                {
                    continue;
                }

                skippedToPrimary[candidate.Id] = primary.Id;
                if (!byPrimary.TryGetValue(primary.Id, out var list))
                {
                    list = new List<Guid>();
                    byPrimary[primary.Id] = list;
                }

                if (!list.Contains(candidate.Id))
                {
                    list.Add(candidate.Id);
                }
            }

            return new VersionDeduplicationPlan(
                skippedToPrimary,
                byPrimary.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<Guid>)kv.Value));
        }

        /// <summary>
        /// Computes the media-adjacent mirrored subtitle path for <paramref name="alternateMediaPath"/>
        /// corresponding to <paramref name="primarySubtitlePath"/> on <paramref name="primaryMediaPath"/>.
        /// Returns <c>null</c> if the source is not a plugin-owned <c>.srt</c> sidecar belonging to
        /// <paramref name="primaryMediaPath"/>, or if the destination would resolve to the same path.
        /// </summary>
        internal static string? BuildMirroredSubtitlePath(
            string primaryMediaPath,
            string primarySubtitlePath,
            string alternateMediaPath,
            string label)
        {
            if (string.IsNullOrWhiteSpace(primaryMediaPath)
                || string.IsNullOrWhiteSpace(primarySubtitlePath)
                || string.IsNullOrWhiteSpace(alternateMediaPath))
            {
                return null;
            }

            var subFileName = Path.GetFileName(primarySubtitlePath);
            if (!string.Equals(Path.GetExtension(subFileName), ".srt", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (!SubtitleNaming.IsPluginOwnedSubtitle(subFileName, label))
            {
                return null;
            }

            var primaryBase = Path.GetFileNameWithoutExtension(primaryMediaPath);
            var alternateBase = Path.GetFileNameWithoutExtension(alternateMediaPath);
            if (string.IsNullOrEmpty(primaryBase) || string.IsNullOrEmpty(alternateBase))
            {
                return null;
            }

            // Require "<primaryBase>." prefix so a sibling film sharing a prefix (e.g. "Movie" vs
            // "Movie 2") never gets matched as a sidecar of the wrong video.
            var prefix = primaryBase + ".";
            if (!subFileName.StartsWith(prefix, StringComparison.Ordinal)
                && !subFileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var suffix = subFileName.Substring(primaryBase.Length);
            var alternateDir = Path.GetDirectoryName(alternateMediaPath) ?? string.Empty;
            var mirroredPath = Path.Combine(alternateDir, alternateBase + suffix);

            if (string.Equals(primarySubtitlePath, mirroredPath, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return mirroredPath;
        }

        /// <summary>
        /// True when <paramref name="targetExists"/> is false or the source subtitle differs in size
        /// or has a strictly newer last-write timestamp than the existing mirrored copy — so fresh
        /// generations and resumed/updated subtitles propagate cleanly while unchanged copies cost
        /// zero disk writes.
        /// </summary>
        internal static bool NeedsMirrorWrite(
            long sourceLength,
            DateTime sourceLastWriteUtc,
            bool targetExists,
            long targetLength,
            DateTime targetLastWriteUtc)
        {
            if (!targetExists)
            {
                return true;
            }

            return sourceLength != targetLength || sourceLastWriteUtc > targetLastWriteUtc;
        }
    }
}
