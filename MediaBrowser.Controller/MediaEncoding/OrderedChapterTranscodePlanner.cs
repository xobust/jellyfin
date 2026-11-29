using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using MediaBrowser.Controller.Streaming;

namespace MediaBrowser.Controller.MediaEncoding;

/// <summary>
/// Builds ffmpeg input plans from <see cref="OrderedChapterTimelineResult"/>.
/// </summary>
public static class OrderedChapterTranscodePlanner
{
    /// <summary>
    /// Label used for concat filter output mapping.
    /// </summary>
    public const string VideoConcatOutputLabel = "[ocv]";

    /// <summary>
    /// Label used for the concat filter audio output mapping.
    /// </summary>
    public const string AudioConcatOutputLabel = "[oca]";

    /// <summary>
    /// Tries to build a transcode plan for a specific virtual playback seek point. Returns null when the timeline
    /// does not require a multi-segment input path.
    /// </summary>
    /// <param name="mainItemId">Primary library item id.</param>
    /// <param name="timeline">Timeline from <see cref="IOrderedChapterTimelineBuilder"/>.</param>
    /// <param name="requestedVirtualTicks">Requested virtual playback tick (seek target).</param>
    /// <param name="videoOrdinal">Index of the selected video stream among the video streams of each part.</param>
    /// <param name="audioOrdinal">Index of the selected audio stream among the audio streams of each part, or null for no audio.</param>
    /// <param name="layout">Layout stream properties every part is normalised to before concatenation, or null to concatenate as-is.</param>
    /// <returns>A plan or null.</returns>
    public static OrderedChapterTranscodePlan? TryCreatePlan(
        Guid mainItemId,
        OrderedChapterTimelineResult timeline,
        long requestedVirtualTicks = 0L,
        int videoOrdinal = 0,
        int? audioOrdinal = 0,
        OrderedChapterLayout? layout = null)
    {
        ArgumentNullException.ThrowIfNull(timeline);

        var playable = timeline.Parts
            .Where(p => !p.IsMissing && p.SourceEndTicks > p.SourceStartTicks)
            .ToList();

        if (playable.Count == 0)
        {
            return null;
        }

        var needsOrdered = playable.Count > 1 || playable.Any(p => !p.ItemId.Equals(mainItemId));
        if (!needsOrdered)
        {
            return null;
        }

        var totalTicks = playable.Sum(p => p.SourceEndTicks - p.SourceStartTicks);
        var activePlan = OrderedChapterInputPlanner.TryCreate(playable, requestedVirtualTicks);
        var activeInputs = (activePlan is null
                ? playable.Select(p => new OrderedChapterInputPlanner.OrderedChapterInput(p.Path, p.SourceStartTicks, p.SourceEndTicks))
                : activePlan.Inputs)
            .ToList();

        var segments = activeInputs
            .Select(i => new OrderedChapterTranscodeSegment(i.Path, i.SourceStartTicks, i.SourceEndTicks))
            .ToList();

        // The concat demuxer cuts packets (inpoint snaps to a keyframe, outpoint is applied on DTS), which adds a
        // different offset to audio and video at every cut. Decoder-side trimming with the concat filter is exact,
        // so it is always used for transcoding.
        var n = segments.Count;
        var sb = new StringBuilder();
        var videoNorm = layout?.BuildVideoFilters() ?? string.Empty;
        var audioNorm = layout?.BuildAudioFilters() ?? string.Empty;

        // concat requires identical size/SAR/fps/pixel format and sample rate/layout, so each input is first
        // adapted to the layout streams (no-ops when already equal). mpv instead relies on its output chain.
        for (var i = 0; i < n; i++)
        {
            if (videoNorm.Length > 0)
            {
                sb.Append(CultureInfo.InvariantCulture, $"[{i}:v:{videoOrdinal}]{videoNorm}[v{i}];");
            }

            if (audioOrdinal.HasValue && audioNorm.Length > 0)
            {
                sb.Append(CultureInfo.InvariantCulture, $"[{i}:a:{audioOrdinal.Value}]{audioNorm}[a{i}];");
            }
        }

        for (var i = 0; i < n; i++)
        {
            sb.Append(videoNorm.Length > 0
                ? string.Create(CultureInfo.InvariantCulture, $"[v{i}]")
                : string.Create(CultureInfo.InvariantCulture, $"[{i}:v:{videoOrdinal}]"));
            if (audioOrdinal.HasValue)
            {
                sb.Append(audioNorm.Length > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"[a{i}]")
                    : string.Create(CultureInfo.InvariantCulture, $"[{i}:a:{audioOrdinal.Value}]"));
            }
        }

        sb.Append(CultureInfo.InvariantCulture, $"concat=n={n}:v=1:a={(audioOrdinal.HasValue ? 1 : 0)}[ocvc]");
        if (audioOrdinal.HasValue)
        {
            sb.Append("[ocac]");
        }

        // Pass-through filters are placeholders that EncodingHelper replaces with Jellyfin's -vf / -af chains,
        // because ffmpeg rejects -vf/-af on streams fed from a complex filtergraph.
        sb.Append(";[ocvc]null").Append(VideoConcatOutputLabel);
        if (audioOrdinal.HasValue)
        {
            sb.Append(";[ocac]anull").Append(AudioConcatOutputLabel);
        }

        return new OrderedChapterTranscodePlan
        {
            Segments = segments,
            FilterComplexGraph = sb.ToString(),
            VideoMapLabel = VideoConcatOutputLabel,
            AudioMapLabel = audioOrdinal.HasValue ? AudioConcatOutputLabel : null,

            // -output_ts_offset places the first output frame at the requested virtual time.
            OutputTsOffsetTicks = Math.Clamp(requestedVirtualTicks, 0L, totalTicks)
        };
    }
}
