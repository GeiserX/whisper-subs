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
    [InlineData("", new string[0])]
    [InlineData(null, new string[0])]
    [InlineData("...", new string[0])]
    public void ExtractEditionMarkers_RecognizesEditionsAndIgnoresEncodeTags(string? path, string[] expected)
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
    public void IsSameCut_SameDurationButDifferentEditionTag_ReturnsFalse()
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
    public void BuildDeduplicationPlan_SkipsSameCutAlternatesAndKeepsDifferentCuts()
    {
        var primaryId = Guid.NewGuid();
        var alt720Id = Guid.NewGuid();
        var directorsCutId = Guid.NewGuid();
        var orphanAltId = Guid.NewGuid();
        var selfRefId = Guid.NewGuid();

        var primary = new VersionDescriptor(
            primaryId, "/media/Film (2022) 1080p.mkv", null, TwoHoursTicks, new[] { "es", "en" });
        var alt720 = new VersionDescriptor(
            alt720Id, "/media/Film (2022) 1080p - 720p.mp4", primaryId, TwoHoursTicks + TimeSpan.FromMilliseconds(300).Ticks, new[] { "spa", "eng" });
        var directorsCut = new VersionDescriptor(
            directorsCutId, "/media/Film (2022) Director's Cut.mkv", primaryId, TwoHoursTicks + TimeSpan.FromMinutes(15).Ticks, new[] { "es", "en" });
        var orphanAlt = new VersionDescriptor(
            orphanAltId, "/media/Orphan - 720p.mp4", Guid.NewGuid(), TwoHoursTicks, new[] { "en" });
        var selfRef = new VersionDescriptor(
            selfRefId, "/media/Self.mkv", selfRefId, TwoHoursTicks, new[] { "en" });

        var lookup = new Dictionary<Guid, VersionDescriptor> { [primaryId] = primary };

        var plan = MediaVersionGrouping.BuildDeduplicationPlan(
            new[] { primary, alt720, directorsCut, orphanAlt, selfRef },
            id => lookup.TryGetValue(id, out var d) ? d : null);

        Assert.Single(plan.SkippedAlternateToPrimaryId);
        Assert.Equal(primaryId, plan.SkippedAlternateToPrimaryId[alt720Id]);
        Assert.False(plan.SkippedAlternateToPrimaryId.ContainsKey(directorsCutId));
        Assert.False(plan.SkippedAlternateToPrimaryId.ContainsKey(orphanAltId));
        Assert.False(plan.SkippedAlternateToPrimaryId.ContainsKey(selfRefId));
        Assert.Single(plan.SameCutAlternatesByPrimaryId[primaryId]);
        Assert.Equal(alt720Id, plan.SameCutAlternatesByPrimaryId[primaryId][0]);
    }

    [Fact]
    public void BuildMirroredSubtitlePath_RemapsOwnedSidecarsAndRejectsNonOwnedOrForeignFiles()
    {
        var primaryMedia = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay.mkv");
        var altMedia = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay - 720p.mp4");

        // Full WhisperSubs sidecar
        var fullSrc = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay.es.WhisperSubs.srt");
        var fullExpected = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay - 720p.es.WhisperSubs.srt");
        Assert.Equal(fullExpected, MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, fullSrc, altMedia, "WhisperSubs"));

        // Forced WhisperSubs sidecar
        var forcedSrc = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay.es.WhisperSubs.forced.srt");
        var forcedExpected = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay - 720p.es.WhisperSubs.forced.srt");
        Assert.Equal(forcedExpected, MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, forcedSrc, altMedia, "WhisperSubs"));

        // Translated sidecar living in Jellyfin's internal metadata directory
        var translatedSrc = Path.Combine("/config", "metadata", "library", "aa", "1234", "La jungla 4.0 (2007) BluRay.en.WhisperSubs.translated.srt");
        var translatedExpected = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay - 720p.en.WhisperSubs.translated.srt");
        Assert.Equal(translatedExpected, MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, translatedSrc, altMedia, "WhisperSubs"));

        // Legacy .generated.srt sidecar
        var legacySrc = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay.es.generated.srt");
        var legacyExpected = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay - 720p.es.generated.srt");
        Assert.Equal(legacyExpected, MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, legacySrc, altMedia, "WhisperSubs"));

        // User-supplied (non-plugin) subtitle must not be mirrored
        var userSrc = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay.es.srt");
        Assert.Null(MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, userSrc, altMedia, "WhisperSubs"));

        // Non-.srt file (e.g. .noforeignlang marker) must not be mirrored
        var markerSrc = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay.es.WhisperSubs.forced.noforeignlang");
        Assert.Null(MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, markerSrc, altMedia, "WhisperSubs"));

        // Sibling movie sharing a prefix ("Movie" vs "Movie 2") must not match
        var siblingSrc = Path.Combine("/media", "Peliculas", "La jungla 4.0 (2007) BluRay 2.es.WhisperSubs.srt");
        Assert.Null(MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, siblingSrc, altMedia, "WhisperSubs"));

        // Empty/missing arguments or identical paths
        Assert.Null(MediaVersionGrouping.BuildMirroredSubtitlePath("", fullSrc, altMedia, "WhisperSubs"));
        Assert.Null(MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, "", altMedia, "WhisperSubs"));
        Assert.Null(MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, fullSrc, "", "WhisperSubs"));
        Assert.Null(MediaVersionGrouping.BuildMirroredSubtitlePath(primaryMedia, fullSrc, primaryMedia, "WhisperSubs"));
    }

    [Fact]
    public void NeedsMirrorWrite_WritesWhenMissingOrChangedAndSkipsWhenUpToDate()
    {
        var t1 = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
        var t2 = t1.AddMinutes(5);

        Assert.True(MediaVersionGrouping.NeedsMirrorWrite(1024, t1, targetExists: false, 0, DateTime.MinValue));
        Assert.True(MediaVersionGrouping.NeedsMirrorWrite(2048, t1, targetExists: true, 1024, t1));
        Assert.True(MediaVersionGrouping.NeedsMirrorWrite(1024, t2, targetExists: true, 1024, t1));
        Assert.False(MediaVersionGrouping.NeedsMirrorWrite(1024, t1, targetExists: true, 1024, t1));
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
