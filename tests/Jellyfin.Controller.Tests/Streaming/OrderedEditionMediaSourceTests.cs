using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Xunit;

namespace Jellyfin.Controller.Tests.Streaming;

/// <summary>
/// Tests for <see cref="OrderedEditionMediaSource"/>.
/// </summary>
public class OrderedEditionMediaSourceTests
{
    private static readonly Guid MainId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OpId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static OrderedChapterTimelineResult Timeline(bool missingOp = false) => new(
        new[]
        {
            new OrderedTimelinePart(OpId, "/lib/OP.mkv", 0L, missingOp ? 0L : 50_000_000L, missingOp),
            new OrderedTimelinePart(MainId, "/lib/ep01.mkv", 33_000_000L, 177_000_000L, false)
        },
        missingOp ? 50_000_000L : 0L,
        MainId,
        "/lib/ep01.mkv");

    private static MediaSourceInfo Physical() => new()
    {
        Id = MainId.ToString("N"),
        Name = "ep01",
        Path = "/lib/ep01.mkv",
        Protocol = MediaProtocol.File,
        Container = "mkv",
        RunTimeTicks = 200_000_000L,
        SupportsDirectPlay = true,
        SupportsDirectStream = true,
        MediaStreams = new List<MediaStream>
        {
            new() { Type = MediaStreamType.Video, Index = 0, Codec = "h264" },
            new() { Type = MediaStreamType.Audio, Index = 1, Codec = "aac" },
            new() { Type = MediaStreamType.Subtitle, Index = 2, Codec = "srt" },
            new() { Type = MediaStreamType.Subtitle, Index = 3, Codec = "hdmv_pgs_subtitle" }
        },
        DefaultSubtitleStreamIndex = 3,
        MediaAttachments = [new MediaAttachment { Index = 4, FileName = "font.ttf" }]
    };

    [Fact]
    public void TryCreate_BuildsVirtualSource_WithVirtualRuntimeAndNoDirectPlay()
    {
        var source = OrderedEditionMediaSource.TryCreate(MainId, Timeline(), Physical());

        Assert.NotNull(source);
        Assert.True(source!.IsOrderedEdition);
        Assert.Equal(194_000_000L, source.RunTimeTicks); // 5.0 s + 14.4 s
        Assert.False(source.SupportsDirectPlay);
        Assert.False(source.SupportsDirectStream);
        Assert.True(source.SupportsTranscoding);
        Assert.Equal(OrderedEditionMediaSource.GetSourceId(MainId, 0), source.Id);
        Assert.NotEqual(MainId.ToString("N"), source.Id);
        Assert.True(Guid.TryParseExact(source.Id, "N", out _), "source id must stay a GUID");
        Assert.Equal(3, source.MediaStreams.Count);
    }

    [Fact]
    public void SourceIds_DifferPerEdition_AndFindTimelineMapsThemBack()
    {
        var first = Timeline() with { EditionUid = 11 };
        var second = Timeline() with { EditionUid = 22 };
        var timelines = new[] { first, second };

        var firstSource = OrderedEditionMediaSource.TryCreate(MainId, first, Physical(), "A");
        var secondSource = OrderedEditionMediaSource.TryCreate(MainId, second, Physical(), "B");

        Assert.NotEqual(firstSource!.Id, secondSource!.Id);
        Assert.Equal("A", firstSource.Name);
        Assert.Same(second, OrderedEditionMediaSource.FindTimeline(MainId, timelines, secondSource.Id));
        Assert.Same(first, OrderedEditionMediaSource.FindTimeline(MainId, timelines, firstSource.Id.ToUpperInvariant()));
        Assert.Null(OrderedEditionMediaSource.FindTimeline(MainId, timelines, MainId.ToString("N")));
        Assert.Null(OrderedEditionMediaSource.FindTimeline(MainId, null, firstSource.Id));
    }

    [Fact]
    public void TryCreate_KeepsTextSubtitlesAndFonts_AndDropsGraphicalOnes()
    {
        var source = OrderedEditionMediaSource.TryCreate(MainId, Timeline(), Physical());

        var subtitle = Assert.Single(source!.MediaStreams, s => s.Type == MediaStreamType.Subtitle);
        Assert.Equal(2, subtitle.Index);
        Assert.Equal("font.ttf", Assert.Single(source.MediaAttachments).FileName);

        // The physical file's default was the graphical track, which the edition does not offer.
        Assert.Null(source.DefaultSubtitleStreamIndex);
    }

    [Fact]
    public void TryCreate_DoesNotChangeThePhysicalSource()
    {
        var physical = Physical();

        OrderedEditionMediaSource.TryCreate(MainId, Timeline(), physical);

        Assert.False(physical.IsOrderedEdition);
        Assert.True(physical.SupportsDirectPlay);
        Assert.Equal(200_000_000L, physical.RunTimeTicks);
        Assert.Equal(4, physical.MediaStreams.Count);
    }

    [Fact]
    public void TryCreate_MissingPartShrinksRuntime()
    {
        var timeline = new OrderedChapterTimelineResult(
            Timeline(missingOp: true).Parts.Append(new OrderedTimelinePart(OpId, "/lib/ED.mkv", 0L, 49_600_000L, false)).ToArray(),
            50_000_000L,
            MainId,
            "/lib/ep01.mkv");

        var source = OrderedEditionMediaSource.TryCreate(MainId, timeline, Physical());

        Assert.Equal(144_000_000L + 49_600_000L, source!.RunTimeTicks);
    }

    [Fact]
    public void TryCreate_ReturnsNull_WhenTimelineIsPlainPlaybackOfTheOwnFile()
    {
        Assert.Null(OrderedEditionMediaSource.TryCreate(MainId, null, Physical()));

        var single = new OrderedChapterTimelineResult(
            new[] { new OrderedTimelinePart(MainId, "/lib/ep01.mkv", 0L, 100_000_000L, false) },
            0,
            MainId,
            "/lib/ep01.mkv");
        Assert.Null(OrderedEditionMediaSource.TryCreate(MainId, single, Physical()));
    }

    [Fact]
    public void Timeline_RoundTripsThroughJson_AsStoredInTheDatabase()
    {
        var timeline = Timeline();

        var restored = JsonSerializer.Deserialize<OrderedChapterTimelineResult>(JsonSerializer.Serialize(timeline));

        Assert.NotNull(restored);
        Assert.Equal(timeline.Parts, restored!.Parts);
        Assert.Equal(timeline.MissingTicks, restored.MissingTicks);
        Assert.Equal(timeline.LayoutItemId, restored.LayoutItemId);
        Assert.Equal(timeline.LayoutPath, restored.LayoutPath);
    }
}
