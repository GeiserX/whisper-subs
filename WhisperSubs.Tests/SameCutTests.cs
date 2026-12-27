using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using WhisperSubs.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using WhisperSubs.Configuration;
using WhisperSubs.Controller;
using Xunit;

namespace WhisperSubs.Tests;

[CollectionDefinition("SameCut", DisableParallelization = true)]
public class SameCutCollection { }

[Collection("SameCut")]
public class SameCutTests : IDisposable
{
    private const long Duration = 3600L * TimeSpan.TicksPerSecond;
    private const string Early = "1\n00:00:02,000 --> 00:00:03,000\nHello\n";
    private const string Late = "2\n00:59:56,000 --> 00:59:58,000\nBye\n";
    private static readonly SameCut Full = new(SubtitleNaming.DefaultTemplate, SubtitleNaming.DefaultLabel, "en", "", "en");
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("samecut-");
    private readonly Mock<ILibraryManager> _library = new();
    private readonly ILibraryManager _original = BaseItem.LibraryManager;
    private readonly SubtitleManager _manager;

    public SameCutTests()
    {
        BaseItem.LibraryManager = _library.Object;
        _manager = new SubtitleManager(_library.Object, NullLogger<SubtitleManager>.Instance);
    }

    public void Dispose()
    {
        BaseItem.LibraryManager = _original;
        _dir.Delete(true);
    }

    private static Video Film(string path = "Film.mkv") => new()
        { Id = Guid.NewGuid(), Path = path, RunTimeTicks = Duration, ForcedSortName = "Film" };

    [Theory]
    [InlineData("Film (2020) - 1080p.mkv", "Film (2020) - 2160p HDR.mp4")]
    [InlineData("Film (2020) - 1080p.mkv", "film.2020.720p.x264-GRP.mp4")]
    [InlineData("Film.4K.HDR10+.BluRay.Remux.TrueHD.7.1.Atmos.mkv", "Film - 720p WEB-DL H.264 AAC2.0.mp4")]
    [InlineData("Film.1080p.DTS-HD.MA.5.1.HEVC.10bit.mkv", "Film.2160p.DV.H265.12-bit.mp4")]
    [InlineData("Film (2020) 4K/Film - 4K.mkv", "Film.2020.720p/Film.720p.mp4")]
    [InlineData("Film - Part 1 4K.mkv", "film.part.1.1080p.mp4")]
    public void OnlyEncodeChanges(string a, string b)
        => Assert.True(SameCut.Matches(Film(a), Film(b)));

    [Theory]
    [InlineData("Film.European.Version", "Film.US.Version")]
    [InlineData("Film.R-Rated", "Film.PG-13")]
    [InlineData("Film.DC", "Film")]
    [InlineData("Film.Réalisateur Cut", "Film")]
    [InlineData("Film.ディレクターズカット", "Film")]
    [InlineData("Film.Part 1", "Film.Part 2")]
    [InlineData("Film {edition-Theatrical}/Film", "Film {edition-Final Cut}/Film")]
    [InlineData("Film - Director's Cut", "Film - Theatrical")]
    [InlineData("Film.Extended", "Film")]
    [InlineData("Film.1080p-CD1", "Film.720p-CD2")]
    [InlineData("Film.disc 2", "Film.disc 1")]
    [InlineData("Film.part1", "Film.part2")]
    [InlineData("Film.3D.SBS", "Film")]
    [InlineData("Film.1080p-3D", "Film.720p")]
    [InlineData("Film.1080p-DC", "Film.720p")]
    [InlineData("Film.1080p-IMAX", "Film.720p")]
    [InlineData("Film.1080p-Disc2", "Film.720p")]
    [InlineData("Film.1080p-Part1", "Film.720p-Part2")]
    [InlineData("Film-Archive", "Film")]
    [InlineData("Film {edition-4K}", "Film {edition-720p}")]
    [InlineData("Film.Extended/Film", "Film/Film")]
    [InlineData("Film.Anniversary.Edition", "Film.Special.Edition")]
    [InlineData("Film.1080p", "Film.1080p.別版")]
    public void OtherDifferencesAreNotSafe(string a, string b)
        => Assert.False(SameCut.Matches(Film(a + ".mkv"), Film(b + ".mp4")));

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(-1L)]
    public void UnknownRuntime(long? runtime)
    {
        var a = Film();
        var b = Film();
        a.RunTimeTicks = runtime;
        b.RunTimeTicks = 1;
        Assert.False(SameCut.Matches(a, b));
        Assert.False(SameCut.Matches(b, a));
    }

    [Fact]
    public void RuntimeToleranceIsExactlyTwoSeconds()
    {
        var a = Film();
        var b = Film();
        b.RunTimeTicks += 2 * TimeSpan.TicksPerSecond;
        Assert.True(SameCut.Matches(a, b));
        b.RunTimeTicks++;
        Assert.False(SameCut.Matches(a, b));
        Assert.False(SameCut.Matches(b, a));
    }

    [Fact]
    public void ThreeDFormatMustMatchEvenForIdenticalNames()
    {
        var a = Film();
        a.Video3DFormat = (Video3DFormat)1;
        Assert.False(SameCut.Matches(a, Film()));
    }

    [Fact]
    public void OrderedAudioWithDuplicateTracks()
    {
        Assert.True(Full.SameAudio(["eng", "spa", "en"], ["en", "es", "eng"]));
        Assert.False(Full.SameAudio(["eng", "spa"], ["es", "en"]));
        Assert.False(Full.SameAudio(["eng", "spa", "en"], ["en", "es"]));
    }

    [Fact]
    public void EmptyAudioIsNotAMatch() => Assert.False(Full.SameAudio([], []));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("und")]
    [InlineData("unknown")]
    [InlineData("zzz")]
    [InlineData("dc")]
    public void EvenOneUnknownTrackDisqualifiesBoth(string? unknown)
        => Assert.False(Full.SameAudio(["en", unknown], ["en", unknown]));

    [Fact]
    public void SelectedLanguageMustExistOnBoth()
        => Assert.False(Full.SameAudio(["es", "fr"], ["es", "fr"]));

    [Fact]
    public void EnglishTranslationCannotRevealWhichForeignTrackWasUsed()
    {
        var pass = Full with { Type = "translated", AudioLanguage = "es" };
        Assert.False(pass.SameAudio(["es", "fr"], ["es", "fr"]));
        Assert.True(pass.SameAudio(["spa"], ["es"]));
    }

    [Fact]
    public void CanaryRequiresEnglishTrack()
    {
        var pass = Full with { Type = "translated", Language = "it" };
        Assert.True(pass.SameAudio(["fr", "en"], ["fra", "eng"]));
        Assert.False(pass.SameAudio(["fr"], ["fr"]));
    }

    [Theory]
    [InlineData("", "WhisperSubs", "generated")]
    [InlineData("forced", "WhisperSubs.forced", "forced.generated")]
    [InlineData("translated", "WhisperSubs.translated", "translated")]
    public void OnlyExactNamesForThisVersionLanguageAndPass(string type, string current, string legacy)
    {
        var pass = Full with { Type = type };
        var paths = pass.Paths("/video/Movie.mkv", ["/video", "/metadata"]).ToList();
        Assert.Equal(new[] { $"/video/Movie.en.{current}.srt", $"/metadata/Movie.en.{current}.srt",
            $"/video/Movie.en.{legacy}.srt", $"/metadata/Movie.en.{legacy}.srt" }, paths);
        Assert.DoesNotContain("/video/Movie.dc.en.generated.srt", paths);
        Assert.DoesNotContain("/video/Movie.en.srt", paths);
        Assert.DoesNotContain("/video/Movie.en.forced.noforeignlang", paths);
    }

    [Fact]
    public void UseTheWritersTemplateForBothPaths()
    {
        var pass = Full with { Template = "{name}-{lang}.{label}{.type}", Label = "Mine", Type = "forced" };
        Assert.Contains("/source/A.Movie.1080p-en.Mine.forced.srt", pass.Paths("/source/A...Movie.1080p.mkv", ["/source"]));
        Assert.Equal("/target/A.Movie.4K-en.Mine.forced.srt", pass.Target("/target/A...Movie.4K.mp4"));
    }

    [Theory]
    [InlineData("", "en", true)]
    [InlineData("forced", "en", true)]
    [InlineData("translated", "en", false)]
    [InlineData("translated", "es", true)]
    public void OnlyEnglishTranslationRequiresACueNearTheEnd(string type, string language, bool earlyAllowed)
    {
        var pass = Full with { Type = type, Language = language };
        Assert.Equal(earlyAllowed, pass.Usable(Early, Duration));
        Assert.True(pass.Usable(Late, Duration));
        Assert.False(pass.Usable("", Duration));
        Assert.False(pass.Usable("  ", Duration));
        Assert.False(pass.Usable("broken", Duration));
    }

    [Fact]
    public void NoOtherVersions() => Assert.False(SameCut.CanReuse(Film(), true, false));

    [Fact]
    public void DefaultOnAndExplicitOptOut()
    {
        var video = Film();
        video.LocalAlternateVersions = ["Film.720p.mp4"];
        Assert.True(SameCut.CanReuse(video, new PluginConfiguration().ShareSubtitlesAcrossSameCutVersions, false));
        Assert.False(SameCut.CanReuse(video, false, false));
    }

    [Fact]
    public void ExplicitForceDisablesReuse()
    {
        var video = Film();
        video.PrimaryVersionId = Guid.NewGuid().ToString();
        Assert.False(SameCut.CanReuse(video, true, true));
    }

    [Fact]
    public async Task ExistingFileNeverChanges()
    {
        var path = Path.Combine(_dir.FullName, "sub.srt");
        File.WriteAllText(path, "edited");
        Assert.False(await SameCut.PublishAsync(Early, path, default));
        Assert.Equal("edited", File.ReadAllText(path));
    }

    [Fact]
    public async Task AnotherWriterWonBetweenCheckAndMove()
    {
        var path = Path.Combine(_dir.FullName, "sub.srt");
        Assert.False(await SameCut.PublishAsync(Early, path, default, () => File.WriteAllText(path, "raced")));
        Assert.Equal("raced", File.ReadAllText(path));
        Assert.Single(_dir.GetFiles());
    }

    private void Register(Video v)
    {
        _library.Setup(l => l.GetItemById(v.Id)).Returns(v);
        _library.Setup(l => l.GetNewItemId(v.Path, typeof(Video))).Returns(v.Id);
    }

    [Fact]
    public void EveryVersionCanReachLinkedAndLocalSiblings()
    {
        var a = Film("Film.4k.mkv");
        var b = Film("Film.1080p.mkv");
        var c = Film("Film.720p.mkv");
        var d = Film("Film.480p.mkv");
        a.LinkedAlternateVersions = [new() { ItemId = b.Id }];
        b.PrimaryVersionId = a.Id.ToString("N");
        a.LocalAlternateVersions = [c.Path];
        c.OwnerId = a.Id;
        b.LocalAlternateVersions = [d.Path];
        d.OwnerId = b.Id;
        Video[] group = [a, b, c, d];
        foreach (var v in group) Register(v);
        foreach (var v in group)
            Assert.Equal(group.Except([v]).OrderBy(x => x.Id), _manager.Siblings(v).OrderBy(x => x.Id));
    }

    [Fact]
    public void OwnershipAloneDoesNotMakeAPartAnAlternate()
    {
        var a = Film();
        Register(a);
        var part = Film("Film.cd2.mp4");
        part.OwnerId = a.Id;
        Assert.Empty(_manager.Siblings(part));
    }

    private sealed class TestVideo : Video
    {
        public int Reads;
        public override string GetInternalMetadataPath() => Path + ".metadata";
        public override IReadOnlyList<MediaStream> GetMediaStreams()
        {
            Reads++;
            return [new() { Type = MediaStreamType.Audio, Language = "eng" }];
        }
    }

    private (TestVideo Source, TestVideo Target) Pair()
    {
        var source = new TestVideo { Path = Path.Combine(_dir.FullName, "Film.1080p.mkv"), RunTimeTicks = Duration, Id = Guid.NewGuid() };
        var target = new TestVideo { Path = Path.Combine(_dir.FullName, "Film.720p.mkv"), RunTimeTicks = Duration, Id = Guid.NewGuid() };
        target.PrimaryVersionId = source.Id.ToString();
        Register(source);
        Directory.CreateDirectory(source.GetInternalMetadataPath());
        File.WriteAllText(source.Path, "");
        File.WriteAllText(target.Path, "");
        return (source, target);
    }

    [Fact]
    public void ALongerVersionNameIsNotAnOwnedResumeFileOrMarker()
    {
        var (source, target) = Pair();
        target.Path = Path.Combine(_dir.FullName, "Film.mkv");
        File.WriteAllText(Full.Target(source.Path), Early);
        File.WriteAllText(Path.ChangeExtension(source.Path, ".en.forced.noforeignlang"), "");
        File.WriteAllText(Path.Combine(_dir.FullName, "Film.dc.en.generated.srt"), Early);
        Assert.Empty(SubtitleManager.FindGeneratedFiles(target, _dir.FullName, "Film.*.forced.noforeignlang"));
        Assert.Empty(SubtitleManager.FindGeneratedFiles(target, _dir.FullName, "Film.*.srt"));
        File.WriteAllText(Full.Target(target.Path), Late);
        Assert.Equal(Full.Target(target.Path), Assert.Single(SubtitleManager.FindGeneratedFiles(target, _dir.FullName, "Film.*.srt")));
    }

    [Fact]
    public async Task FullPassRefreshesOnlyTheRecipientWithoutInvokingAnEngine()
    {
        var (source, target) = Pair();
        var refresh = new Mock<IProviderManager>();
        var original = BaseItem.ProviderManager;
        var engine = new Mock<ISubtitleProvider>();
        File.WriteAllText(Full.Target(source.Path), Late);
        try
        {
            BaseItem.ProviderManager = refresh.Object;
            await _manager.GenerateSubtitleAsync(target, engine.Object, "en", default);
            Assert.Equal(Late, File.ReadAllText(Full.Target(target.Path)));
            refresh.Verify(r => r.QueueRefresh(target.Id, It.IsAny<MetadataRefreshOptions>(), RefreshPriority.Normal), Times.Once);
            refresh.VerifyNoOtherCalls();
            engine.Verify(e => e.TranscribeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(),
                It.IsAny<bool>(), It.IsAny<string>()), Times.Never);
        }
        finally { BaseItem.ProviderManager = original; }
    }

    [Fact]
    public void ShortTranslationStillNeedsTheEnd()
    {
        var translation = Full with { Type = "translated", AudioLanguage = "fr" };
        Assert.False(translation.Usable(Early, TimeSpan.FromSeconds(20).Ticks));
    }

    [Fact]
    public async Task ReuseLegacyFromMetadataIntoOwnMetadata()
    {
        var (source, target) = Pair();
        var old = Path.Combine(source.GetInternalMetadataPath(), "Film.1080p.en.generated.srt");
        File.WriteAllText(old, Early);
        _library.Setup(l => l.GetLibraryOptions(target)).Returns(new MediaBrowser.Model.Configuration.LibraryOptions { SaveSubtitlesWithMedia = false });
        Assert.Equal(SubtitleManager.GenerationOutcome.Succeeded,
            await _manager.TryReuseAsync(target, target.Path, Full, false, default));
        var output = Path.Combine(target.GetInternalMetadataPath(), "Film.720p.en.WhisperSubs.srt");
        Assert.Equal(Early, File.ReadAllText(output));
        Assert.Equal(Early, File.ReadAllText(old));
        Assert.False(File.Exists(Full.Target(target.Path)));
        File.WriteAllText(output, "edited");
        Assert.Equal(SubtitleManager.GenerationOutcome.Skipped,
            await _manager.TryReuseAsync(target, target.Path, Full, false, default));
        Assert.Equal("edited", File.ReadAllText(output));
    }

    [Fact]
    public async Task RejectMissingMediaMismatchedRuntimeAndAbsentSourceBeforeReadingStreams()
    {
        var (source, target) = Pair();
        Assert.Null(await _manager.TryReuseAsync(target, target.Path, Full, false, default));
        File.WriteAllText(Full.Target(source.Path), Late);
        source.RunTimeTicks += TimeSpan.TicksPerMinute;
        Assert.Null(await _manager.TryReuseAsync(target, target.Path, Full, false, default));
        source.RunTimeTicks = Duration;
        File.Delete(source.Path);
        Assert.Null(await _manager.TryReuseAsync(target, target.Path, Full, false, default));
        Assert.Equal(0, source.Reads);
        Assert.Equal(0, target.Reads);
    }

    [Fact]
    public async Task ANoForeignMarkerStaysWithItsOwnVersion()
    {
        var (source, target) = Pair();
        var forced = Full with { Type = "forced" };
        File.WriteAllText(Path.ChangeExtension(source.Path, ".en.forced.noforeignlang"), "");
        Assert.Null(await _manager.TryReuseAsync(target, target.Path, forced, false, default));
        var ownMarker = Path.ChangeExtension(target.Path, ".en.forced.noforeignlang");
        Assert.False(File.Exists(ownMarker));
        File.WriteAllText(ownMarker, "");
        File.WriteAllText(forced.Target(source.Path), Early);
        Assert.Equal(SubtitleManager.GenerationOutcome.Skipped,
            await _manager.TryReuseAsync(target, target.Path, forced, false, default));
        Assert.False(File.Exists(forced.Target(target.Path)));
    }
}
