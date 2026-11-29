using MediaBrowser.Controller.MediaEncoding;
using Xunit;

namespace Jellyfin.MediaEncoding.Hls.Tests.OrderedChapters;

/// <summary>
/// Tests for <see cref="OrderedChapterLayout"/>.
/// </summary>
public class OrderedChapterLayoutTests
{
    [Theory]
    [InlineData(24.0, "24")]
    [InlineData(23.976, "24000/1001")]
    [InlineData(29.97, "30000/1001")]
    [InlineData(59.94, "60000/1001")]
    [InlineData(25.0, "25")]
    [InlineData(12.5, "12.5")]
    public void FormatFrameRate_UsesExactRationalsForNtsc(double fps, string expected)
    {
        Assert.Equal(expected, OrderedChapterLayout.FormatFrameRate(fps));
    }

    [Fact]
    public void BuildFilters_AdaptsEveryInputToTheLayoutStreams()
    {
        var layout = new OrderedChapterLayout(1920, 1080, 23.976, "yuv420p", 48000, "5.1(side)");

        Assert.Equal(
            "scale=1920:1080:force_original_aspect_ratio=decrease,pad=1920:1080:(ow-iw)/2:(oh-ih)/2,setsar=1,fps=24000/1001,format=yuv420p",
            layout.BuildVideoFilters());
        Assert.Equal("aformat=sample_rates=48000:channel_layouts=5.1(side)", layout.BuildAudioFilters());
    }

    [Fact]
    public void BuildFilters_WithUnknownProperties_ReturnsEmpty()
    {
        var layout = new OrderedChapterLayout(null, null, null, null, null, null);

        Assert.Equal(string.Empty, layout.BuildVideoFilters());
        Assert.Equal(string.Empty, layout.BuildAudioFilters());
    }

    [Fact]
    public void TryCreatePlan_WithLayout_NormalisesBeforeConcat()
    {
        var a = System.Guid.NewGuid();
        var b = System.Guid.NewGuid();
        var timeline = new MediaBrowser.Controller.Streaming.OrderedChapterTimelineResult(
            new[]
            {
                new MediaBrowser.Controller.Streaming.OrderedTimelinePart(a, "/a.mkv", 0L, 50_000_000L, false),
                new MediaBrowser.Controller.Streaming.OrderedTimelinePart(b, "/b.mkv", 0L, 50_000_000L, false)
            },
            0,
            a,
            "/a.mkv");

        var plan = OrderedChapterTranscodePlanner.TryCreatePlan(
            a,
            timeline,
            0L,
            0,
            0,
            new OrderedChapterLayout(320, 240, 24.0, "yuv420p", 44100, "mono"));

        Assert.NotNull(plan);
        var graph = plan!.FilterComplexGraph!;
        Assert.Contains("[0:v:0]scale=320:240", graph, System.StringComparison.Ordinal);
        Assert.Contains("[1:a:0]aformat=sample_rates=44100:channel_layouts=mono[a1];", graph, System.StringComparison.Ordinal);
        Assert.Contains("[v0][a0][v1][a1]concat=n=2:v=1:a=1[ocvc][ocac]", graph, System.StringComparison.Ordinal);
    }
}
