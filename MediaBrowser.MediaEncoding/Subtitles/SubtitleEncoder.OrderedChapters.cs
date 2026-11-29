using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using Nikse.SubtitleEdit.Core.Common;

namespace MediaBrowser.MediaEncoding.Subtitles;

/// <summary>
/// Subtitles of Matroska ordered-chapter editions, which are stitched from the parts of several files.
/// </summary>
public sealed partial class SubtitleEncoder
{
    /// <summary>
    /// Places the cues of every part on the virtual timeline of an ordered edition. A cue is cut to the slice of its
    /// part, then moved by the slice's virtual offset (the summed length of the parts before it).
    /// </summary>
    /// <param name="parts">The playable parts in order, each with the parsed track of its file, or null when it has none.</param>
    /// <returns>The merged track.</returns>
    internal static Subtitle MergeOrderedParts(IReadOnlyList<(OrderedTimelinePart Part, Subtitle? Track)> parts)
    {
        var merged = new Subtitle();
        long virtualOffset = 0;

        foreach (var (part, track) in parts)
        {
            if (track is not null)
            {
                // Styles of the first track that has any (the main file's, when it is among the parts) apply to all cues.
                if (string.IsNullOrEmpty(merged.Header) && !string.IsNullOrEmpty(track.Header))
                {
                    merged.Header = track.Header;
                }

                foreach (var cue in track.Paragraphs)
                {
                    var start = cue.StartTime.TimeSpan.Ticks;
                    var end = cue.EndTime.TimeSpan.Ticks;
                    if (end <= part.SourceStartTicks || start >= part.SourceEndTicks)
                    {
                        continue;
                    }

                    var moved = new Paragraph(cue)
                    {
                        StartTime = new TimeCode(TimeSpan.FromTicks(virtualOffset + Math.Max(start, part.SourceStartTicks) - part.SourceStartTicks)),
                        EndTime = new TimeCode(TimeSpan.FromTicks(virtualOffset + Math.Min(end, part.SourceEndTicks) - part.SourceStartTicks))
                    };
                    merged.Paragraphs.Add(moved);
                }
            }

            virtualOffset += part.SourceEndTicks - part.SourceStartTicks;
        }

        merged.Renumber();
        return merged;
    }

    private async Task<Stream> GetOrderedEditionSubtitles(
        BaseItem item,
        OrderedChapterTimelineResult timeline,
        MediaStream subtitleStream,
        string outputFormat,
        long startTimeTicks,
        long endTimeTicks,
        bool preserveOriginalTimestamps,
        CancellationToken cancellationToken)
    {
        var parts = new List<(OrderedTimelinePart Part, Subtitle? Track)>();
        foreach (var part in timeline.Parts.Where(p => !p.IsMissing && p.SourceEndTicks > p.SourceStartTicks))
        {
            parts.Add((part, await LoadPartTrack(item, part, subtitleStream, cancellationToken).ConfigureAwait(false)));
        }

        var merged = MergeOrderedParts(parts);
        FilterEvents(merged, startTimeTicks, endTimeTicks, preserveOriginalTimestamps);

        var bytes = Encoding.UTF8.GetBytes(GetWriter(outputFormat).ToText(merged, "untitled"));
        return new MemoryStream(bytes, 0, bytes.Length, false, true);
    }

    private async Task<Subtitle?> LoadPartTrack(
        BaseItem mainItem,
        OrderedTimelinePart part,
        MediaStream wanted,
        CancellationToken cancellationToken)
    {
        var partItem = part.ItemId.Equals(mainItem.Id) ? mainItem : _libraryManager.GetItemById(part.ItemId);
        if (partItem is null)
        {
            return null;
        }

        // The file's own source, not one of its virtual editions: the extraction cache is keyed by the source id.
        var sources = _mediaSourceManager.GetStaticMediaSources(partItem, false);
        var source = sources.FirstOrDefault(s => !s.IsOrderedEdition && string.Equals(s.Id, partItem.Id.ToString("N"), StringComparison.OrdinalIgnoreCase))
            ?? sources.FirstOrDefault(s => !s.IsOrderedEdition);
        if (source is null)
        {
            return null;
        }

        // The edition shows the main file's tracks, so its own parts use the very same stream.
        var stream = partItem.Id.Equals(mainItem.Id)
            ? source.MediaStreams.FirstOrDefault(s => s.Type == MediaStreamType.Subtitle && s.Index == wanted.Index)
            : OrderedChapterSubtitleMatcher.FindMatch(wanted, source.MediaStreams);
        if (stream is null)
        {
            return null;
        }

        try
        {
            var (data, info) = await GetSubtitleStream(source, stream, cancellationToken).ConfigureAwait(false);
            using (data)
            {
                return MediaStream.IsTextFormat(info.Format) ? _subtitleParser.Parse(data, info.Format) : null;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // One unreadable track must not take the others down; its part just has no cues.
            _logger.LogWarning(ex, "Could not read subtitle stream {Index} of {Path} for the ordered edition", stream.Index, partItem.Path);
            return null;
        }
    }
}
