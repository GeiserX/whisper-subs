using System.Text.RegularExpressions;
using MediaBrowser.Controller.Entities;

namespace WhisperSubs.Controller;

internal sealed record SameCut(string Template, string Label, string Language, string Type, string AudioLanguage)
{
    // Preserve unknown words and release suffixes. Short tags can be part of the title.
    private static readonly Regex Encode = new(
        @"(?<keep>[\[{]edition[-:=][^\]}]+[\]}]|(?:cd|disc|disk|part|pt)[ ._-]*\d+)|" +
        @"(?<![\p{L}\p{M}\d])(?:480p|576p|720p|1080[pi]|2160p|4320p|[xh][ .-]?26[45]|(?:8|10|12)[ .-]?bit|" +
        @"(?:aac|e?ac3|ddp?|truehd|dts(?:[ .-]?hd(?:[ .-]?ma)?)?|flac|mp3)[ .-]?[257]\.[01](?:ch)?|[257]\.[01]ch|" +
        @"(?<tag>4k|8k|uhd|fhd|hevc|avc|av1|vp9|hdr(?:10\+?)?|hlg|dolby[ .-]?vision|dovi|dv|sdr|blu[ .-]?ray|b[dr]rip|" +
        @"web[ .-]?(?:dl|rip)|remux|aac|e?ac3|ddp?|truehd|dts(?:[ .-]?hd(?:[ .-]?ma)?)?|flac|atmos|mp3|mkv|mp4|avi))(?![\p{L}\p{M}\d])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string StripEncode(string name)
    {
        var suffix = Regex.Match(name, @"(?<![\p{L}\d])(?:19|20)\d\d(?![\p{L}\d])| - ");
        bool AfterTitle(int index) => (suffix.Success && suffix.Index < index)
            || Regex.IsMatch(name[..index], @"\w.*[\[({][^\])}]*$");
        var kept = Encode.Replace(name, m => m.Groups["keep"].Success
            || (m.Groups["tag"].Success && !AfterTitle(m.Index)) ? m.Value : "");
        return Regex.Replace(kept, @"[\s._()\[\]{}-]+", " ").Trim().ToLowerInvariant();
    }

    internal static bool Matches(Video a, Video b)
    {
        if (a.RunTimeTicks is not > 0 || b.RunTimeTicks is not > 0
            || Math.Abs(a.RunTimeTicks.Value - b.RunTimeTicks.Value) > 2 * TimeSpan.TicksPerSecond
            || a.Video3DFormat != b.Video3DFormat || string.IsNullOrEmpty(a.Path) || string.IsNullOrEmpty(b.Path)) return false;

        static bool Equal(string x, string y) => StripEncode(x) is { Length: > 0 } title
            && !Regex.IsMatch(title, @"^\d{4}$") && title == StripEncode(y);
        var dir = Path.GetDirectoryName(a.Path)!;
        var other = Path.GetDirectoryName(b.Path)!;
        return Equal(Path.GetFileNameWithoutExtension(a.Path), Path.GetFileNameWithoutExtension(b.Path))
            && (dir == other || Path.GetDirectoryName(dir) == Path.GetDirectoryName(other)
                && Equal(Path.GetFileName(dir), Path.GetFileName(other)));
    }

    // "Film.en.WhisperSubs.srt" is the English subtitle of "Film.mkv", even beside "Film.en.mkv".
    internal static bool BelongsToSibling(string path, string sibling, string file, string template, string label)
    {
        var own = Path.GetFileNameWithoutExtension(path) ?? "";
        var stem = Path.GetFileNameWithoutExtension(sibling) ?? "";
        var name = Path.GetFileName(file);
        if (stem.Length <= own.Length || name.Length <= stem.Length
            || !name.StartsWith(stem, StringComparison.OrdinalIgnoreCase) || !"._- [(".Contains(name[stem.Length])) return false;

        var language = stem[own.Length..].Trim('.', '_', '-', ' ', '[', ']', '(', ')');
        return !new[] { "", "forced", "translated" }
            .SelectMany(type => new SameCut(template, label, language, type, language).Paths(path, [""]))
            .Append(Path.ChangeExtension(path, $".{language}.forced.noforeignlang"))
            .Any(f => string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase));
    }

    internal int? AudioIndex(IEnumerable<string?> a, IEnumerable<string?> b)
    {
        var tracks = a.Select(SubtitleInventory.WhisperLanguageForAudioTag).ToArray();
        var index = Array.IndexOf(tracks, AudioLanguage);
        // English translations carry no source language in the filename.
        return index >= 0 && index == Array.LastIndexOf(tracks, AudioLanguage) && !tracks.Contains(null)
            && (Type != "translated" || Language != "en" || tracks.Length == 1)
            && tracks.SequenceEqual(b.Select(SubtitleInventory.WhisperLanguageForAudioTag)) ? index : null;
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

    internal bool Usable(double end, long durationTicks)
    {
        var duration = TimeSpan.FromTicks(durationTicks).TotalSeconds;
        return end > 0 && (Type != "translated" || Language != "en" || end >= duration - Math.Min(30, duration * 0.05));
    }

    internal static async Task<bool> PublishAsync(string content, string target, CancellationToken token)
    {
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, content, token);
            File.Move(temp, target, overwrite: false);
            return true;
        }
        catch (IOException) when (File.Exists(target)) { return false; }
        finally { File.Delete(temp); }
    }
}
