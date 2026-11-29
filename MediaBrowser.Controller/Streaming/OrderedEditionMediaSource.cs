using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace MediaBrowser.Controller.Streaming;

/// <summary>
/// Creates the virtual <see cref="MediaSourceInfo"/> that represents the ordered-chapters edition of an item.
/// </summary>
public static class OrderedEditionMediaSource
{
    /// <summary>
    /// Gets the display name of the ordered edition source.
    /// </summary>
    public const string SourceName = "Ordered chapters edition";

    /// <summary>
    /// Gets the playable (non-missing) duration of the timeline in ticks.
    /// </summary>
    /// <param name="timeline">The timeline.</param>
    /// <returns>The virtual duration.</returns>
    public static long GetVirtualDurationTicks(OrderedChapterTimelineResult timeline)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        return timeline.Parts
            .Where(p => !p.IsMissing && p.SourceEndTicks > p.SourceStartTicks)
            .Sum(p => p.SourceEndTicks - p.SourceStartTicks);
    }

    /// <summary>
    /// Gets a value indicating whether the timeline differs from plain playback of the item's own file.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="timeline">The timeline.</param>
    /// <returns>True when a virtual source is needed.</returns>
    public static bool IsNeeded(Guid itemId, OrderedChapterTimelineResult? timeline)
    {
        if (timeline is null)
        {
            return false;
        }

        var playable = timeline.Parts.Where(p => !p.IsMissing && p.SourceEndTicks > p.SourceStartTicks).ToList();
        return playable.Count > 1 || playable.Any(p => !p.ItemId.Equals(itemId));
    }

    /// <summary>
    /// Gets the deterministic id of an ordered edition source of an item. It is a valid GUID (N format) like other source ids.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="editionUid">The Matroska EditionUID of the edition.</param>
    /// <returns>The source id.</returns>
    public static string GetSourceId(Guid itemId, ulong editionUid)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"ordered-edition|{itemId:N}|{editionUid}");
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(key));
        return new Guid(hash).ToString("N");
    }

    /// <summary>
    /// Finds the timeline an ordered edition source id belongs to.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="timelines">The item's timelines.</param>
    /// <param name="sourceId">The media source id being played.</param>
    /// <returns>The matching timeline, or null when the id is not an ordered edition of the item.</returns>
    public static OrderedChapterTimelineResult? FindTimeline(
        Guid itemId,
        IReadOnlyList<OrderedChapterTimelineResult>? timelines,
        string? sourceId)
    {
        if (timelines is null || string.IsNullOrEmpty(sourceId))
        {
            return null;
        }

        return timelines.FirstOrDefault(t => string.Equals(GetSourceId(itemId, t.EditionUid), sourceId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Creates the ordered-edition source from the item's physical source, or returns null when none is needed.
    /// The runtime is the virtual duration, streams are those of the main file (text subtitles only), and direct
    /// play/stream are disabled so clients are served through the transcoder.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="timeline">The persisted timeline of one edition, if any.</param>
    /// <param name="physical">The physical file's source.</param>
    /// <param name="name">The display name, or null for the default name.</param>
    /// <returns>The virtual source or null.</returns>
    public static MediaSourceInfo? TryCreate(Guid itemId, OrderedChapterTimelineResult? timeline, MediaSourceInfo physical, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(physical);

        if (!IsNeeded(itemId, timeline) || physical.Protocol != MediaProtocol.File)
        {
            return null;
        }

        var source = JsonSerializer.Deserialize<MediaSourceInfo>(JsonSerializer.Serialize(physical))!;
        source.Id = GetSourceId(itemId, timeline!.EditionUid);
        source.Name = name ?? SourceName;
        source.RunTimeTicks = GetVirtualDurationTicks(timeline!);
        source.IsOrderedEdition = true;
        source.SupportsDirectPlay = false;
        source.SupportsDirectStream = false;
        source.SupportsTranscoding = true;

        // Text subtitles are stitched across the parts when requested (see OrderedChapterSubtitleMatcher); graphical
        // ones cannot be, and burning them in is not supported either. The attachments (fonts) are the main file's.
        source.MediaStreams = source.MediaStreams
            .Where(s => s.Type != MediaStreamType.Subtitle || s.IsTextSubtitleStream)
            .ToList();
        if (source.DefaultSubtitleStreamIndex is { } defaultSubtitle
            && !source.MediaStreams.Any(s => s.Type == MediaStreamType.Subtitle && s.Index == defaultSubtitle))
        {
            source.DefaultSubtitleStreamIndex = null;
        }

        return source;
    }
}
