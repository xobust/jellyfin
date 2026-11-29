using System;
using System.Collections.Generic;

namespace MediaBrowser.Controller.Streaming;

/// <summary>
/// Virtual timeline built from Matroska ordered chapters and segment links.
/// </summary>
/// <param name="Parts">Ordered playback slices on source files.</param>
/// <param name="MissingTicks">Sum of virtual durations (in timeline ticks) that could not be resolved.</param>
/// <param name="LayoutItemId">Item used for track layout (codec negotiation).</param>
/// <param name="LayoutPath">Path for <paramref name="LayoutItemId"/>.</param>
/// <param name="EditionName">The name the muxer gave the edition (<c>EditionDisplay</c>), if any.</param>
/// <param name="EditionUid">The Matroska EditionUID this timeline was built from; identifies the edition among the item's.</param>
public sealed record OrderedChapterTimelineResult(
    IReadOnlyList<OrderedTimelinePart> Parts,
    long MissingTicks,
    Guid LayoutItemId,
    string LayoutPath,
    ulong EditionUid = 0,
    string? EditionName = null);
