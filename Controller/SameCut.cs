using System.Text.RegularExpressions;
using MediaBrowser.Controller.Entities;
using WhisperSubs.Providers;

namespace WhisperSubs.Controller;

// The output language identifies the file. AudioLanguage identifies the track it came from.
internal readonly record struct SameCut(string Template, string Label, string Language, string Type, string AudioLanguage)
{
    internal static bool CanReuse(BaseItem item, bool enabled, bool force)
        => enabled && !force && item is Video v && (v.OwnerId != Guid.Empty || !string.IsNullOrEmpty(v.PrimaryVersionId)
            || v.LocalAlternateVersions.Length != 0 || v.LinkedAlternateVersions.Length != 0);

    // Keep unknown words, including non-Latin edition names. Strip a release group only
    // immediately after an encode token. Preserve explicit editions, parts and 3D tags.
    private static readonly Regex Encode = new(
        @"(?<keep>[\[{]edition[-:=][^\]}]+[\]}]|(?:cd|disc|disk|part|pt)[ ._-]*\d+)|" +
        @"(?<![\p{L}\p{M}\d])(?:480p|576p|720p|1080[pi]|2160p|4320p|4k|8k|uhd|fhd|[xh][ .-]?26[45]|hevc|avc|av1|vp9|" +
        @"(?:8|10|12)[ .-]?bit|hdr(?:10\+?)?|hlg|dolby[ .-]?vision|dovi|dv|sdr|blu[ .-]?ray|b[dr]rip|web[ .-]?(?:dl|rip)|remux|" +
        @"(?:aac|e?ac3|ddp?|truehd|dts(?:[ .-]?hd(?:[ .-]?ma)?)?|flac|atmos|mp3)(?:[ .-]?[257]\.[01])?|[257]\.[01](?:ch)?|mkv|mp4|avi)" +
        @"(?![\p{L}\p{M}\d])(?:-(?!(?:cd|disc|disk|part|pt)\d|[hf]?(?:sbs|tab|ou)|imax)(?-i:[A-Z][A-Z0-9]{2,})$)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string StripEncode(string name)
    {
        var kept = Encode.Replace(name.Normalize(), m => m.Groups["keep"].Value);
        return Regex.Replace(kept, @"[\s._()\[\]{}-]+", " ").Trim().ToLowerInvariant();
    }

    internal static bool Matches(Video a, Video b)
    {
        if (a.RunTimeTicks is not > 0 || b.RunTimeTicks is not > 0
            || Math.Abs(a.RunTimeTicks.Value - b.RunTimeTicks.Value) > 2 * TimeSpan.TicksPerSecond
            || a.Video3DFormat != b.Video3DFormat || string.IsNullOrEmpty(a.Path) || string.IsNullOrEmpty(b.Path))
            return false;

        var title = StripEncode(Path.GetFileNameWithoutExtension(a.Path));
        var dir = Path.GetDirectoryName(a.Path);
        var other = Path.GetDirectoryName(b.Path);
        return title.Length > 0 && title == StripEncode(Path.GetFileNameWithoutExtension(b.Path))
            && (dir == other || StripEncode(Path.GetFileName(dir) ?? "") == StripEncode(Path.GetFileName(other) ?? ""));
    }

    internal bool SameAudio(IEnumerable<string?> a, IEnumerable<string?> b)
    {
        var tracks = a.Select(SubtitleInventory.WhisperLanguageForAudioTag).ToArray();
        if (tracks.Length == 0 || tracks.Contains(null) || !tracks.Contains(AudioLanguage)
            || !tracks.SequenceEqual(b.Select(SubtitleInventory.WhisperLanguageForAudioTag))) return false;

        // An English translation doesn't encode its source language. A different job
        // could have selected any non-English track, so require an unambiguous source.
        return Type != "translated" || Language != "en" || tracks.Distinct().Count() == 1;
    }

    internal string Target(string mediaPath)
        => SubtitleNaming.BuildMediaAdjacentPath(mediaPath, Template, Language, Label, Type, ".srt");

    internal IEnumerable<string> Paths(string mediaPath, IEnumerable<string> directories)
    {
        var suffix = Type switch { "forced" => "forced.generated", "translated" => "translated", _ => "generated" };
        var legacy = Path.ChangeExtension(mediaPath, $".{Language}.{suffix}.srt");
        foreach (var candidate in new[] { Target(mediaPath), legacy })
            foreach (var directory in directories)
                yield return SubtitleManager.RebaseFilename(candidate, directory);
    }

    // A glob for Film.*.srt also finds Film.720p.en.generated.srt. Never resume
    // (and later delete) another version's file as if it were our legacy output.
    internal static bool OwnFile(string mediaPath, string fileName, string template, string label)
    {
        foreach (var lang in fileName.Split('.', '-', '_', ' '))
        {
            if (lang != "auto" && !WhisperLanguages.Accepts(lang)) continue;
            if (Path.GetFileName(Path.ChangeExtension(mediaPath, $".{lang}.forced.noforeignlang")) == fileName) return true;
            foreach (var type in new[] { "", "forced", "translated" })
            {
                var pass = new SameCut(template, label, lang, type, lang);
                if (pass.Paths(mediaPath, [""]).Contains(fileName, StringComparer.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }

    internal bool Usable(string content, long durationTicks)
    {
        var end = WhisperProvider.ParseLastSrtTimestamp(content);
        // Full files resume. Forced and Canary files are saved only at the end.
        // Whisper can return a partial English translation on cancellation and cannot resume it.
        var duration = TimeSpan.FromTicks(durationTicks).TotalSeconds;
        return end > 0 && (Type != "translated" || Language != "en"
            || end >= duration - Math.Min(30, duration * 0.05));
    }

    internal static async Task<bool> PublishAsync(string content, string target, CancellationToken token, Action? beforeMove = null)
    {
        if (File.Exists(target)) return false;
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, content, token);
            beforeMove?.Invoke();
            File.Move(temp, target, overwrite: false);
            return true;
        }
        catch (IOException) when (File.Exists(target)) { return false; }
        finally { File.Delete(temp); }
    }
}
