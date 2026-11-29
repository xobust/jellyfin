using System;
using System.Collections.Generic;

namespace MediaBrowser.Controller.MediaEncoding;

/// <summary>
/// Planned inputs for ordered-chapter transcoding.
/// </summary>
public sealed class OrderedChapterTranscodePlan
{
    /// <summary>
    /// Gets or sets playable segments (missing parts excluded).
    /// </summary>
    public IReadOnlyList<OrderedChapterTranscodeSegment> Segments { get; set; } = Array.Empty<OrderedChapterTranscodeSegment>();

    /// <summary>
    /// Gets or sets the <c>-filter_complex</c> graph (without outer quotes).
    /// </summary>
    public string? FilterComplexGraph { get; set; }

    /// <summary>
    /// Gets or sets the video output label for <c>-map</c>, e.g. <c>[ocv]</c>.
    /// </summary>
    public string? VideoMapLabel { get; set; }

    /// <summary>
    /// Gets or sets the audio output label for <c>-map</c>, e.g. <c>[oca]</c>, or null when the output has no audio.
    /// </summary>
    public string? AudioMapLabel { get; set; }

    /// <summary>
    /// Gets or sets the virtual timestamp offset to apply to the output so the first output frame lands on the requested virtual time (<c>-output_ts_offset</c>).
    /// </summary>
    public long OutputTsOffsetTicks { get; set; }
}
