using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using WhisperSubs.Controller;
using Xunit;

namespace WhisperSubs.Tests;

/// <summary>What the item page says about the jobs for a title.</summary>
public class JobHistoryTests
{
    private static readonly DateTime Now = new(2026, 12, 27, 16, 0, 0, DateTimeKind.Utc);

    private static Movie Film() => new() { Id = Guid.NewGuid(), Name = "Film" };

    private static SubtitleWorkItem Job(BaseItem item, string? target = null, int retries = 0)
        => new() { Item = item, Language = "auto", Target = target, RetryCount = retries };

    private static List<ItemJobs> Sum(JobHistory h, Guid id, params (SubtitleWorkItem, bool)[] live)
        => JobHistory.Summarize(id, live, h.Entries(), progress: 40, waitReason: "engine", Now);

    [Fact]
    public void ALiveJobCounts_InsteadOfTheLastResult()
    {
        var h = new JobHistory();
        var film = Film();
        h.Record("k", film, null, JobResult.Failed, "Disk full\nat Foo()", Now.AddMinutes(-5));

        var ended = Assert.Single(Sum(h, film.Id));
        Assert.Equal((1, 0, "Disk full", (DateTime?)Now.AddMinutes(-5)), (ended.Failed, ended.Waiting, ended.Reason, ended.EndedAt));

        var waiting = Assert.Single(Sum(h, film.Id, (Job(film, retries: 1), false)));
        Assert.Equal((0, 1, true, "engine"), (waiting.Failed, waiting.Waiting, waiting.Retrying, waiting.Reason));

        var running = Assert.Single(Sum(h, film.Id, (Job(film), true)));
        Assert.Equal((1, 40, null), (running.Running, running.Progress, running.Reason));
        Assert.Empty(Sum(h, Guid.NewGuid(), (Job(film), true)));
    }

    [Fact]
    public void AResult_IsReplacedByTheNextOne_AndForgottenAfterADay()
    {
        var h = new JobHistory();
        var film = Film();
        h.Record("k", film, null, JobResult.Made, null, Now.AddHours(-2));
        h.Record("k", film, null, JobResult.NothingNew, null, Now.AddHours(-1));
        // The same title asked for in a named language is another job, and older.
        h.Record("k2", film, null, JobResult.Failed, "x", Now.AddHours(-3));

        var row = Assert.Single(Sum(h, film.Id));
        Assert.Equal((0, 1, 0), (row.Made, row.NothingNew, row.Failed));
        Assert.Empty(JobHistory.Summarize(film.Id, Array.Empty<(SubtitleWorkItem, bool)>(), h.Entries(), 0, null, Now.AddHours(24)));
    }

    [Fact]
    public void AShowAndASeason_CountTheirEpisodes_OneRowPerTarget()
    {
        var h = new JobHistory();
        Guid show = Guid.NewGuid(), s1 = Guid.NewGuid(), s2 = Guid.NewGuid();
        Episode Ep(Guid season) => new() { Id = Guid.NewGuid(), Name = "E", SeriesId = show, SeasonId = season };
        Episode a = Ep(s1), b = Ep(s1), c = Ep(s2);
        h.Record("a", a, null, JobResult.Made, null, Now);
        h.Record("a-fr", a, "fr", JobResult.Failed, "no engine", Now);

        var live = new[] { (Job(b), true), (Job(c), false) };
        var all = Sum(h, show, live);
        Assert.Equal(new string?[] { null, "fr" }, all.Select(r => r.Target));
        Assert.Equal((1, 1, 1, 0), (all[0].Made, all[0].Running, all[0].Waiting, all[0].Failed));
        Assert.Equal(1, all[1].Failed);

        var season = Sum(h, s2, live);
        Assert.Equal((0, 0, 1), (season[0].Made, season[0].Running, Assert.Single(season).Waiting));
    }

    [Fact]
    public void TheListStaysBounded_AndLosesTheOldest()
    {
        var h = new JobHistory();
        var first = Film();
        h.Record("first", first, null, JobResult.Made, null, Now.AddHours(-1));
        Movie last = first;
        for (var i = 0; i < JobHistory.MaxEntries; i++) h.Record("k" + i, last = Film(), null, JobResult.Made, null, Now);
        Assert.Empty(Sum(h, first.Id));
        Assert.Single(Sum(h, last.Id));
    }

    [Fact]
    public void AReason_IsOneShortLine()
    {
        Assert.Null(JobHistory.Shorten(" "));
        Assert.Null(JobHistory.Shorten(null));
        Assert.Equal(300, JobHistory.Shorten(new string('x', 999))!.Length);
        Assert.Equal("FFmpeg failed with exit code 183. Error: film.mkv: Invalid data",
            JobHistory.Shorten("FFmpeg failed with exit code 183. Error: ffmpeg version 8.1.3 Copyright\n  built with gcc\nfilm.mkv: Invalid data\n"));
        Assert.Equal("disk", SubtitleQueueService.ReasonOf(new Exception("wrapped", new Exception("disk"))));
        Assert.Equal("plain", SubtitleQueueService.ReasonOf(new Exception("plain")));
    }

    [Fact]
    public void TheQueue_ReportsAJobFromTheQueueToItsEnd()
    {
        var q = new SubtitleQueueService { JobEnded = (_, _) => { } };
        var film = Film();
        var key = SubtitleQueueService.IdentityKey(film.Id, "auto");
        Assert.Empty(q.JobsFor(film.Id));

        q.Enqueue(film, "auto");
        Assert.Equal(1, Assert.Single(q.JobsFor(film.Id)).Waiting);
        Assert.False(q.IsRunning(key));

        Assert.True(q.TryDequeuePriority(out var job));
        q.ReportFileProgress(30);
        Assert.Equal((1, 30), (q.JobsFor(film.Id)[0].Running, q.JobsFor(film.Id)[0].Progress));
        Assert.True(q.IsRunning(key));

        Assert.True(q.RetryOrRelease(job!, maxRetries: 1, "boom"));
        Assert.True(q.JobsFor(film.Id)[0].Retrying);
        Assert.True(q.TryDequeuePriority(out job));
        Assert.False(q.RetryOrRelease(job!, maxRetries: 1, "boom"));
        Assert.Equal((1, "boom"), (q.JobsFor(film.Id)[0].Failed, q.JobsFor(film.Id)[0].Reason));

        q.Enqueue(film, "auto");
        Assert.True(q.TryDequeuePriority(out _));
        q.ReleaseInFlightAndPersist(key, JobResult.NothingNew);
        var last = Assert.Single(q.JobsFor(film.Id));
        Assert.Equal((0, 1), (last.Failed, last.NothingNew));
    }

    [Fact]
    public void Progress_IsNeverTheNumberOfAnotherJob()
    {
        var q = new SubtitleQueueService { JobEnded = (_, _) => { } };
        Movie a = Film(), b = Film(), c = Film();
        foreach (var film in new[] { a, b, c }) q.Enqueue(film, "auto");
        Assert.True(q.TryDequeuePriority(out _));
        Assert.True(q.TryDequeuePriority(out _));
        q.ReportFileProgress(100);
        q.ReleaseInFlightAndPersist(SubtitleQueueService.IdentityKey(a.Id, "auto"), JobResult.Made);
        Assert.Equal((1, 0), (q.JobsFor(b.Id)[0].Running, q.JobsFor(b.Id)[0].Progress));

        q.ReleaseInFlightAndPersist(SubtitleQueueService.IdentityKey(b.Id, "auto"), JobResult.Made);
        Assert.True(q.TryDequeuePriority(out _));
        Assert.Equal(0, q.JobsFor(c.Id)[0].Progress);
        q.ReportFileProgress(20);
        Assert.Equal(20, q.JobsFor(c.Id)[0].Progress);
    }

    [Fact]
    public void AJobThatWaitsForAnotherWorker_IsNotShownAsRunning()
    {
        var q = new SubtitleQueueService { JobEnded = (_, _) => { } };
        var film = Film();
        var key = SubtitleQueueService.IdentityKey(film.Id, "auto");
        q.Enqueue(film, "auto");
        Assert.True(q.TryDequeuePriority(out var job));
        job!.WaitReason = "no French worker";
        void Waits()
        {
            var row = Assert.Single(q.JobsFor(film.Id));
            Assert.Equal((0, 1, "no French worker"), (row.Running, row.Waiting, row.Reason));
            Assert.False(q.IsRunning(key));
        }
        Waits();
        q.RequeueWithoutRetry(job);
        Waits();
        Assert.True(q.TryDequeuePriority(out _));
        Assert.True(q.IsRunning(key));
        Assert.Null(Assert.Single(q.JobsFor(film.Id)).Reason);
    }
}
