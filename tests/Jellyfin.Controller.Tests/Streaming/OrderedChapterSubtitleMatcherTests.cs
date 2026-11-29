using System.Collections.Generic;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Controller.Tests.Streaming;

public class OrderedChapterSubtitleMatcherTests
{
    private static MediaStream Sub(int index, string? language, string codec = "srt", bool forced = false, bool isDefault = false, string? title = null)
        => new() { Type = MediaStreamType.Subtitle, Index = index, Language = language, Codec = codec, IsForced = forced, IsDefault = isDefault, Title = title };

    [Fact]
    public void FindMatch_PicksTheSameLanguage()
    {
        var wanted = Sub(3, "eng");

        var match = OrderedChapterSubtitleMatcher.FindMatch(wanted, [Sub(1, "jpn"), Sub(2, "ENG"), Sub(4, "eng")]);

        Assert.Equal(2, match!.Index);
    }

    [Fact]
    public void FindMatch_ReturnsNull_WhenTheLinkedFileHasNoTrackInThatLanguage()
    {
        Assert.Null(OrderedChapterSubtitleMatcher.FindMatch(Sub(3, "eng"), [Sub(1, "jpn")]));
        Assert.Null(OrderedChapterSubtitleMatcher.FindMatch(Sub(3, "eng"), []));
    }

    [Fact]
    public void FindMatch_IgnoresGraphicalAndNonSubtitleStreams()
    {
        var candidates = new List<MediaStream>
        {
            Sub(1, "eng", codec: "hdmv_pgs_subtitle"),
            new() { Type = MediaStreamType.Audio, Index = 2, Language = "eng", Codec = "aac" },
            Sub(3, "eng", codec: "ass")
        };

        Assert.Equal(3, OrderedChapterSubtitleMatcher.FindMatch(Sub(9, "eng"), candidates)!.Index);
    }

    [Fact]
    public void FindMatch_PrefersMatchingForcedFlagThenTitleThenDefault()
    {
        var wanted = Sub(9, "eng", title: "Signs & Songs", forced: true);

        var byForced = OrderedChapterSubtitleMatcher.FindMatch(wanted, [Sub(1, "eng", isDefault: true), Sub(2, "eng", forced: true)]);
        var byTitle = OrderedChapterSubtitleMatcher.FindMatch(wanted, [Sub(1, "eng", forced: true), Sub(2, "eng", forced: true, title: "signs & songs")]);
        var byDefault = OrderedChapterSubtitleMatcher.FindMatch(Sub(9, "eng"), [Sub(1, "eng"), Sub(2, "eng", isDefault: true)]);

        Assert.Equal(2, byForced!.Index);
        Assert.Equal(2, byTitle!.Index);
        Assert.Equal(2, byDefault!.Index);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("und")]
    public void FindMatch_UnknownLanguageOnlyMatchesUnknownLanguage(string? language)
    {
        var match = OrderedChapterSubtitleMatcher.FindMatch(Sub(9, language), [Sub(1, "eng"), Sub(2, null)]);

        Assert.Equal(2, match!.Index);
    }
}
