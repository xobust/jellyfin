using System;
using System.Linq;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Server.Implementations.Item;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Streaming;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Server.Implementations.Tests.Item;

public class BaseItemRepositoryTests
{
    [Fact]
    public void DeserializeBaseItem_WithUnknownType_ReturnsNull()
    {
        // Arrange
        var entity = new BaseItemEntity
        {
            Id = Guid.NewGuid(),
            Type = "NonExistent.Plugin.CustomItemType"
        };

        // Act
        var result = BaseItemRepository.DeserializeBaseItem(entity, NullLogger.Instance, null, false);

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public void DeserializeBaseItem_WithUnknownType_LogsWarning()
    {
        // Arrange
        var entity = new BaseItemEntity
        {
            Id = Guid.NewGuid(),
            Type = "NonExistent.Plugin.CustomItemType"
        };
        var loggerMock = new Mock<ILogger>();

        // Act
        BaseItemRepository.DeserializeBaseItem(entity, loggerMock.Object, null, false);

        // Assert
        loggerMock.Verify(
            x => x.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, t) => v.ToString()!.Contains("unknown type", StringComparison.OrdinalIgnoreCase)),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public void DeserializeBaseItem_WithKnownType_ReturnsItem()
    {
        // Arrange
        var entity = new BaseItemEntity
        {
            Id = Guid.NewGuid(),
            Type = "MediaBrowser.Controller.Entities.Movies.Movie"
        };

        // Act
        var result = BaseItemRepository.DeserializeBaseItem(entity, NullLogger.Instance, null, false);

        // Assert
        Assert.NotNull(result);
    }

    [Fact]
    public void Map_EntityToBaseItem_SetsMatroskaFields()
    {
        var entity = new BaseItemEntity
        {
            Id = Guid.NewGuid(),
            Type = "MediaBrowser.Controller.Entities.Movies.Movie",
            HasOrderedChapters = true,
            SegmentUuid = "0102030405060708090a0b0c0d0e0f10"
        };

        var movie = new Movie { Id = entity.Id };
        BaseItemRepository.Map(entity, movie, null, NullLogger.Instance);

        Assert.True(movie.HasOrderedChapters);
        Assert.Equal("0102030405060708090a0b0c0d0e0f10", movie.SegmentUuid);
    }

    [Fact]
    public void Map_OrderedTimeline_RoundTripsThroughEntityJson()
    {
        var mainId = Guid.NewGuid();
        var timeline = new OrderedChapterTimelineResult(
            new[]
            {
                new OrderedTimelinePart(Guid.NewGuid(), "/lib/OP.mkv", 0L, 50_000_000L, false),
                new OrderedTimelinePart(mainId, "/lib/ep01.mkv", 33_000_000L, 177_000_000L, false)
            },
            0,
            mainId,
            "/lib/ep01.mkv");
        var entity = new BaseItemEntity
        {
            Id = mainId,
            Type = "MediaBrowser.Controller.Entities.Movies.Movie",
            HasOrderedChapters = true,
            OrderedTimelineJson = JsonSerializer.Serialize(new[] { timeline, timeline with { EditionUid = 7 } })
        };

        var movie = new Movie { Id = mainId };
        BaseItemRepository.Map(entity, movie, null, NullLogger.Instance);

        Assert.NotNull(movie.OrderedChapterTimelines);
        Assert.Equal(new ulong[] { 0, 7 }, movie.OrderedChapterTimelines!.Select(t => t.EditionUid).ToArray());
        Assert.Equal(timeline.Parts, movie.OrderedChapterTimelines[0].Parts);

        // The single object written before items could have several editions still loads.
        entity.OrderedTimelineJson = JsonSerializer.Serialize(timeline);
        var legacy = new Movie { Id = mainId };
        BaseItemRepository.Map(entity, legacy, null, NullLogger.Instance);
        Assert.Equal(timeline.Parts, Assert.Single(legacy.OrderedChapterTimelines!).Parts);

        // A corrupt stored value must not break item loading.
        entity.OrderedTimelineJson = "{not json";
        var other = new Movie { Id = mainId };
        BaseItemRepository.Map(entity, other, null, NullLogger.Instance);
        Assert.Null(other.OrderedChapterTimelines);
    }
}
