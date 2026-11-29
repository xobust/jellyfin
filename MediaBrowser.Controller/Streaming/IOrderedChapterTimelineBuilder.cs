using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace MediaBrowser.Controller.Streaming;

/// <summary>
/// Builds a virtual playback timeline from Matroska ordered chapters and library segment links.
/// </summary>
public interface IOrderedChapterTimelineBuilder
{
    /// <summary>
    /// Parses the main file and resolves linked segments via <see cref="MediaBrowser.Controller.Persistence.IItemRepository"/> (SegmentUuid index).
    /// </summary>
    /// <param name="mainItemId">Library id of the primary item.</param>
    /// <param name="mainItemPath">Absolute path to the primary Matroska file.</param>
    /// <param name="logger">Logger for warnings (cycles, missing links).</param>
    /// <returns>The default edition's timeline; empty parts if no suitable ordered edition exists.</returns>
    OrderedChapterTimelineResult Build(Guid mainItemId, string mainItemPath, ILogger logger);

    /// <summary>
    /// Builds the timeline of every visible ordered edition of the file, the default edition first.
    /// </summary>
    /// <param name="mainItemId">Library id of the primary item.</param>
    /// <param name="mainItemPath">Absolute path to the primary Matroska file.</param>
    /// <param name="logger">Logger for warnings (cycles, missing links).</param>
    /// <returns>One timeline per ordered edition; empty when the file has none.</returns>
    IReadOnlyList<OrderedChapterTimelineResult> BuildAll(Guid mainItemId, string mainItemPath, ILogger logger);
}
