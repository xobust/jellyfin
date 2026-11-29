using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using AutoFixture;
using AutoFixture.AutoMoq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.MediaEncoding.Subtitles;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nikse.SubtitleEdit.Core.Common;
using Xunit;

namespace Jellyfin.MediaEncoding.Subtitles.Tests;

public sealed class OrderedChapterSubtitleTests : IDisposable
{
    private static readonly Guid MainId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OpId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly string _directory = Directory.CreateTempSubdirectory("jellyfin-ordered-subs-").FullName;

    public void Dispose() => Directory.Delete(_directory, true);

    private static long Ticks(double seconds) => (long)(seconds * TimeSpan.TicksPerSecond);

    private static Subtitle Track(params (double Start, double End, string Text)[] cues)
    {
        var subtitle = new Subtitle();
        foreach (var (start, end, text) in cues)
        {
            subtitle.Paragraphs.Add(new Paragraph(text, start * 1000, end * 1000));
        }

        return subtitle;
    }

    [Fact]
    public void MergeOrderedParts_ClipsCuesToTheirSliceAndMovesThemToTheVirtualTimeline()
    {
        // Virtual timeline: OP 0-5 s, then the body slice 3.3-17.7 s of the main file at 5-19.4 s.
        var opPart = new OrderedTimelinePart(OpId, "/OP.mkv", 0, Ticks(5), false);
        var bodyPart = new OrderedTimelinePart(MainId, "/ep.mkv", Ticks(3.3), Ticks(17.7), false);
        var opTrack = Track((1, 2, "op line"), (4.5, 6, "runs past the part"));
        var bodyTrack = Track((1, 3, "before the slice"), (3, 4, "starts before the slice"), (10, 12, "body line"), (17, 19, "ends after the slice"), (18, 20, "after the slice"));

        var merged = SubtitleEncoder.MergeOrderedParts([(opPart, opTrack), (bodyPart, bodyTrack)]);

        var cues = merged.Paragraphs.Select(p => (p.Text, Start: p.StartTime.TotalSeconds, End: p.EndTime.TotalSeconds)).ToList();
        Assert.Equal(
            new[]
            {
                ("op line", 1.0, 2.0),
                ("runs past the part", 4.5, 5.0),
                ("starts before the slice", 5.0, 5.7),
                ("body line", 11.7, 13.7),
                ("ends after the slice", 18.7, 19.4)
            },
            cues.Select(c => (c.Text, Math.Round(c.Start, 3), Math.Round(c.End, 3))).ToArray());
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, merged.Paragraphs.Select(p => p.Number).ToArray());
    }

    [Fact]
    public void MergeOrderedParts_PartWithoutATrackStillTakesUpItsTime()
    {
        var first = new OrderedTimelinePart(OpId, "/OP.mkv", 0, Ticks(5), false);
        var second = new OrderedTimelinePart(MainId, "/ep.mkv", 0, Ticks(10), false);

        var merged = SubtitleEncoder.MergeOrderedParts([(first, null), (second, Track((1, 2, "late")))]);

        var cue = Assert.Single(merged.Paragraphs);
        Assert.Equal(6.0, cue.StartTime.TotalSeconds, 3);
    }

    [Fact]
    public void MergeOrderedParts_KeepsTheFirstStyleHeader()
    {
        var first = Track((0, 1, "a"));
        first.Header = "[Script Info]\nTitle: main";
        var second = Track((0, 1, "b"));
        second.Header = "[Script Info]\nTitle: other";
        var parts = new[]
        {
            (new OrderedTimelinePart(MainId, "/ep.mkv", 0, Ticks(2), false), (Subtitle?)first),
            (new OrderedTimelinePart(OpId, "/OP.mkv", 0, Ticks(2), false), second)
        };

        Assert.Equal("[Script Info]\nTitle: main", SubtitleEncoder.MergeOrderedParts(parts).Header);
    }

    [Fact]
    public async Task GetSubtitles_OfAnOrderedEdition_StitchesTheTracksOfEveryPart()
    {
        var mainSrt = WriteSrt("main.srt", "1\n00:00:10,000 --> 00:00:12,000\nbody line\n");
        var opSrt = WriteSrt("op.srt", "1\n00:00:01,000 --> 00:00:02,000\nop line\n");
        var timeline = new OrderedChapterTimelineResult(
            [
                new OrderedTimelinePart(OpId, "/OP.mkv", 0, Ticks(5), false),
                new OrderedTimelinePart(MainId, "/ep.mkv", Ticks(3.3), Ticks(17.7), false)
            ],
            0,
            MainId,
            "/ep.mkv",
            EditionUid: 7);
        var main = new Movie { Id = MainId, Path = "/ep.mkv", OrderedChapterTimelines = [timeline] };
        var op = new Movie { Id = OpId, Path = "/OP.mkv" };

        MediaSourceInfo Physical(BaseItem item, string srt, int index) => new()
        {
            Id = item.Id.ToString("N"),
            Path = item.Path,
            MediaStreams = [new MediaStream { Type = MediaStreamType.Subtitle, Index = index, Codec = "srt", Language = "eng", IsExternal = true, Path = srt }]
        };

        var mainSource = Physical(main, mainSrt, 2);
        var opSource = Physical(op, opSrt, 5);
        var virtualSource = OrderedEditionMediaSource.TryCreate(MainId, timeline, mainSource)!;
        virtualSource.MediaStreams = [mainSource.MediaStreams[0]];

        var fixture = new Fixture().Customize(new AutoMoqCustomization { ConfigureMembers = true });
        var sources = fixture.Freeze<Mock<IMediaSourceManager>>();
        sources.Setup(m => m.GetPlaybackMediaSources(main, null, true, false, It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync([virtualSource, mainSource]);
        sources.Setup(m => m.GetStaticMediaSources(main, false, null)).Returns([virtualSource, mainSource]);
        sources.Setup(m => m.GetStaticMediaSources(op, false, null)).Returns([opSource]);
        fixture.Freeze<Mock<ILibraryManager>>().Setup(l => l.GetItemById(OpId)).Returns(op);
        fixture.Inject<ISubtitleParser>(new SubtitleEditParser(NullLogger<SubtitleEditParser>.Instance));
        var encoder = fixture.Create<SubtitleEncoder>();

        using var stream = await ((MediaBrowser.Controller.MediaEncoding.ISubtitleEncoder)encoder)
            .GetSubtitles(main, virtualSource.Id, 2, "srt", 0, 0, false, System.Threading.CancellationToken.None);
        var text = (await new StreamReader(stream, Encoding.UTF8).ReadToEndAsync(TestContext.Current.CancellationToken)).Replace("\r\n", "\n", StringComparison.Ordinal);

        // The OP track comes in at its own time, the body cue at 5 s + (10 s - 3.3 s).
        Assert.Contains("00:00:01,000 --> 00:00:02,000\nop line", text, StringComparison.Ordinal);
        Assert.Contains("00:00:11,700 --> 00:00:13,700\nbody line", text, StringComparison.Ordinal);
    }

    private string WriteSrt(string name, string content)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, content);
        return path;
    }
}
