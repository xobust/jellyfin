using System;
using System.Globalization;
using System.Text.RegularExpressions;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using IConfigurationManager = MediaBrowser.Common.Configuration.IConfigurationManager;

namespace Jellyfin.MediaEncoding.Hls.Tests.OrderedChapters;

/// <summary>
/// Drives the production <see cref="EncodingHelper.GetInputArgument"/> and <see cref="EncodingHelper.GetMapArgs"/>
/// for an ordered-chapter job and validates that the resulting ffmpeg command line is self-consistent.
/// Timeline: OP 0-5s (OP.mkv), body 3.3-17.7s (ep01.mkv), ED 0-4.96s (ED.mkv); virtual duration 24.36s.
/// </summary>
public class OrderedChapterCommandLineTests
{
    private static readonly Guid MainId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OpId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid EdId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static OrderedChapterTimelineResult Timeline() => new(
        new[]
        {
            new OrderedTimelinePart(OpId, "/lib/OP.mkv", 0L, 50_000_000L, false),
            new OrderedTimelinePart(MainId, "/lib/ep01.mkv", 33_000_000L, 177_000_000L, false),
            new OrderedTimelinePart(EdId, "/lib/ED.mkv", 0L, 49_600_000L, false)
        },
        0,
        MainId,
        "/lib/ep01.mkv");

    private static (string Input, string Map) Build(long startTicks)
    {
        var (input, map, _, _) = BuildFull(startTicks);
        return (input, map);
    }

    private static (string Input, string Map, EncodingHelper Helper, EncodingJobInfo State) BuildFull(long startTicks)
    {
        var encoder = new Mock<IMediaEncoder>();
        encoder.Setup(e => e.GetTimeParameter(It.IsAny<long>()))
            .Returns((long t) => TimeSpan.FromTicks(t).TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture));
        encoder.Setup(e => e.GetInputPathArgument(It.IsAny<string>(), It.IsAny<MediaSourceInfo>()))
            .Returns((string p, MediaSourceInfo _) => "file:\"" + p + "\"");
        encoder.Setup(e => e.GetInputPathArgument(It.IsAny<EncodingJobInfo>()))
            .Returns("file:\"/lib/ep01.mkv\"");

        var timelineBuilder = new Mock<IOrderedChapterTimelineBuilder>();
        timelineBuilder
            .Setup(b => b.BuildAll(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<ILogger>()))
            .Returns([Timeline()]);

        var helper = new EncodingHelper(
            Mock.Of<IApplicationPaths>(),
            encoder.Object,
            Mock.Of<ISubtitleEncoder>(),
            new ConfigurationBuilder().Build(),
            Mock.Of<IConfigurationManager>(),
            Mock.Of<IPathManager>(),
            timelineBuilder.Object,
            NullLogger<EncodingHelper>.Instance);

        var video = new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = "h264" };
        var audio = new MediaStream { Type = MediaStreamType.Audio, Index = 1, Codec = "aac" };
        var source = new MediaSourceInfo
        {
            VideoType = VideoType.VideoFile,
            Path = "/lib/ep01.mkv",
            MediaStreams = new[] { video, audio }
        };

        var state = new EncodingJobInfo(TranscodingJobType.Hls)
        {
            HasOrderedChapters = true,
            IsInputVideo = true,
            InputContainer = "mkv",
            InputProtocol = MediaProtocol.File,
            MediaSource = source,
            VideoStream = video,
            AudioStream = audio,
            BaseRequest = new BaseEncodingJobOptions { StartTimeTicks = startTicks },
            LibraryItemId = MainId,
            LibraryItemPath = "/lib/ep01.mkv",
            OutputVideoCodec = "h264",
            SubtitleDeliveryMethod = SubtitleDeliveryMethod.Drop
        };

        // Same order as DynamicHlsController: map args first, then the input modifier and input args.
        var map = helper.GetMapArgs(state);
        var input = helper.GetInputArgument(state, new EncodingOptions(), "ts");
        return (input, map, helper, state);
    }

    [Fact]
    public void Finalize_FoldsVfAfIntoGraph_AndDropsCopyts()
    {
        var (input, map, helper, state) = BuildFull(100_000_000L);
        var cmd = helper.FinalizeOrderedChapterCommandLine(
            state,
            input + " " + map + " -c:v libx264 -vf \"scale=160:-2,format=yuv420p\" -c:a aac -af \"aresample=async=1\" -copyts -avoid_negative_ts disabled -f hls");

        Assert.DoesNotContain(" -vf ", cmd, StringComparison.Ordinal);
        Assert.DoesNotContain(" -af ", cmd, StringComparison.Ordinal);
        Assert.DoesNotContain("-copyts", cmd, StringComparison.Ordinal);
        Assert.Contains("[ocvc]scale=160:-2,format=yuv420p[ocv]", cmd, StringComparison.Ordinal);
        Assert.Contains("[ocac]aresample=async=1[oca]", cmd, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(30_000_000L)] // inside part 1
    [InlineData(100_000_000L)] // inside part 2 (body)
    [InlineData(230_000_000L)] // inside ED
    public void CommandLine_IsSelfConsistent(long startTicks)
    {
        var (input, map) = Build(startTicks);
        var cmd = input + " " + map;

        var inputCount = Regex.Count(input, @"(?<![\w-])-i ");
        Assert.True(inputCount >= 1, cmd);

        // Every non-layout input must carry its own -ss/-to (ffmpeg input options bind to the next -i).
        Assert.Matches(@"(-ss [\d.]+ -to [\d.]+ -i ){1,}", input);

        // The filter graph must be built from every trimmed input and cover BOTH video and audio.
        var graph = Regex.Match(input, "-filter_complex \"([^\"]+)\"");
        Assert.True(graph.Success, "no -filter_complex in: " + cmd);
        Assert.Contains("a=1", graph.Groups[1].Value, StringComparison.Ordinal);
        Assert.Contains("v=1", graph.Groups[1].Value, StringComparison.Ordinal);

        // Maps must reference filter output labels, not raw input streams (raw 0:N is only the first part).
        Assert.DoesNotMatch(@"-map 0:\d+", map);
        Assert.Contains("-map [", map, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Count(map, @"-map \["));

        // -output_ts_offset is an OUTPUT option: it must not appear before an -i, and must equal
        // the requested virtual start so HLS segment timestamps line up with -start_number.
        Assert.DoesNotMatch(@"-output_ts_offset [\d.]+ -i ", input);
        if (startTicks > 0)
        {
            Assert.Contains(
                "-output_ts_offset " + TimeSpan.FromTicks(startTicks).TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture),
                input + " " + map,
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void CommandLine_SeekInsidePart2_SkipsPart1AndSeeksIntoBody()
    {
        // T = 10s virtual: OP is 5s, so 5s into body => source 3.3 + 5 = 8.3s.
        var (input, _) = Build(100_000_000L);

        Assert.DoesNotContain("OP.mkv", input, StringComparison.Ordinal);
        Assert.Contains("-ss 8.3 -to 17.7 -i file:\"/lib/ep01.mkv\"", input, StringComparison.Ordinal);
        Assert.Contains("-ss 0 -to 4.96 -i file:\"/lib/ED.mkv\"", input, StringComparison.Ordinal);
    }
}
