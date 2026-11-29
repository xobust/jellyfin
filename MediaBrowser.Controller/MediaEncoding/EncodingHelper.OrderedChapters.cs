#nullable disable

#pragma warning disable CS1591

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace MediaBrowser.Controller.MediaEncoding;

public partial class EncodingHelper
{
    private bool TryAppendOrderedChapterMainInput(
        EncodingJobInfo state,
        EncodingOptions options,
        string segmentContainer,
        StringBuilder arg)
    {
        // Inputs are decoded in software (GetHardwareVideoDecoder returns null for ordered jobs); hardware
        // encoders still work through the regular software-decode filter chains, so hwaccel device args stay.
        var plan = ResolveOrderedChapterPlan(state, options, segmentContainer);
        if (plan is null)
        {
            return false;
        }

        // One trimmed input per part: input -ss is frame accurate (decoder discards pre-roll) and -to stops reading.
        foreach (var seg in plan.Segments)
        {
            arg.Append(" -ss ")
                .Append(_mediaEncoder.GetTimeParameter(seg.StartTicks))
                .Append(" -to ")
                .Append(_mediaEncoder.GetTimeParameter(seg.EndTicks))
                .Append(" -i ")
                .Append(_mediaEncoder.GetInputPathArgument(seg.Path, state.MediaSource));
        }

        arg.Append(" -filter_complex \"")
            .Append(plan.FilterComplexGraph)
            .Append('"');

        // Output option: must come after the last -i. Segment timestamps then match -start_number.
        if (plan.OutputTsOffsetTicks > 0)
        {
            arg.Append(" -output_ts_offset ")
                .Append(_mediaEncoder.GetTimeParameter(plan.OutputTsOffsetTicks));
        }

        state.OrderedChapterInputsEmitted = true;
        return true;
    }

    /// <summary>
    /// Resolves (once per job) whether this request is served from a multi-input ordered-chapter plan.
    /// </summary>
    private static string GetOrderedChapterMapArgs(OrderedChapterTranscodePlan plan)
    {
        return plan.AudioMapLabel is null
            ? "-map " + plan.VideoMapLabel
            : "-map " + plan.VideoMapLabel + " -map " + plan.AudioMapLabel;
    }

    private OrderedChapterTranscodePlan ResolveOrderedChapterPlan(
        EncodingJobInfo state,
        EncodingOptions options,
        string segmentContainer)
    {
        if (state.OrderedChapterResolved)
        {
            return state.OrderedChapterPlan;
        }

        state.OrderedChapterResolved = true;
        state.OrderedChapterPlan = null;

        if (!ShouldAttemptOrderedChapterTranscode(state, segmentContainer))
        {
            return null;
        }

        OrderedChapterTimelineResult timeline;
        try
        {
            var editions = _orderedChapterTimelineBuilder.BuildAll(state.LibraryItemId, state.LibraryItemPath, _logger);
            timeline = editions.FirstOrDefault(e => e.EditionUid == state.OrderedEditionUid)
                ?? (editions.Count > 0 ? editions[0] : null);
            if (timeline is null)
            {
                return null;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ordered chapter timeline build failed for {Path}", state.LibraryItemPath);
            return null;
        }

        if (timeline.MissingTicks > 0)
        {
            _logger.LogWarning(
                "Ordered chapter timeline has {MissingMs} ms of unresolved virtual duration (missing linked segments)",
                timeline.MissingTicks / 10000L);
        }

        // Stream ordinals within type, identical across parts by requirement.
        var streams = state.MediaSource.MediaStreams ?? new List<MediaStream>();
        var videoOrdinal = GetOrdinalWithinType(streams, state.VideoStream);
        int? audioOrdinal = state.AudioStream is null ? null : GetOrdinalWithinType(streams, state.AudioStream);

        state.OrderedChapterPlan = OrderedChapterTranscodePlanner.TryCreatePlan(
            state.LibraryItemId,
            timeline,
            state.StartTimeTicks ?? 0L,
            videoOrdinal,
            audioOrdinal,
            BuildLayout(state));

        return state.OrderedChapterPlan;
    }

    private static OrderedChapterLayout BuildLayout(EncodingJobInfo state)
    {
        var v = state.VideoStream;
        var a = state.AudioStream;
        var fps = v?.ReferenceFrameRate;
        return new OrderedChapterLayout(
            v?.Width,
            v?.Height,
            fps,
            // Always normalise to 8-bit 4:2:0: keeping a source format such as yuv444p10le would make libx264 emit
            // High 4:4:4 Predictive 10-bit, which browsers cannot decode.
            v is null ? null : "yuv420p",
            a?.SampleRate,
            string.IsNullOrWhiteSpace(a?.ChannelLayout) ? null : a.ChannelLayout);
    }

    private static int GetOrdinalWithinType(IReadOnlyList<MediaStream> streams, MediaStream stream)
    {
        var ordinal = 0;
        foreach (var candidate in streams)
        {
            if (candidate.Type != stream.Type)
            {
                continue;
            }

            if (candidate.Index == stream.Index)
            {
                return ordinal;
            }

            ordinal++;
        }

        return 0;
    }

    /// <summary>
    /// Adjusts a fully assembled ffmpeg command line for an ordered-chapter job: folds <c>-vf</c>/<c>-af</c> into the
    /// complex filtergraph (ffmpeg rejects them on complex-graph outputs) and drops <c>-copyts -avoid_negative_ts disabled</c>,
    /// because the concat output is rebased to zero and placed with <c>-output_ts_offset</c>.
    /// Returns the command line unchanged for jobs that do not use an ordered-chapter plan.
    /// </summary>
    /// <param name="state">The encoding state, after <see cref="GetInputArgument"/> was called.</param>
    /// <param name="commandLine">The assembled ffmpeg arguments.</param>
    /// <returns>The adjusted arguments.</returns>
    public string FinalizeOrderedChapterCommandLine(EncodingJobInfo state, string commandLine)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!state.OrderedChapterInputsEmitted || string.IsNullOrEmpty(commandLine))
        {
            return commandLine;
        }

        commandLine = commandLine.Replace(" -copyts -avoid_negative_ts disabled", string.Empty, StringComparison.Ordinal);

        commandLine = FoldIntoOrderedGraph(commandLine, "vf", "[ocvc]null[ocv]", "[ocvc]{0}[ocv]");
        commandLine = FoldIntoOrderedGraph(commandLine, "af", "[ocac]anull[oca]", "[ocac]{0}[oca]");
        return commandLine;
    }

    private static string FoldIntoOrderedGraph(string commandLine, string option, string placeholder, string template)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            commandLine,
            "\\s-" + option + " \"([^\"]*)\"",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        if (!match.Success)
        {
            return commandLine;
        }

        commandLine = commandLine.Remove(match.Index, match.Length);
        return commandLine.Replace(
            placeholder,
            string.Format(CultureInfo.InvariantCulture, template, match.Groups[1].Value),
            StringComparison.Ordinal);
    }

    private static bool IsMatroskaLikeContainer(string container)
    {
        if (string.IsNullOrEmpty(container))
        {
            return false;
        }

        var c = container.TrimStart('.');
        return string.Equals(c, "mkv", StringComparison.OrdinalIgnoreCase)
               || string.Equals(c, "matroska", StringComparison.OrdinalIgnoreCase);
    }

    private bool ShouldAttemptOrderedChapterTranscode(EncodingJobInfo state, string segmentContainer)
    {
        if (_orderedChapterTimelineBuilder is null
            || !state.HasOrderedChapters
            || !state.IsInputVideo
            || state.VideoStream is null
            || string.IsNullOrEmpty(state.LibraryItemPath))
        {
            return false;
        }

        if (!IsMatroskaLikeContainer(state.InputContainer)
            || state.InputProtocol != MediaProtocol.File
            || state.MediaSource is null)
        {
            return false;
        }

        if (state.MediaSource.VideoType != VideoType.VideoFile)
        {
            return false;
        }

        if (state.AudioStream?.IsExternal == true)
        {
            return false;
        }

        if (state.TranscodingType != TranscodingJobType.Hls)
        {
            return false;
        }

        // Stream copy cannot go through a filtergraph.
        if (IsCopyCodec(state.OutputVideoCodec) || IsCopyCodec(state.OutputAudioCodec))
        {
            return false;
        }

        // Burning in needs the subtitle to be positioned on the virtual timeline. Without a selected subtitle stream
        // (always the case for the virtual source) there is nothing to burn in, whatever the delivery method says.
        if (state.SubtitleStream is not null && ShouldEncodeSubtitle(state))
        {
            return false;
        }

        // Embedded subtitles would be mapped from input 0 (first part only) and external ones shift input indices.
        if (state.SubtitleStream is not null && state.SubtitleDeliveryMethod == SubtitleDeliveryMethod.Embed)
        {
            return false;
        }

        if (state.SubtitleStream is not null
            && state.SubtitleStream.IsExternal
            && !state.SubtitleStream.IsTextSubtitleStream)
        {
            return false;
        }

        return true;
    }
}
