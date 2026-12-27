using System;
using System.IO;
using System.Linq;
using System.Xml;

namespace WhisperSubs.Setup
{
    /// <summary>
    /// Why a downloaded binary was rejected. <see cref="Reason"/> says only what is wrong, so it can also
    /// be shown after another build was installed; <see cref="Advice"/> is for when none was.
    /// </summary>
    internal sealed record BinaryProblem(string Reason, string Advice = "", string? MissingLibrary = null)
    {
        public override string ToString() => Advice.Length == 0 ? Reason : $"{Reason} {Advice}";
    }

    /// <summary>What the setup panels say about the installed build. Shared by the three binary downloaders.</summary>
    internal static class BinaryFallback
    {
        /// <summary>
        /// The sentence shown when the chosen build was replaced by a more compatible one: the choice, its
        /// own reason, and what ended up installed. Persisted in the plugin configuration.
        /// </summary>
        internal static string Note(BinaryVariant[] variants, string chosen, BinaryProblem problem, string installed)
        {
            var name = DisplayName(variants, chosen);
            // A missing library stops the program before it starts. Other builds can start and then fail.
            var verb = problem.MissingLibrary != null ? "start" : "work";
            var note = $"You chose {name}. It does not {verb} on this server: {Clause(problem.Reason)}. "
                     + $"{DisplayName(variants, installed)} was installed instead.";

            // Only the CPU build is sure to run once this one library is there. A GPU build may still lack
            // its driver, and the loader names only the first library it misses.
            return chosen == "cpu" && problem.MissingLibrary == "libgomp.so.1"
                ? $"{note} To use {name}, install libgomp1 in the container (apt install libgomp1) and download it again."
                : note;
        }

        /// <summary>
        /// The display name of the installed build, or "" when <paramref name="binaryPath"/> is not the file
        /// the plugin downloaded: nothing is known about a binary the admin pointed at.
        /// </summary>
        internal static string InstalledName(BinaryVariant[] variants, string? variant, string? binaryPath, string? downloadedPath)
            => !string.IsNullOrEmpty(variant) && IsDownloaded(binaryPath, downloadedPath)
                ? variants.FirstOrDefault(v => v.Id == variant)?.DisplayName ?? "" : "";

        /// <summary>Whether the binary in use is the file the plugin downloaded.</summary>
        internal static bool IsDownloaded(string? binaryPath, string? downloadedPath)
            => !string.IsNullOrEmpty(binaryPath) && !string.IsNullOrEmpty(downloadedPath)
                && string.Equals(Path.GetFullPath(binaryPath), Path.GetFullPath(downloadedPath), StringComparison.Ordinal);

        internal static string DisplayName(BinaryVariant[] variants, string id)
            => variants.FirstOrDefault(v => v.Id == id)?.DisplayName ?? "another build";

        /// <summary>
        /// The reason as the end of a sentence. It can carry a program's stderr, so line breaks and
        /// characters that the XML configuration file cannot hold become spaces.
        /// </summary>
        private static string Clause(string reason)
        {
            var printable = new string(reason.Select(c => XmlConvert.IsXmlChar(c) ? c : ' ').ToArray());
            var text = string.Join(' ', printable.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.');
            return text.Length == 0 ? text : char.ToLowerInvariant(text[0]) + text[1..];
        }
    }
}
