using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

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
        /// Platform-appropriate path comparison: case-insensitive on Windows and macOS, case-sensitive
        /// on Linux so distinct paths like <c>/m/Movie.mkv</c> and <c>/m/movie.mkv</c> are not conflated.
        /// </summary>
        internal static StringComparison DefaultPathComparison
            => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

        /// <summary>
        /// Known cut/edition phrases normalized to canonical tokens. Quality/encode tags (720p,
        /// 1080p, 4K, HDR, Remastered, BluRay, WEB-DL) are intentionally excluded so different
        /// encodes of the same cut produce identical edition sets.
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
            ("international cut", "international-cut"),
            ("international version", "international-cut"),
            ("international edition", "international-cut"),
            ("tv cut", "tv-cut"),
            ("tv version", "tv-cut"),
            ("broadcast cut", "tv-cut"),
            ("rough cut", "rough-cut"),
            ("restored cut", "restored-cut"),
            ("hybrid cut", "hybrid-cut"),
            ("chronological cut", "chronological-cut"),
            ("chronological", "chronological-cut"),
            ("fan edit", "fan-edit"),
            ("fanedit", "fan-edit"),
            ("despecialized", "despecialized"),
            ("recut", "recut"),
            ("supercut", "supercut"),
            ("unrated", "unrated"),
            ("uncut", "uncut"),
            ("uncensored", "uncensored"),
            ("censored", "censored"),
            ("redux", "redux"),
            ("workprint", "workprint"),
            ("collector s edition", "collectors-edition"),
            ("collectors edition", "collectors-edition"),
            ("anniversary edition", "anniversary-edition"),
        };

        /// <summary>
        /// Extracts explicit Plex/Jellyfin/Radarr edition tags such as <c>{edition-Fan Edit}</c>
        /// or <c>[edition-Filmmaker's Cut]</c> so arbitrary custom edition labels are caught even
        /// when not in <see cref="EditionPatterns"/>.
        /// </summary>
        private static readonly Regex ExplicitEditionTagRegex = new(
            @"[\{\[]\s*edition[-:=]\s*(?<edition>[^\}\]]+?)\s*[\}\]]",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Catches unlisted <c>&lt;qualifier&gt; cut</c> or <c>&lt;qualifier&gt; edit</c> phrases
        /// (such as <c>Filmmaker's Cut</c>, <c>Snyder Cut</c>, <c>Custom Edit</c>) on normalized
        /// whitespace-delimited tokens.
        /// </summary>
        private static readonly Regex GenericCutOrEditRegex = new(
            @"(?:^|\s)(?<qual>[a-z][a-z0-9]{1,24})(?:\s+s)?\s+(?<kind>cut|edit)(?=\s|$)",
            RegexOptions.Compiled);

        private const string LanguageTokenPattern = @"(?<lang>[a-zA-Z]{2,3}(?:-[a-zA-Z0-9]{2,8})?|auto)";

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
        /// <c>theatrical</c>, <c>unrated</c>, <c>{edition-...}</c>, or unlisted <c>&lt;name&gt; cut</c>
        /// / <c>&lt;name&gt; edit</c> phrases) from a media file's name without extension.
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

            foreach (Match tagMatch in ExplicitEditionTagRegex.Matches(stem))
            {
                var normTag = NormalizeForTokenMatch(tagMatch.Groups["edition"].Value);
                if (!string.IsNullOrEmpty(normTag))
                {
                    markers.Add("edition:" + normTag);
                }
            }

            var normalized = NormalizeForTokenMatch(stem);
            if (normalized.Length == 0)
            {
                return markers;
            }

            // Pad with single spaces so word-boundary checks are simple substring matches.
            var padded = " " + normalized + " ";
            var matchedKnownCutPhrase = false;
            foreach (var (phrase, token) in EditionPatterns)
            {
                if (padded.Contains(" " + phrase + " ", StringComparison.Ordinal))
                {
                    markers.Add(token);
                    if (phrase.EndsWith(" cut", StringComparison.Ordinal)
                        || phrase.EndsWith(" edit", StringComparison.Ordinal))
                    {
                        matchedKnownCutPhrase = true;
                    }
                }
            }

            // Also capture unlisted "<qualifier> cut" / "<qualifier> edit" labels (e.g. "Filmmaker's Cut",
            // "Snyder Cut", "Custom Edit") so arbitrary cut variants are not collapsed as identical.
            // Skip known phrases already normalized above so "Director's Cut" and "Directors Cut" keep
            // the same canonical marker set.
            foreach (Match cutMatch in GenericCutOrEditRegex.Matches(normalized))
            {
                var qual = cutMatch.Groups["qual"].Value;
                var kind = cutMatch.Groups["kind"].Value;
                if (matchedKnownCutPhrase && IsKnownCutQualifier(qual, kind))
                {
                    continue;
                }

                markers.Add($"{kind}:{qual}");
            }

            return markers;
        }

        private static bool IsKnownCutQualifier(string qual, string kind)
        {
            if (kind == "edit")
            {
                return qual == "fan";
            }

            return qual is "director" or "directors" or "extended" or "theatrical" or "final"
                or "ultimate" or "producer" or "producers" or "assembly" or "alternate"
                or "international" or "tv" or "broadcast" or "rough" or "restored"
                or "hybrid" or "chronological";
        }

        /// <summary>
        /// Replaces non-alphanumeric separators with single spaces and lowercases characters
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
            double maxRuntimeDiffSeconds = DefaultMaxRuntimeDiffSeconds,
            StringComparison? pathComparison = null)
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

            var comparison = pathComparison ?? DefaultPathComparison;
            if (string.Equals(primary.Path, alternate.Path, comparison))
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
        /// resolved via <paramref name="resolvePrimary"/>, matches <see cref="IsSameCut"/>, and
        /// passes <paramref name="canPrimarySupplySubtitles"/> (when supplied) is marked to be
        /// skipped from transcription and mirrored from its primary instead.
        /// </summary>
        internal static VersionDeduplicationPlan BuildDeduplicationPlan(
            IEnumerable<VersionDescriptor> candidates,
            Func<Guid, VersionDescriptor?> resolvePrimary,
            double maxRuntimeDiffSeconds = DefaultMaxRuntimeDiffSeconds,
            Func<Guid, bool>? canPrimarySupplySubtitles = null,
            StringComparison? pathComparison = null)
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

                if (canPrimarySupplySubtitles != null && !canPrimarySupplySubtitles(primary.Id))
                {
                    continue;
                }

                var (sameCut, _) = IsSameCut(primary, candidate, maxRuntimeDiffSeconds, pathComparison);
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
        /// Directory glob pattern for discovering a primary video's plugin-owned <c>.srt</c>
        /// sidecars. Uses the fast prefix pattern (<c>{primaryBase}.*.srt</c>) when the active
        /// filename template starts with <c>{name}</c>, and widens to <c>*{primaryBase}*.srt</c>
        /// when another token precedes <c>{name}</c> (for example <c>{lang}.{name}.{label}{.type}</c>).
        /// </summary>
        internal static string SourceSubtitleSearchPattern(string primaryBaseName, string? template)
        {
            var effective = SubtitleNaming.EffectiveTemplate(template);
            return effective.StartsWith("{name}", StringComparison.Ordinal)
                ? primaryBaseName + ".*.srt"
                : "*" + primaryBaseName + "*.srt";
        }

        /// <summary>
        /// True when <paramref name="subtitlePath"/> is a plugin-owned <c>.srt</c> sidecar belonging
        /// specifically to <paramref name="primaryMediaPath"/> (under the active template, default
        /// template, or legacy naming), excluding sidecars of sibling/alternate files.
        /// </summary>
        internal static bool IsPrimaryOwnedSubtitle(
            string primaryMediaPath,
            string subtitlePath,
            string label,
            string? template = null)
        {
            if (string.IsNullOrWhiteSpace(primaryMediaPath) || string.IsNullOrWhiteSpace(subtitlePath))
            {
                return false;
            }

            var subFileName = Path.GetFileName(subtitlePath);
            if (!string.Equals(Path.GetExtension(subFileName), ".srt", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!SubtitleNaming.IsPluginOwnedSubtitle(subFileName, label))
            {
                return false;
            }

            var primaryBase = Path.GetFileNameWithoutExtension(primaryMediaPath);
            if (string.IsNullOrEmpty(primaryBase))
            {
                return false;
            }

            var effectiveTemplate = SubtitleNaming.EffectiveTemplate(template);
            return TryMatchTemplateSubtitle(subFileName, primaryBase, effectiveTemplate, label, out _, out _)
                || (!string.Equals(effectiveTemplate, SubtitleNaming.DefaultTemplate, StringComparison.Ordinal)
                    && TryMatchTemplateSubtitle(subFileName, primaryBase, SubtitleNaming.DefaultTemplate, label, out _, out _))
                || TryMatchLegacySubtitle(subFileName, primaryBase, out _);
        }

        /// <summary>
        /// Computes the media-adjacent mirrored subtitle path for <paramref name="alternateMediaPath"/>
        /// corresponding to <paramref name="primarySubtitlePath"/> on <paramref name="primaryMediaPath"/>.
        /// Matches strictly against the active <see cref="SubtitleNaming"/> template (plus the default
        /// template and legacy <c>.generated.</c>/<c>.translated.</c> formats) so an alternate's own
        /// sidecar (e.g. <c>Movie.720p.en.WhisperSubs.srt</c> when the primary is <c>Movie.mkv</c>)
        /// is never mistaken for a primary sidecar, and custom templates where <c>{name}</c> is not
        /// first (e.g. <c>{lang}.{name}.{label}{.type}</c>) remap cleanly.
        /// Returns <c>null</c> when the source does not belong to <paramref name="primaryMediaPath"/>
        /// or when the destination resolves to the same path.
        /// </summary>
        internal static string? BuildMirroredSubtitlePath(
            string primaryMediaPath,
            string primarySubtitlePath,
            string alternateMediaPath,
            string label,
            string? template = null,
            StringComparison? pathComparison = null)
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

            var effectiveTemplate = SubtitleNaming.EffectiveTemplate(template);
            string? mirroredPath = null;

            // 1. Match against the active configured filename template.
            if (TryMatchTemplateSubtitle(subFileName, primaryBase, effectiveTemplate, label, out var lang, out var type))
            {
                mirroredPath = SubtitleNaming.BuildMediaAdjacentPath(
                    alternateMediaPath, effectiveTemplate, lang, label, type, ".srt");
            }
            // 2. If the user changed templates after earlier runs, still recognise default-template files.
            else if (!string.Equals(effectiveTemplate, SubtitleNaming.DefaultTemplate, StringComparison.Ordinal)
                && TryMatchTemplateSubtitle(subFileName, primaryBase, SubtitleNaming.DefaultTemplate, label, out lang, out type))
            {
                mirroredPath = SubtitleNaming.BuildMediaAdjacentPath(
                    alternateMediaPath, SubtitleNaming.DefaultTemplate, lang, label, type, ".srt");
            }
            // 3. Recognise legacy ".generated." / ".forced.generated." / ".translated." sidecars.
            else if (TryMatchLegacySubtitle(subFileName, primaryBase, out var legacySuffix))
            {
                var alternateDir = Path.GetDirectoryName(alternateMediaPath) ?? string.Empty;
                mirroredPath = Path.Combine(alternateDir, alternateBase + legacySuffix);
            }

            if (string.IsNullOrEmpty(mirroredPath))
            {
                return null;
            }

            var comparison = pathComparison ?? DefaultPathComparison;
            if (string.Equals(primarySubtitlePath, mirroredPath, comparison))
            {
                return null;
            }

            return mirroredPath;
        }

        /// <summary>
        /// Matches <paramref name="subFileName"/> against <paramref name="template"/> anchored to
        /// <paramref name="primaryBase"/> and <paramref name="label"/>, extracting the language and
        /// optional type (<c>"forced"</c> / <c>"translated"</c> / <c>""</c>).
        /// </summary>
        private static bool TryMatchTemplateSubtitle(
            string subFileName,
            string primaryBase,
            string template,
            string label,
            out string lang,
            out string type)
        {
            lang = string.Empty;
            type = string.Empty;

            if (string.IsNullOrEmpty(label))
            {
                return false;
            }

            var pattern = BuildTemplateMatchPattern(template, primaryBase, label);
            var match = Regex.Match(subFileName, pattern, RegexOptions.IgnoreCase);
            if (!match.Success)
            {
                return false;
            }

            lang = match.Groups["lang"].Value;
            type = match.Groups["type"].Success ? match.Groups["type"].Value.ToLowerInvariant() : string.Empty;
            return !string.IsNullOrEmpty(lang);
        }

        private static string BuildTemplateMatchPattern(string template, string primaryBase, string label)
        {
            // Scan the template left-to-right so literal characters are Regex.Escaped without
            // placeholder collisions. Bare {type} surrounded by dots handles the ".." -> "."
            // collapse performed by SubtitleNaming.BuildBaseName when type is empty.
            var sb = new StringBuilder("^");
            var i = 0;
            while (i < template.Length)
            {
                if (template.AsSpan(i).StartsWith("{name}", StringComparison.Ordinal))
                {
                    sb.Append(Regex.Escape(primaryBase));
                    i += 6;
                }
                else if (template.AsSpan(i).StartsWith("{lang}", StringComparison.Ordinal))
                {
                    sb.Append(LanguageTokenPattern);
                    i += 6;
                }
                else if (template.AsSpan(i).StartsWith("{label}", StringComparison.Ordinal))
                {
                    sb.Append(Regex.Escape(label));
                    i += 7;
                }
                else if (template.AsSpan(i).StartsWith("{.type}", StringComparison.Ordinal))
                {
                    sb.Append(@"(?:\.(?<type>forced|translated))?");
                    i += 7;
                }
                else if (template.AsSpan(i).StartsWith(".{type}.", StringComparison.Ordinal))
                {
                    sb.Append(@"(?:\.(?<type>forced|translated))?\.");
                    i += 8;
                }
                else if (template.AsSpan(i).StartsWith("{type}.", StringComparison.Ordinal))
                {
                    sb.Append(@"(?:(?<type>forced|translated)\.)?");
                    i += 7;
                }
                else if (template.AsSpan(i).StartsWith(".{type}", StringComparison.Ordinal))
                {
                    sb.Append(@"(?:\.(?<type>forced|translated))?");
                    i += 7;
                }
                else if (template.AsSpan(i).StartsWith("{type}", StringComparison.Ordinal))
                {
                    sb.Append(@"(?<type>forced|translated)?");
                    i += 6;
                }
                else
                {
                    sb.Append(Regex.Escape(template[i].ToString()));
                    i++;
                }
            }

            sb.Append(@"\.srt$");
            return sb.ToString();
        }

        private static bool TryMatchLegacySubtitle(string subFileName, string primaryBase, out string suffix)
        {
            suffix = string.Empty;
            // Allow an optional label segment between the language and the legacy marker so files
            // written by the "Keep .generated" preset ({name}.{lang}.{label}.generated) remain
            // mirrorable even after the user changes SubtitleLabel.
            var pattern = "^" + Regex.Escape(primaryBase)
                + @"(?<suffix>\." + LanguageTokenPattern + @"(?:\.[^.]+)?\.(?:forced\.generated|generated|translated)\.srt)$";
            var match = Regex.Match(subFileName, pattern, RegexOptions.IgnoreCase);
            if (!match.Success)
            {
                return false;
            }

            suffix = match.Groups["suffix"].Value;
            return true;
        }

        /// <summary>
        /// Computes the media-adjacent mirrored <c>.forced.noforeignlang</c> marker path for
        /// <paramref name="alternateMediaPath"/> from a primary item's marker file
        /// (<c>{primaryBase}.{lang}.forced.noforeignlang</c>), so a same-cut alternate does not
        /// repeat a full forced-subtitle language-detection scan when the primary already confirmed
        /// there is no foreign dialogue. Returns <c>null</c> for non-matching or identical paths.
        /// </summary>
        internal static string? BuildMirroredNoForeignMarkerPath(
            string primaryMediaPath,
            string primaryMarkerPath,
            string alternateMediaPath,
            StringComparison? pathComparison = null)
        {
            if (string.IsNullOrWhiteSpace(primaryMediaPath)
                || string.IsNullOrWhiteSpace(primaryMarkerPath)
                || string.IsNullOrWhiteSpace(alternateMediaPath))
            {
                return null;
            }

            var primaryBase = Path.GetFileNameWithoutExtension(primaryMediaPath);
            var alternateBase = Path.GetFileNameWithoutExtension(alternateMediaPath);
            if (string.IsNullOrEmpty(primaryBase) || string.IsNullOrEmpty(alternateBase))
            {
                return null;
            }

            var fileName = Path.GetFileName(primaryMarkerPath);
            var pattern = "^" + Regex.Escape(primaryBase)
                + @"(?<suffix>\." + LanguageTokenPattern + @"\.forced\.noforeignlang)$";
            var match = Regex.Match(fileName, pattern, RegexOptions.IgnoreCase);
            if (!match.Success)
            {
                return null;
            }

            var alternateDir = Path.GetDirectoryName(alternateMediaPath) ?? string.Empty;
            var mirroredPath = Path.Combine(alternateDir, alternateBase + match.Groups["suffix"].Value);
            var comparison = pathComparison ?? DefaultPathComparison;
            return string.Equals(primaryMarkerPath, mirroredPath, comparison) ? null : mirroredPath;
        }

        /// <summary>
        /// Stable-orders <paramref name="items"/> so primaries and standalone items precede any
        /// same-cut alternate versions present in <paramref name="sameCutAlternateToPrimaryId"/>.
        /// Keeps original relative order within each partition.
        /// </summary>
        internal static List<T> OrderPrimariesBeforeSameCutAlternates<T>(
            IReadOnlyList<T> items,
            Func<T, Guid> getId,
            IReadOnlyDictionary<Guid, Guid> sameCutAlternateToPrimaryId)
        {
            if (items.Count <= 1 || sameCutAlternateToPrimaryId.Count == 0)
            {
                return new List<T>(items);
            }

            var primariesAndStandalone = new List<T>(items.Count);
            var sameCutAlternates = new List<T>();
            foreach (var item in items)
            {
                if (sameCutAlternateToPrimaryId.ContainsKey(getId(item)))
                {
                    sameCutAlternates.Add(item);
                }
                else
                {
                    primariesAndStandalone.Add(item);
                }
            }

            primariesAndStandalone.AddRange(sameCutAlternates);
            return primariesAndStandalone;
        }

        /// <summary>
        /// True when <paramref name="targetExists"/> is false, or when the source subtitle is newer
        /// than the target, or shares the same timestamp with a different byte length. A strictly
        /// newer target is preserved so an older primary copy cannot clobber a fresher alternate.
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

            if (sourceLastWriteUtc > targetLastWriteUtc)
            {
                return true;
            }

            return sourceLastWriteUtc == targetLastWriteUtc && sourceLength != targetLength;
        }
    }
}
