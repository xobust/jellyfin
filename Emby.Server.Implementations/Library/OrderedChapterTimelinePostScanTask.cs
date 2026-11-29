using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Streaming;
using Microsoft.Extensions.Logging;

namespace Emby.Server.Implementations.Library;

/// <summary>
/// Rebuilds the stored ordered-chapter timelines after a library scan, so parts that were scanned after the item
/// that links to them (for example OP.mkv after ep01.mkv) get resolved.
/// </summary>
public class OrderedChapterTimelinePostScanTask : ILibraryPostScanTask
{
    private readonly IServerConfigurationManager _config;
    private readonly ILibraryManager _libraryManager;
    private readonly IOrderedChapterTimelineBuilder _timelineBuilder;
    private readonly ILogger<OrderedChapterTimelinePostScanTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OrderedChapterTimelinePostScanTask"/> class.
    /// </summary>
    /// <param name="config">The server configuration manager.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="timelineBuilder">The timeline builder.</param>
    /// <param name="logger">The logger.</param>
    public OrderedChapterTimelinePostScanTask(
        IServerConfigurationManager config,
        ILibraryManager libraryManager,
        IOrderedChapterTimelineBuilder timelineBuilder,
        ILogger<OrderedChapterTimelinePostScanTask> logger)
    {
        _config = config;
        _libraryManager = libraryManager;
        _timelineBuilder = timelineBuilder;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task Run(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!_config.Configuration.EnableOrderedChapters)
        {
            progress.Report(100);
            return;
        }

        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            HasOrderedChapters = true,
            MediaTypes = [MediaType.Video],
            IsVirtualItem = false
        });

        for (var i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = items[i];
            progress.Report(100.0 * i / items.Count);

            if (string.IsNullOrWhiteSpace(item.Path))
            {
                continue;
            }

            try
            {
                var rebuilt = _timelineBuilder.BuildAll(item.Id, item.Path, _logger);
                if (!string.Equals(Serialize(item.OrderedChapterTimelines), Serialize(rebuilt), StringComparison.Ordinal))
                {
                    item.OrderedChapterTimelines = rebuilt;
                    await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to refresh ordered chapter timeline for {Path}", item.Path);
            }
        }

        progress.Report(100);
    }

    private static string? Serialize(IReadOnlyList<OrderedChapterTimelineResult>? timelines)
        => timelines is null ? null : JsonSerializer.Serialize(timelines);
}
