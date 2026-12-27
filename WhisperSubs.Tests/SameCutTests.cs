using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using WhisperSubs.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging;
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
    private readonly TestManager _manager;

    private sealed class TestManager(ILibraryManager library, ILogger<SubtitleManager>? logger = null)
        : SubtitleManager(library, logger ?? NullLogger<SubtitleManager>.Instance)
    {
        public Func<string, int, double?> Start = (_, _) => 0;
        internal override Task<double?> ProbeAudioStartAsync(string path, int index, CancellationToken token)
            => Task.FromResult(Start(path, index));
    }

    public SameCutTests()
    {
        BaseItem.LibraryManager = _library.Object;
        _manager = new TestManager(_library.Object);
    }

    public void Dispose()
    {
        BaseItem.LibraryManager = _original;
        _dir.Delete(true);
    }

    private static TestVideo Film(string path = "Film.mkv") => new()
        { Id = Guid.NewGuid(), Path = path, RunTimeTicks = Duration, ForcedSortName = "Film" };

    [Theory]
    [InlineData("Film (2020) - 1080p.mkv", "Film (2020) - 2160p HDR.mp4")]
    [InlineData("Film [4K HDR].mkv", "Film [720p].mp4")]
    [InlineData("Film (2010) - 5.1ch.mkv", "Film (2010) - AAC2.0.mp4")]
    [InlineData("Film (2020) - 1080p.mkv", "film.2020.720p.x264.mp4")]
    [InlineData("Film - 4K.HDR10+.BluRay.Remux.TrueHD.7.1.Atmos.mkv", "Film - 720p WEB-DL H.264 AAC2.0.mp4")]
    [InlineData("Film - 1080p.DTS-HD.MA.5.1.HEVC.10bit.mkv", "Film - 2160p.DV.H265.12-bit.mp4")]
    [InlineData("Film (2020) 4K/Film - 4K.mkv", "Film.2020.720p/Film.720p.mp4")]
    [InlineData("Film - Part 1 4K.mkv", "film.part.1.1080p.mp4")]
    public void OnlyEncodeChanges(string a, string b)
        => Assert.True(SameCut.Matches(Film(a), Film(b)));

    [Theory]
    [InlineData("Film.1080p-THEATRICAL", "Film.720p-UNRATED")]
    [InlineData("Film.1080p-EXTENDED", "Film.720p-THEATRICAL")]
    [InlineData("Film.1080p-UNRATED", "Film.720p-RATED")]
    [InlineData("Film.1080p-UNCUT", "Film.720p-CENSORED")]
    [InlineData("Film.1080p-RESTORED", "Film.720p-ORIGINAL")]
    [InlineData("Film.1080p-INTERNATIONAL", "Film.720p-EUROPEAN")]
    [InlineData("Film.1080p-DIRECTORS", "Film.720p-PRODUCERS")]
    [InlineData("Film.1080p-FINAL", "Film.720p-ALTERNATE")]
    [InlineData("Film.1080p-SPECIAL", "Film.720p-STANDARD")]
    [InlineData("Film.1080p-REMASTERED", "Film.720p-RESTORED")]
    [InlineData("Film.1080p-FANEDIT", "Film.720p-REDUX")]
    [InlineData("Film.1080p-LIMITED", "Film.720p-UNLIMITED")]
    [InlineData("Film.1080p-REMIX", "Film.720p-ORIGINAL")]
    [InlineData("Film.1080p-REVISED", "Film.720p-ORIGINAL")]
    [InlineData("Film.1080p-CENSORED", "Film.720p-UNCENSORED")]
    [InlineData("Film.1080p-GERMAN", "Film.720p-FRENCH")]
    [InlineData("Film.1080p-JAPANESE", "Film.720p-AMERICAN")]
    [InlineData("Film (2020).2.0", "Film (2020)")]
    [InlineData("Film - 5.1", "Film")]
    [InlineData("4K (2020)", "HDR (2020)")]
    [InlineData("The 4K Movie", "The Movie")]
    [InlineData("The DV Movie", "The HDR Movie")]
    [InlineData("The UHD Movie", "The FHD Movie")]
    [InlineData("The AVI Movie", "The MP4 Movie")]
    [InlineData("The HLG Movie", "The SDR Movie")]
    [InlineData("2020.1080p", "2020.720p")]
    [InlineData("1080p", "720p")]
    [InlineData("Film {edition-Extended}/1080p/Film", "Film {edition-Theatrical}/720p/Film")]
    [InlineData("Film {edition-Extended}/Film/Film", "Film {edition-Theatrical}/Film/Film")]
    [InlineData("Film/1080p/Film", "Film/720p/Film")]
    [InlineData("Film/1080p", "Film/720p")]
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
        Assert.NotNull(Full.AudioIndex(["eng", "spa", "es"], ["en", "es", "spa"]));
        Assert.Null(Full.AudioIndex(["eng", "spa"], ["es", "en"]));
        Assert.Null(Full.AudioIndex(["eng", "spa", "en"], ["en", "es"]));
    }

    [Theory]
    [InlineData("", "en", "en")]
    [InlineData("forced", "en", "en")]
    [InlineData("translated", "en", "fr")]
    [InlineData("translated", "it", "en")]
    public void DuplicateSourceLanguageCannotIdentifyTrack(string type, string target, string audio)
    {
        var pass = Full with { Type = type, Language = target, AudioLanguage = audio };
        Assert.Null(pass.AudioIndex([audio, audio], [audio, audio]));
    }

    [Fact]
    public void EmptyAudioIsNotAMatch() => Assert.Null(Full.AudioIndex([], []));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("und")]
    [InlineData("unknown")]
    [InlineData("zzz")]
    [InlineData("dc")]
    public void EvenOneUnknownTrackDisqualifiesBoth(string? unknown)
        => Assert.Null(Full.AudioIndex(["en", unknown], ["en", unknown]));

    [Fact]
    public void SelectedLanguageMustExistOnBoth()
        => Assert.Null(Full.AudioIndex(["es", "fr"], ["es", "fr"]));

    [Fact]
    public void EnglishTranslationCannotRevealWhichForeignTrackWasUsed()
    {
        var pass = Full with { Type = "translated", AudioLanguage = "es" };
        Assert.Null(pass.AudioIndex(["es", "fr"], ["es", "fr"]));
        Assert.NotNull(pass.AudioIndex(["spa"], ["es"]));
    }

    [Fact]
    public void CanaryRequiresEnglishTrack()
    {
        var pass = Full with { Type = "translated", Language = "it" };
        Assert.Equal(1, pass.AudioIndex(["fr", "en"], ["fra", "eng"]));
        Assert.Null(pass.AudioIndex(["fr"], ["fr"]));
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
        Assert.Equal(earlyAllowed, pass.Usable(WhisperProvider.ParseLastSrtTimestamp(Early), Duration));
        Assert.True(pass.Usable(WhisperProvider.ParseLastSrtTimestamp(Late), Duration));
        Assert.False(pass.Usable(WhisperProvider.ParseLastSrtTimestamp(""), Duration));
        Assert.False(pass.Usable(WhisperProvider.ParseLastSrtTimestamp("  "), Duration));
        Assert.False(pass.Usable(WhisperProvider.ParseLastSrtTimestamp("broken"), Duration));
    }

    [Fact]
    public void NoOtherVersions()
    {
        var video = Film();
        Assert.Empty(SubtitleManager.Siblings(video));
        Assert.Equal(0, video.GroupReads);
        _library.VerifyNoOtherCalls();
    }

    [Fact]
    public void DefaultOnAndExplicitOptOut()
    {
        var (_, target) = Pair();
        Assert.True(new PluginConfiguration().ShareSubtitlesAcrossSameCutVersions);
        Assert.Empty(SubtitleManager.Siblings(target, enabled: false));
        Assert.Equal(0, target.GroupReads);
        Assert.Single(SubtitleManager.Siblings(target));
    }

    [Fact]
    public async Task ExplicitForceDisablesReuse()
    {
        var (source, target) = Pair();
        File.WriteAllText(Full.Target(source.Path), Late);
        Assert.Null((await _manager.TryReuseAsync(target, target.Path, Full, true, default)).Outcome);
        Assert.Equal(0, target.GroupReads);
        Assert.False(File.Exists(Full.Target(target.Path)));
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
        var (source, target) = Pair();
        var path = Full.Target(target.Path);
        File.WriteAllText(Full.Target(source.Path), Late);
        _manager.Start = (_, _) =>
        {
            if (!File.Exists(path)) File.WriteAllText(path, "raced");
            return 0;
        };
        Assert.Equal(SubtitleManager.GenerationOutcome.Skipped,
            (await _manager.TryReuseAsync(target, target.Path, Full, false, default)).Outcome);
        Assert.Equal("raced", File.ReadAllText(path));
        Assert.Empty(_dir.GetFiles("*.tmp"));
    }

    private void Register(Video v)
    {
        _library.Setup(l => l.GetItemById(v.Id)).Returns(v);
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
        a.Group = b.Group = group;
        foreach (var v in group) Register(v);
        foreach (var v in group)
            Assert.Equal(group.Except([v]).OrderBy(x => x.Id), SubtitleManager.Siblings(v).OrderBy(x => x.Id));
    }

    [Fact]
    public void OwnershipAloneDoesNotMakeAPartAnAlternate()
    {
        var a = Film();
        a.Group = [a, Film("Film.1080p.mkv")];
        Register(a);
        var part = Film("Film.cd2.mp4");
        part.OwnerId = a.Id;
        Assert.Empty(SubtitleManager.Siblings(part));
    }

    private sealed class TestVideo : Video
    {
        public int Reads, GroupReads;
        public Video[]? Group;
        public string[] Languages = ["eng"];
        public override IReadOnlyList<MediaSourceInfo> GetMediaSources(bool enablePathSubstitution)
        {
            GroupReads++;
            return (Group ?? throw new MissingMethodException()).Select(v => new MediaSourceInfo { Id = v.Id.ToString("N") }).ToList();
        }
        public override string GetInternalMetadataPath() => Path + ".metadata";
        public override IReadOnlyList<MediaStream> GetMediaStreams()
        {
            Reads++;
            return Languages.Select(l => new MediaStream { Type = MediaStreamType.Audio, Language = l }).ToList();
        }
    }

    private (TestVideo Source, TestVideo Target) Pair()
    {
        var source = new TestVideo { Path = Path.Combine(_dir.FullName, "Film.1080p.mkv"), RunTimeTicks = Duration, Id = Guid.NewGuid() };
        var target = new TestVideo { Path = Path.Combine(_dir.FullName, "Film.720p.mkv"), RunTimeTicks = Duration, Id = Guid.NewGuid() };
        target.LocalAlternateVersions = [source.Path];
        target.Group = [target, source];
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
        var dc = Film(Path.Combine(_dir.FullName, "Film.dc.mkv"));
        Register(dc);
        target.Group = [target, source, dc];
        File.WriteAllText(Path.Combine(_dir.FullName, "Film.dc.en.generated.srt"), Early);
        Assert.Empty(SubtitleManager.FindGeneratedFiles(target, _dir.FullName, "Film.*.forced.noforeignlang"));
        Assert.Empty(SubtitleManager.FindGeneratedFiles(target, _dir.FullName, "Film.*.srt"));
        File.WriteAllText(Full.Target(target.Path), Late);
        Assert.Equal(Full.Target(target.Path), Assert.Single(SubtitleManager.FindGeneratedFiles(target, _dir.FullName, "Film.*.srt")));
    }

    [Theory]
    [InlineData("Film.eng.generated.srt")]
    [InlineData("Film.EN.WhisperSubs.srt")]
    [InlineData("Film.en.OldLabel.generated.srt")]
    [InlineData("Film[en].WhisperSubs.srt")]
    [InlineData("Film.en.1080p.WhisperSubs.srt")]
    [InlineData("Film.1080plus.en.generated.srt")]
    public void KeepEverythingExceptKnownLongerSiblingNames(string file)
    {
        var (_, target) = Pair();
        target.Path = Path.Combine(_dir.FullName, "Film.mkv");
        var own = Path.Combine(_dir.FullName, file);
        File.WriteAllText(own, Late);
        Assert.Contains(own, SubtitleManager.FindGeneratedFiles(target, _dir.FullName, "Film*.srt"));
    }

    [Theory]
    [InlineData("Film.en.WhisperSubs.srt", true)]
    [InlineData("Film.en.generated.srt", true)]
    [InlineData("Film.en.WhisperSubs.forced.srt", true)]
    [InlineData("Film.en.forced.generated.srt", true)]
    [InlineData("Film.en.WhisperSubs.translated.srt", true)]
    [InlineData("Film.en.forced.noforeignlang", true)]
    [InlineData("Film.en.en.WhisperSubs.srt", false)]
    [InlineData("Film.en.en.generated.srt", false)]
    [InlineData("Film.en.es.forced.noforeignlang", false)]
    public void AVersionNamedLikeALanguageDoesNotTakeThisVersionsFiles(string file, bool own)
    {
        var (source, target) = Pair();
        source.Path = Path.Combine(_dir.FullName, "Film.en.mkv");
        target.Path = Path.Combine(_dir.FullName, "Film.mkv");
        File.WriteAllText(Path.Combine(_dir.FullName, file), Late);
        Assert.Equal(own ? 1 : 0, SubtitleManager.FindGeneratedFiles(target, _dir.FullName, "Film.*").Count(f => Path.GetFileName(f) == file));
    }

    [Fact]
    public async Task PartialFullStaysInMemory()
    {
        var (source, target) = Pair();
        File.WriteAllText(Full.Target(source.Path), Early);
        var result = await _manager.TryReuseAsync(target, target.Path, Full, false, default);
        Assert.Null(result.Outcome);
        Assert.Equal(Early, result.Partial);
        Assert.False(File.Exists(Full.Target(target.Path)));
    }

    // An engine can fail on the silence after the last line. The copy must not cost this version its subtitle.
    // The media here is empty, so each attempt fails: what counts is that a second one follows, without the copy.
    [Fact]
    public async Task WhenTheRestOfACopyFails_TheWholeTitleIsTranscribed()
    {
        var (source, target) = Pair();
        File.WriteAllText(Full.Target(source.Path), Early);
        var log = new Mock<ILogger<SubtitleManager>>();
        await Assert.ThrowsAnyAsync<Exception>(() => new TestManager(_library.Object, log.Object)
            .GenerateSubtitleAsync(target, Mock.Of<ISubtitleProvider>(), "en", default));

        int Logged(string text) => log.Invocations.Count(i => i.Arguments[2]?.ToString()?.Contains(text) == true);
        Assert.Equal(1, Logged("all of it is transcribed"));
        Assert.Equal(1, Logged("Error generating full subtitle"));
        Assert.Equal(1, Logged("Reusing "));
        Assert.False(File.Exists(Full.Target(target.Path)));
    }

    [Fact]
    public async Task ItsOwnFileIsLeftToTheNormalPass()
    {
        var (source, target) = Pair();
        File.WriteAllText(Full.Target(source.Path), Late);
        File.WriteAllText(Full.Target(target.Path), Early);
        Assert.Equal(default, await _manager.TryReuseAsync(target, target.Path, Full, false, default));
        Assert.Equal(Early, File.ReadAllText(Full.Target(target.Path)));
    }

    [Theory]
    [InlineData(0.0, 0.0, true)]
    [InlineData(1.0, 1.05, true)]
    [InlineData(1.0, 1.051, false)]
    [InlineData(0.0, 0.050001, false)]
    [InlineData(-0.1, 0.0, false)]
    [InlineData(0.0, null, false)]
    [InlineData(null, 0.0, false)]
    public async Task BothSelectedTracksNeedStartTimesWithin50ms(double? first, double? second, bool copy)
    {
        var (source, target) = Pair();
        source.Languages = target.Languages = ["fra", "eng"];
        _manager.Start = (path, index) => index == 1 ? (path == source.Path ? first : second) : null;
        File.WriteAllText(Full.Target(source.Path), Late);
        await _manager.TryReuseAsync(target, target.Path, Full, false, default);
        Assert.Equal(copy, File.Exists(Full.Target(target.Path)));
    }

    [Fact]
    public async Task MissingApiDoesNotFailTheJobOrHideOwnFiles()
    {
        var (_, target) = Pair();
        target.Group = null;
        File.WriteAllText(Full.Target(target.Path), Late);
        Assert.Single(SubtitleManager.FindGeneratedFiles(target, _dir.FullName, "Film.720p.*.srt"));
        Assert.Null((await _manager.TryReuseAsync(target, target.Path, Full, false, default)).Outcome);
        Assert.Equal(2, target.GroupReads);
    }

    [Fact]
    public async Task LockedSourceDoesNotHideAnotherVersion()
    {
        var (source, target) = Pair();
        var fallback = Film(Path.Combine(_dir.FullName, "Film.480p.mkv"));
        File.WriteAllText(fallback.Path, "");
        Register(fallback);
        target.Group = [target, source, fallback];
        File.WriteAllText(Full.Target(fallback.Path), Late);
        using var locked = File.Open(Full.Target(source.Path), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        Assert.Equal(SubtitleManager.GenerationOutcome.Succeeded,
            (await _manager.TryReuseAsync(target, target.Path, Full, false, default)).Outcome);
        Assert.Equal(Late, File.ReadAllText(Full.Target(target.Path)));
    }

    [Theory]
    [InlineData(30, true)]
    [InlineData(31, false)]
    public async Task FullPublishesOnlyWithinTheFinalThirtySeconds(int remaining, bool publish)
    {
        var (source, target) = Pair();
        target.RunTimeTicks = source.RunTimeTicks = TimeSpan.FromSeconds(remaining + 3).Ticks;
        File.WriteAllText(Full.Target(source.Path), Early);
        var result = await _manager.TryReuseAsync(target, target.Path, Full, false, default);
        Assert.Equal(publish, result.Outcome == SubtitleManager.GenerationOutcome.Succeeded);
        Assert.Equal(publish, File.Exists(Full.Target(target.Path)));
        Assert.Equal(publish ? null : Early, result.Partial);
    }

    [Fact]
    public async Task CanaryCanFinishBeforeTheEndOfTheFilm()
    {
        var (source, target) = Pair();
        var canary = Full with { Type = "translated", Language = "fr" };
        File.WriteAllText(canary.Target(source.Path), Early);
        Assert.Equal(SubtitleManager.GenerationOutcome.Succeeded,
            (await _manager.TryReuseAsync(target, target.Path, canary, false, default)).Outcome);
        Assert.Equal(Early, File.ReadAllText(canary.Target(target.Path)));
    }

    [Fact]
    public async Task InvalidUtf8IsNotPublished()
    {
        var (source, target) = Pair();
        File.WriteAllBytes(Full.Target(source.Path), [..System.Text.Encoding.UTF8.GetBytes(Late), 0xff]);
        await _manager.TryReuseAsync(target, target.Path, Full, false, default);
        Assert.False(File.Exists(Full.Target(target.Path)));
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
        Assert.False(translation.Usable(WhisperProvider.ParseLastSrtTimestamp(Early), TimeSpan.FromSeconds(20).Ticks));
    }

    [Fact]
    public async Task ReuseLegacyFromMetadataIntoOwnMetadata()
    {
        var (source, target) = Pair();
        var old = Path.Combine(source.GetInternalMetadataPath(), "Film.1080p.en.generated.srt");
        File.WriteAllText(old, Late);
        _library.Setup(l => l.GetLibraryOptions(target)).Returns(new MediaBrowser.Model.Configuration.LibraryOptions { SaveSubtitlesWithMedia = false });
        Assert.Equal(SubtitleManager.GenerationOutcome.Succeeded,
            (await _manager.TryReuseAsync(target, target.Path, Full, false, default)).Outcome);
        var output = Path.Combine(target.GetInternalMetadataPath(), "Film.720p.en.WhisperSubs.srt");
        Assert.Equal(Late, File.ReadAllText(output));
        Assert.Equal(Late, File.ReadAllText(old));
        Assert.False(File.Exists(Full.Target(target.Path)));
        File.WriteAllText(output, "edited");
        Assert.Null((await _manager.TryReuseAsync(target, target.Path, Full, false, default)).Outcome);
        Assert.Equal("edited", File.ReadAllText(output));
    }

    [Fact]
    public async Task RejectMissingMediaMismatchedRuntimeAndAbsentSourceBeforeReadingStreams()
    {
        var (source, target) = Pair();
        Assert.Null((await _manager.TryReuseAsync(target, target.Path, Full, false, default)).Outcome);
        File.WriteAllText(Full.Target(source.Path), Late);
        source.RunTimeTicks += TimeSpan.TicksPerMinute;
        Assert.Null((await _manager.TryReuseAsync(target, target.Path, Full, false, default)).Outcome);
        source.RunTimeTicks = Duration;
        File.Delete(source.Path);
        Assert.Null((await _manager.TryReuseAsync(target, target.Path, Full, false, default)).Outcome);
        Assert.Equal(0, source.Reads);
        Assert.Equal(0, target.Reads);
    }

    [Fact]
    public async Task ANoForeignMarkerStaysWithItsOwnVersion()
    {
        var (source, target) = Pair();
        var forced = Full with { Type = "forced" };
        File.WriteAllText(Path.ChangeExtension(source.Path, ".en.forced.noforeignlang"), "");
        Assert.Null((await _manager.TryReuseAsync(target, target.Path, forced, false, default)).Outcome);
        var ownMarker = Path.ChangeExtension(target.Path, ".en.forced.noforeignlang");
        Assert.False(File.Exists(ownMarker));
        File.WriteAllText(ownMarker, "");
        File.WriteAllText(forced.Target(source.Path), Early);
        Assert.Equal(SubtitleManager.GenerationOutcome.Skipped,
            (await _manager.TryReuseAsync(target, target.Path, forced, false, default)).Outcome);
        Assert.False(File.Exists(forced.Target(target.Path)));
    }
}
