using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using WhisperSubs.Configuration;
using WhisperSubs.Controller;
using Xunit;

namespace WhisperSubs.Tests;

public class MediaVersionGroupingTests
{
    private static readonly long TwoHoursTicks = TimeSpan.FromHours(2).Ticks;

    [Fact]
    public void ParsePrimaryVersionId_ParsesValidGuidsAndRejectsBlankOrEmpty()
    {
        var id = Guid.NewGuid();
        Assert.Equal(id, MediaVersionGrouping.ParsePrimaryVersionId(id.ToString("N")));
        Assert.Equal(id, MediaVersionGrouping.ParsePrimaryVersionId(id.ToString("D")));
        Assert.Null(MediaVersionGrouping.ParsePrimaryVersionId(null));
        Assert.Null(MediaVersionGrouping.ParsePrimaryVersionId(""));
        Assert.Null(MediaVersionGrouping.ParsePrimaryVersionId("   "));
        Assert.Null(MediaVersionGrouping.ParsePrimaryVersionId(Guid.Empty.ToString()));
        Assert.Null(MediaVersionGrouping.ParsePrimaryVersionId("not-a-guid"));
    }

    [Fact]
    public void NormalizeAudioLanguageSet_CollapsesAliasesDuplicatesAndUndetermined()
    {
        var set = MediaVersionGrouping.NormalizeAudioLanguageSet(
            new[] { "spa", "es", "spanish", "ENG", "und", "", null });
        Assert.Equal(2, set.Count);
        Assert.Contains("es", set);
        Assert.Contains("en", set);

        Assert.Empty(MediaVersionGrouping.NormalizeAudioLanguageSet(null));
        Assert.Empty(MediaVersionGrouping.NormalizeAudioLanguageSet(new string?[] { null, "", "und" }));
    }

    [Theory]
    [InlineData("/media/Movie (2020) 1080p.mkv", new string[0])]
    [InlineData("/media/Movie (2020) 1080p - 720p.mp4", new string[0])]
    [InlineData("/media/Movie (2020) 4K HDR Remastered BluRay.mkv", new string[0])]
    [InlineData("/media/Movie (2003) Director's Cut.mkv", new[] { "directors-cut" })]
    [InlineData("/media/Movie.2003.Directors.Cut.1080p.mkv", new[] { "directors-cut" })]
    [InlineData("/media/Movie (2003) Extended Edition - 720p.mp4", new[] { "extended" })]
    [InlineData("/media/Movie (2003) Theatrical Cut.mkv", new[] { "theatrical" })]
    [InlineData("/media/Movie (2003) Unrated Uncut.mkv", new[] { "unrated", "uncut" })]
    [InlineData("/media/Blade Runner (1982) Final Cut.mkv", new[] { "final-cut" })]
    [InlineData("/media/Apocalypse Now (1979) Redux.mkv", new[] { "redux" })]
    [InlineData("/media/Movie (2003) Special Edition.mkv", new[] { "special-edition" })]
    [InlineData("/media/Movie (2003) Producer's Cut.mkv", new[] { "producers-cut" })]
    [InlineData("/media/Movie (2003) Assembly Cut.mkv", new[] { "assembly-cut" })]
    [InlineData("/media/Movie (2003) Alternate Ending.mkv", new[] { "alternate-cut" })]
    [InlineData("/media/Movie (2003) Ultimate Edition.mkv", new[] { "ultimate-cut" })]
    [InlineData("/media/Movie (2003) Workprint.mkv", new[] { "workprint" })]
    [InlineData("/media/Movie (2003) Uncensored.mkv", new[] { "uncensored" })]
    [InlineData("/media/Movie (2003) Fan Edit.mkv", new[] { "fan-edit" })]
    [InlineData("/media/Movie (2003) International Cut.mkv", new[] { "international-cut" })]
    [InlineData("/media/Movie (2003) TV Cut.mkv", new[] { "tv-cut" })]
    [InlineData("/media/Movie (2021) Filmmaker's Cut.mkv", new[] { "cut:filmmaker" })]
    [InlineData("/media/Movie (2021) Snyder Cut.mkv", new[] { "cut:snyder" })]
    [InlineData("/media/Movie (2021) Custom Edit.mkv", new[] { "edit:custom" })]
    [InlineData("/media/Movie (2021) {edition-Restored Archive}.mkv", new[] { "edition:restored archive" })]
    [InlineData("", new string[0])]
    [InlineData(null, new string[0])]
    [InlineData("...", new string[0])]
    public void ExtractEditionMarkers_RecognizesListedAndUnlistedEditionsAndIgnoresEncodeTags(string? path, string[] expected)
    {
        var markers = MediaVersionGrouping.ExtractEditionMarkers(path);
        Assert.Equal(expected.Length, markers.Count);
        foreach (var token in expected)
        {
            Assert.Contains(token, markers);
        }
    }

    [Fact]
    public void IsSameCut_SameEncodeWithSmallContainerDrift_ReturnsTrue()
    {
        var primaryId = Guid.NewGuid();
        var primary = new VersionDescriptor(
            primaryId,
            "/media/Peliculas/La jungla 4.0 (2007) BluRay 1080p.mkv",
            null,
            TwoHoursTicks,
            new[] { "spa", "eng" });
        var alt720p = new VersionDescriptor(
            Guid.NewGuid(),
            "/media/Peliculas/La jungla 4.0 (2007) BluRay 1080p - 720p.mp4",
            primaryId,
            TwoHoursTicks + TimeSpan.FromMilliseconds(450).Ticks,
            new[] { "es", "en", "es" });

        var (sameCut, reason) = MediaVersionGrouping.IsSameCut(primary, alt720p);
        Assert.True(sameCut);
        Assert.Equal("same cut", reason);
    }

    [Fact]
    public void IsSameCut_SameEditionOnBothVersions_ReturnsTrue()
    {
        var primaryId = Guid.NewGuid();
        var primary = new VersionDescriptor(
            primaryId,
            "/media/Peliculas/LOTR (2003) Extended Edition 4K.mkv",
            null,
            TwoHoursTicks,
            new[] { "en" });
        var alt720p = new VersionDescriptor(
            Guid.NewGuid(),
            "/media/Peliculas/LOTR (2003) Extended Edition 4K - 720p.mp4",
            primaryId,
            TwoHoursTicks,
            new[] { "eng" });

        var (sameCut, _) = MediaVersionGrouping.IsSameCut(primary, alt720p);
        Assert.True(sameCut);
    }

    [Fact]
    public void IsSameCut_DifferentCutDuration_ReturnsFalse()
    {
        var primaryId = Guid.NewGuid();
        var theatrical = new VersionDescriptor(
            primaryId,
            "/media/Peliculas/Movie (2003).mkv",
            null,
            TwoHoursTicks,
            new[] { "en" });
        var directorsCut = new VersionDescriptor(
            Guid.NewGuid(),
            "/media/Peliculas/Movie (2003) 1080p.mkv",
            primaryId,
            TwoHoursTicks + TimeSpan.FromMinutes(12).Ticks,
            new[] { "en" });

        var (sameCut, reason) = MediaVersionGrouping.IsSameCut(theatrical, directorsCut);
        Assert.False(sameCut);
        Assert.Contains("runtime differs", reason);
    }

    [Fact]
    public void IsSameCut_SameDurationButDifferentEditionOrUnlistedCutLabel_ReturnsFalse()
    {
        var primaryId = Guid.NewGuid();
        var theatrical = new VersionDescriptor(
            primaryId,
            "/media/Peliculas/Movie (2003) Theatrical.mkv",
            null,
            TwoHoursTicks,
            new[] { "en" });
        var unrated = new VersionDescriptor(
            Guid.NewGuid(),
            "/media/Peliculas/Movie (2003) Unrated.mkv",
            primaryId,
            TwoHoursTicks,
            new[] { "en" });

        var (sameCut, reason) = MediaVersionGrouping.IsSameCut(theatrical, unrated);
        Assert.False(sameCut);
        Assert.Equal("edition markers differ", reason);

        var plain = new VersionDescriptor(primaryId, "/media/Peliculas/Movie (2021).mkv", null, TwoHoursTicks, new[] { "en" });
        var fanEdit = new VersionDescriptor(Guid.NewGuid(), "/media/Peliculas/Movie (2021) Fan Edit.mkv", primaryId, TwoHoursTicks, new[] { "en" });
        var filmmakerCut = new VersionDescriptor(Guid.NewGuid(), "/media/Peliculas/Movie (2021) Filmmaker's Cut.mkv", primaryId, TwoHoursTicks, new[] { "en" });
        var customTag = new VersionDescriptor(Guid.NewGuid(), "/media/Peliculas/Movie (2021) {edition-B&W Cut}.mkv", primaryId, TwoHoursTicks, new[] { "en" });

        Assert.False(MediaVersionGrouping.IsSameCut(plain, fanEdit).SameCut);
        Assert.False(MediaVersionGrouping.IsSameCut(plain, filmmakerCut).SameCut);
        Assert.False(MediaVersionGrouping.IsSameCut(plain, customTag).SameCut);
    }

    [Fact]
    public void IsSameCut_DifferentAudioLanguages_ReturnsFalse()
    {
        var primaryId = Guid.NewGuid();
        var primary = new VersionDescriptor(
            primaryId,
            "/media/Peliculas/Movie (2020) 1080p.mkv",
            null,
            TwoHoursTicks,
            new[] { "spa", "eng" });
        var dubbedOnly = new VersionDescriptor(
            Guid.NewGuid(),
            "/media/Peliculas/Movie (2020) 720p.mp4",
            primaryId,
            TwoHoursTicks,
            new[] { "fra" });

        var (sameCut, reason) = MediaVersionGrouping.IsSameCut(primary, dubbedOnly);
        Assert.False(sameCut);
        Assert.Equal("audio languages differ", reason);
    }

    [Fact]
    public void IsSameCut_RespectsCaseSensitiveAndCaseInsensitivePathComparison()
    {
        var primaryId = Guid.NewGuid();
        var upper = new VersionDescriptor(primaryId, "/media/Movie.mkv", null, TwoHoursTicks, new[] { "en" });
        var lower = new VersionDescriptor(Guid.NewGuid(), "/media/movie.mkv", primaryId, TwoHoursTicks, new[] { "en" });

        // Case-sensitive filesystem (Linux): distinct files, allowed to match as same cut.
        Assert.True(MediaVersionGrouping.IsSameCut(upper, lower, pathComparison: StringComparison.Ordinal).SameCut);

        // Case-insensitive filesystem (Windows/macOS): same file, rejected.
        var (sameCut, reason) = MediaVersionGrouping.IsSameCut(upper, lower, pathComparison: StringComparison.OrdinalIgnoreCase);
        Assert.False(sameCut);
        Assert.Equal("same path", reason);
    }

    [Fact]
    public void IsSameCut_UnknownRuntimeOrInvalidInputs_FailSafeReturnsFalse()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var valid = new VersionDescriptor(id1, "/media/a.mkv", null, TwoHoursTicks, new[] { "en" });
        var noRuntime = new VersionDescriptor(id2, "/media/a - 720p.mp4", id1, null, new[] { "en" });
        var zeroRuntime = new VersionDescriptor(id2, "/media/a - 720p.mp4", id1, 0, new[] { "en" });
        var emptyPath = new VersionDescriptor(id2, "", id1, TwoHoursTicks, new[] { "en" });
        var samePath = new VersionDescriptor(id2, "/media/a.mkv", id1, TwoHoursTicks, new[] { "en" });

        Assert.False(MediaVersionGrouping.IsSameCut(null, valid).SameCut);
        Assert.False(MediaVersionGrouping.IsSameCut(valid, null).SameCut);
        Assert.False(MediaVersionGrouping.IsSameCut(valid, valid).SameCut);
        Assert.False(MediaVersionGrouping.IsSameCut(valid, noRuntime).SameCut);
        Assert.False(MediaVersionGrouping.IsSameCut(valid, zeroRuntime).SameCut);
        Assert.False(MediaVersionGrouping.IsSameCut(valid, emptyPath).SameCut);
        Assert.False(MediaVersionGrouping.IsSameCut(valid, samePath).SameCut);
    }

    [Fact]
    public void BuildDeduplicationPlan_SkipsSameCutAlternatesKeepsDifferentCutsAndRespectsSupplierGate()
    {
        var primaryId = Guid.NewGuid();
        var embeddedOnlyPrimaryId = Guid.NewGuid();
        var alt720Id = Guid.NewGuid();
        var altOfEmbeddedOnlyId = Guid.NewGuid();
        var directorsCutId = Guid.NewGuid();
        var orphanAltId = Guid.NewGuid();
        var selfRefId = Guid.NewGuid();

        var primary = new VersionDescriptor(
            primaryId, "/media/Film (2022) 1080p.mkv", null, TwoHoursTicks, new[] { "es", "en" });
        var embeddedOnlyPrimary = new VersionDescriptor(
            embeddedOnlyPrimaryId, "/media/Embedded (2022) 1080p.mkv", null, TwoHoursTicks, new[] { "en" });
        var alt720 = new VersionDescriptor(
            alt720Id, "/media/Film (2022) 1080p - 720p.mp4", primaryId, TwoHoursTicks + TimeSpan.FromMilliseconds(300).Ticks, new[] { "spa", "eng" });
        var altOfEmbeddedOnly = new VersionDescriptor(
            altOfEmbeddedOnlyId, "/media/Embedded (2022) 1080p - 720p.mp4", embeddedOnlyPrimaryId, TwoHoursTicks, new[] { "en" });
        var directorsCut = new VersionDescriptor(
            directorsCutId, "/media/Film (2022) Director's Cut.mkv", primaryId, TwoHoursTicks + TimeSpan.FromMinutes(15).Ticks, new[] { "es", "en" });
        var orphanAlt = new VersionDescriptor(
            orphanAltId, "/media/Orphan - 720p.mp4", Guid.NewGuid(), TwoHoursTicks, new[] { "en" });
        var selfRef = new VersionDescriptor(
            selfRefId, "/media/Self.mkv", selfRefId, TwoHoursTicks, new[] { "en" });

        var lookup = new Dictionary<Guid, VersionDescriptor>
        {
            [primaryId] = primary,
            [embeddedOnlyPrimaryId] = embeddedOnlyPrimary,
        };

        var plan = MediaVersionGrouping.BuildDeduplicationPlan(
            new[] { primary, embeddedOnlyPrimary, alt720, altOfEmbeddedOnly, directorsCut, orphanAlt, selfRef },
            id => lookup.TryGetValue(id, out var d) ? d : null,
            canPrimarySupplySubtitles: id => id == primaryId);

        Assert.Single(plan.SkippedAlternateToPrimaryId);
        Assert.Equal(primaryId, plan.SkippedAlternateToPrimaryId[alt720Id]);
        Assert.False(plan.SkippedAlternateToPrimaryId.ContainsKey(altOfEmbeddedOnlyId));
        Assert.False(plan.SkippedAlternateToPrimaryId.ContainsKey(directorsCutId));
        Assert.False(plan.SkippedAlternateToPrimaryId.ContainsKey(orphanAltId));
        Assert.False(plan.SkippedAlternateToPrimaryId.ContainsKey(selfRefId));
        Assert.Single(plan.SameCutAlternatesByPrimaryId[primaryId]);
        Assert.Equal(alt720Id, plan.SameCutAlternatesByPrimaryId[primaryId][0]);
    }

    [Fact]
    public void SourceSubtitleSearchPattern_UsesPrefixWhenNameIsFirstAndWildcardOtherwise()
    {
        Assert.Equal("Movie.*.srt", MediaVersionGrouping.SourceSubtitleSearchPattern("Movie", SubtitleNaming.DefaultTemplate));
        Assert.Equal("Movie.*.srt", MediaVersionGrouping.SourceSubtitleSearchPattern("Movie", null));
        Assert.Equal("*Movie*.srt", MediaVersionGrouping.SourceSubtitleSearchPattern("Movie", "{lang}.{name}.{label}{.type}"));
    }

    [Fact]
    public void BuildMirroredSubtitlePath_RemapsDefaultCustomAndLegacyTemplatesAndExcludesAlternateSidecars()
    {
        var primaryMedia = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay.mkv");
        var altMedia = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay - 720p.mp4");

        // Full WhisperSubs sidecar (default template)
        var fullSrc = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay.es.WhisperSubs.srt");
        var fullExpected = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay - 720p.es.WhisperSubs.srt");
        Assert.Equal(fullExpected, MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, fullSrc, altMedia, "WhisperSubs"));
        Assert.True(MediaVersionGrouping.IsPrimaryOwnedSubtitle(primaryMedia, fullSrc, "WhisperSubs"));

        // Forced WhisperSubs sidecar
        var forcedSrc = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay.es.WhisperSubs.forced.srt");
        var forcedExpected = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay - 720p.es.WhisperSubs.forced.srt");
        Assert.Equal(forcedExpected, MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, forcedSrc, altMedia, "WhisperSubs"));

        // Translated sidecar living in Jellyfin's internal metadata directory
        var translatedSrc = Path.Combine("/config", "metadata", "library", "aa", "1234", "La jungla 4.0 (2007) BluRay.en.WhisperSubs.translated.srt");
        var translatedExpected = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay - 720p.en.WhisperSubs.translated.srt");
        Assert.Equal(translatedExpected, MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, translatedSrc, altMedia, "WhisperSubs"));

        // Legacy .generated.srt / .forced.generated.srt / .translated.srt sidecars
        var legacySrc = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay.es.generated.srt");
        var legacyExpected = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay - 720p.es.generated.srt");
        Assert.Equal(legacyExpected, MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, legacySrc, altMedia, "WhisperSubs"));
        Assert.True(MediaVersionGrouping.IsPrimaryOwnedSubtitle(primaryMedia, legacySrc, "WhisperSubs"));

        var legacyForcedSrc = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay.es.forced.generated.srt");
        var legacyForcedExpected = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay - 720p.es.forced.generated.srt");
        Assert.Equal(legacyForcedExpected, MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, legacyForcedSrc, altMedia, "WhisperSubs"));

        // Legacy "Keep .generated" preset written with an older label stays mirrorable after a label change
        var oldLabelLegacySrc = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay.en.OldLabel.generated.srt");
        var oldLabelLegacyExpected = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay - 720p.en.OldLabel.generated.srt");
        Assert.Equal(oldLabelLegacyExpected, MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, oldLabelLegacySrc, altMedia, "WhisperSubs"));
        Assert.True(MediaVersionGrouping.IsPrimaryOwnedSubtitle(primaryMedia, oldLabelLegacySrc, "WhisperSubs"));

        // Custom template where {lang} precedes {name}
        var langFirstTemplate = "{lang}.{name}.{label}{.type}";
        var customSrc = Path.Combine("/media", "Peliculas", "en.La jungla 4.0 (2007) BluRay.WhisperSubs.srt");
        var customExpected = Path.Combine("/media", "Peliculas", "en.La jungla 4.0 (2007) BluRay - 720p.WhisperSubs.srt");
        Assert.Equal(customExpected, MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, customSrc, altMedia, "WhisperSubs", langFirstTemplate));
        Assert.True(MediaVersionGrouping.IsPrimaryOwnedSubtitle(primaryMedia, customSrc, "WhisperSubs", langFirstTemplate));

        // Previously written default-template file still matches after switching to a custom template
        Assert.Equal(fullExpected, MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, fullSrc, altMedia, "WhisperSubs", langFirstTemplate));
        Assert.True(MediaVersionGrouping.IsPrimaryOwnedSubtitle(primaryMedia, fullSrc, "WhisperSubs", langFirstTemplate));

        // Custom template with bare {type} between dots
        var bareTypeTemplate = "{name}.{lang}.{type}.{label}";
        var bareFullSrc = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay.es.WhisperSubs.srt");
        var bareForcedSrc = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay.es.forced.WhisperSubs.srt");
        Assert.Equal(
            Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay - 720p.es.WhisperSubs.srt"),
            MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, bareFullSrc, altMedia, "WhisperSubs", bareTypeTemplate));
        Assert.Equal(
            Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay - 720p.es.forced.WhisperSubs.srt"),
            MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, bareForcedSrc, altMedia, "WhisperSubs", bareTypeTemplate));

        // Leading, trailing, and hyphenated bare {type} templates
        Assert.Equal(
            Path.Combine("/media", "Peliculas", "forced.La jungla 4.0 (2007) BluRay - 720p.es.WhisperSubs.srt"),
            MediaVersionGrouping.BuildMirroredSubtitlePath(
                primaryMedia,
                Path.Combine("/media", "Peliculas", "forced.La jungla 4.0 (2007) BluRay.es.WhisperSubs.srt"),
                altMedia,
                "WhisperSubs",
                "{type}.{name}.{lang}.{label}"));
        Assert.Equal(
            Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay - 720p.es.WhisperSubs.forced.srt"),
            MediaVersionGrouping.BuildMirroredSubtitlePath(
                primaryMedia,
                Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay.es.WhisperSubs.forced.srt"),
                altMedia,
                "WhisperSubs",
                "{name}.{lang}.{label}.{type}"));
        Assert.Equal(
            Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay - 720p.es-forced.WhisperSubs.srt"),
            MediaVersionGrouping.BuildMirroredSubtitlePath(
                primaryMedia,
                Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay.es-forced.WhisperSubs.srt"),
                altMedia,
                "WhisperSubs",
                "{name}.{lang}-{type}.{label}"));

        // Alternate's own sidecar (Movie.mkv + Movie.720p.mkv) must NEVER be mistaken for primary's
        var dotPrimary = Path.Combine("/media", "Movie.mkv");
        var dotAlt = Path.Combine("/media", "Movie.720p.mkv");
        var dotAltSidecar = Path.Combine("/media", "Movie.720p.en.WhisperSubs.srt");
        var dotAltOldLabel = Path.Combine("/media", "Movie.720p.en.OldLabel.generated.srt");
        Assert.Null(MediaVersionGrouping.BuildMirroredSubtitlePath(dotPrimary, dotAltSidecar, dotAlt, "WhisperSubs"));
        Assert.False(MediaVersionGrouping.IsPrimaryOwnedSubtitle(dotPrimary, dotAltSidecar, "WhisperSubs"));
        Assert.Null(MediaVersionGrouping.BuildMirroredSubtitlePath(dotPrimary, dotAltOldLabel, dotAlt, "WhisperSubs"));
        Assert.False(MediaVersionGrouping.IsPrimaryOwnedSubtitle(dotPrimary, dotAltOldLabel, "WhisperSubs"));

        // User-supplied (non-plugin) subtitle must not be mirrored
        var userSrc = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay.es.srt");
        Assert.Null(MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, userSrc, altMedia, "WhisperSubs"));
        Assert.False(MediaVersionGrouping.IsPrimaryOwnedSubtitle(primaryMedia, userSrc, "WhisperSubs"));

        // Non-.srt file (e.g. .noforeignlang marker) must not be mirrored
        var markerSrc = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay.es.WhisperSubs.forced.noforeignlang");
        Assert.Null(MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, markerSrc, altMedia, "WhisperSubs"));
        Assert.False(MediaVersionGrouping.IsPrimaryOwnedSubtitle(primaryMedia, markerSrc, "WhisperSubs"));

        // Sibling movie sharing a prefix ("Movie" vs "Movie 2") must not match
        var siblingSrc = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay 2.es.WhisperSubs.srt");
        Assert.Null(MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, siblingSrc, altMedia, "WhisperSubs"));

        // Empty/missing arguments or identical paths
        Assert.Null(MediaVersionGrouping.BuildMirroredSubtitlePath("", fullSrc, altMedia, "WhisperSubs"));
        Assert.Null(MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, "", altMedia, "WhisperSubs"));
        Assert.Null(MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, fullSrc, "", "WhisperSubs"));
        Assert.Null(MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, fullSrc, primaryMedia, "WhisperSubs"));
        Assert.False(MediaVersionGrouping.IsPrimaryOwnedSubtitle("", fullSrc, "WhisperSubs"));
        Assert.False(MediaVersionGrouping.IsPrimaryOwnedSubtitle(primaryMedia, "", "WhisperSubs"));
        Assert.False(MediaVersionGrouping.IsPrimaryOwnedSubtitle(primaryMedia, fullSrc, ""));
    }

    [Fact]
    public void BuildMirroredNoForeignMarkerPath_RemapsPrimaryMarkerAndRejectsInvalidOrAlternateMarkers()
    {
        var primaryMedia = Path.Combine("/media", "Movie.mkv");
        var altMedia = Path.Combine("/media", "Movie.720p.mkv");
        var primaryMarker = Path.Combine("/media", "Movie.es.forced.noforeignlang");
        var expectedAltMarker = Path.Combine("/media", "Movie.720p.es.forced.noforeignlang");

        Assert.Equal(expectedAltMarker, MediaVersionGrouping.BuildMirroredNoForeignMarkerPath(primaryMedia, primaryMarker, altMedia));
        // Alternate's own marker must not match primary
        Assert.Null(MediaVersionGrouping.BuildMirroredNoForeignMarkerPath(primaryMedia, expectedAltMarker, altMedia));
        // Non-marker file, missing args, or same path
        Assert.Null(MediaVersionGrouping.BuildMirroredNoForeignMarkerPath(primaryMedia, Path.Combine("/media", "Movie.es.WhisperSubs.srt"), altMedia));
        Assert.Null(MediaVersionGrouping.BuildMirroredNoForeignMarkerPath("", primaryMarker, altMedia));
        Assert.Null(MediaVersionGrouping.BuildMirroredNoForeignMarkerPath(primaryMedia, "", altMedia));
        Assert.Null(MediaVersionGrouping.BuildMirroredNoForeignMarkerPath(primaryMedia, primaryMarker, ""));
        Assert.Null(MediaVersionGrouping.BuildMirroredNoForeignMarkerPath(primaryMedia, primaryMarker, primaryMedia));
    }

    [Fact]
    public void OrderPrimariesBeforeSameCutAlternates_MovesAlternatesAfterPrimariesPreservingRelativeOrder()
    {
        var p1 = Guid.NewGuid();
        var a1 = Guid.NewGuid();
        var s1 = Guid.NewGuid();
        var p2 = Guid.NewGuid();
        var a2 = Guid.NewGuid();

        var altMap = new Dictionary<Guid, Guid>
        {
            [a1] = p1,
            [a2] = p2,
        };

        var ordered = MediaVersionGrouping.OrderPrimariesBeforeSameCutAlternates(
            new[] { a1, p1, a2, s1, p2 },
            id => id,
            altMap);

        Assert.Equal(new[] { p1, s1, p2, a1, a2 }, ordered);

        // No-op fast path when empty or single
        var single = MediaVersionGrouping.OrderPrimariesBeforeSameCutAlternates(
            new[] { p1 }, id => id, altMap);
        Assert.Equal(new[] { p1 }, single);

        var noAlts = MediaVersionGrouping.OrderPrimariesBeforeSameCutAlternates(
            new[] { p1, p2 }, id => id, new Dictionary<Guid, Guid>());
        Assert.Equal(new[] { p1, p2 }, noAlts);
    }

    [Fact]
    public void NeedsMirrorWrite_WritesWhenMissingNewerOrSameTickDifferentSizeAndPreservesNewerTarget()
    {
        var t1 = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
        var t2 = t1.AddMinutes(5);

        Assert.True(MediaVersionGrouping.NeedsMirrorWrite(1024, t1, targetExists: false, 0, DateTime.MinValue));
        Assert.True(MediaVersionGrouping.NeedsMirrorWrite(2048, t1, targetExists: true, 1024, t1));
        Assert.True(MediaVersionGrouping.NeedsMirrorWrite(1024, t2, targetExists: true, 1024, t1));
        Assert.False(MediaVersionGrouping.NeedsMirrorWrite(1024, t1, targetExists: true, 1024, t1));
        // Strictly newer target is preserved even if size differs
        Assert.False(MediaVersionGrouping.NeedsMirrorWrite(1024, t1, targetExists: true, 2048, t2));
        Assert.False(MediaVersionGrouping.NeedsMirrorWrite(1024, t1, targetExists: true, 1024, t2));
    }

    [Fact]
    public void ShareSubtitlesAcrossSameCutVersions_DefaultsTrueAndAffectsSkipCacheSignatureOnlyWhenOff()
    {
        var defaultConfig = new PluginConfiguration();
        Assert.True(defaultConfig.ShareSubtitlesAcrossSameCutVersions);

        // Existing installs without the key in JSON keep the default true
        var deserialized = JsonSerializer.Deserialize<PluginConfiguration>("{}");
        Assert.NotNull(deserialized);
        Assert.True(deserialized!.ShareSubtitlesAcrossSameCutVersions);

        var sigDefault = SubtitleSkipCache.ComputeSignature(defaultConfig);
        Assert.DoesNotContain("versionDedup", sigDefault);

        var offConfig = new PluginConfiguration { ShareSubtitlesAcrossSameCutVersions = false };
        var sigOff = SubtitleSkipCache.ComputeSignature(offConfig);
        Assert.Contains("versionDedup=0", sigOff);
        Assert.NotEqual(sigDefault, sigOff);
    }
}
