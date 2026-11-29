using System;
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
    /// Gets the deterministic id of the ordered edition source of an item. It is a valid GUID (N format) like other source ids.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <returns>The source id.</returns>
    public static string GetSourceId(Guid itemId)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes("ordered-edition|" + itemId.ToString("N")));
        return new Guid(hash).ToString("N");
    }

    /// <summary>
    /// Creates the ordered-edition source from the item's physical source, or returns null when none is needed.
    /// The runtime is the virtual duration, streams are those of the layout (main) file without subtitles
    /// (not supported in v1), and direct play/stream are disabled so clients are served through the transcoder.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="timeline">The persisted timeline, if any.</param>
    /// <param name="physical">The physical file's source.</param>
    /// <returns>The virtual source or null.</returns>
    public static MediaSourceInfo? TryCreate(Guid itemId, OrderedChapterTimelineResult? timeline, MediaSourceInfo physical)
    {
        ArgumentNullException.ThrowIfNull(physical);

        if (!IsNeeded(itemId, timeline) || physical.Protocol != MediaProtocol.File)
        {
            return null;
        }

        var source = JsonSerializer.Deserialize<MediaSourceInfo>(JsonSerializer.Serialize(physical))!;
        source.Id = GetSourceId(itemId);
        source.Name = SourceName;
        source.RunTimeTicks = GetVirtualDurationTicks(timeline!);
        source.IsOrderedEdition = true;
        source.SupportsDirectPlay = false;
        source.SupportsDirectStream = false;
        source.SupportsTranscoding = true;
        source.MediaStreams = source.MediaStreams.Where(s => s.Type != MediaStreamType.Subtitle).ToList();
        source.MediaAttachments = Array.Empty<MediaAttachment>();
        source.DefaultSubtitleStreamIndex = null;
        return source;
    }
}
