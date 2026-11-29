using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Jellyfin.MediaEncoding.Keyframes.Matroska;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using IConfigurationManager = MediaBrowser.Common.Configuration.IConfigurationManager;

namespace Jellyfin.MediaEncoding.Hls.Tests.OrderedChapters;

/// <summary>
/// Runs the command line produced by the production <see cref="EncodingHelper"/> (input args, map args and the
/// finalize step) through a real ffmpeg for several seek points of the generated ordered-chapter fixture.
/// Virtual timeline: 0-5s red/440Hz (OP), 5-19.4s green/880Hz (body), 19.4-24.36s blue/1320Hz (ED).
/// </summary>
public sealed class OrderedChapterProductionCommandFfmpegTests
{
    [FfmpegTheory]
    [InlineData(0.0, "ep01.mkv", "ED.mkv")]
    [InlineData(3.0, "ep01.mkv", "ED.mkv")]
    [InlineData(10.0, "ep01.mkv", "ED.mkv")]
    [InlineData(22.0, "ep01.mkv", "ED.mkv")]
    [InlineData(0.0, "ep02.mkv", "ED2.mkv")] // ED2: 640x360, 25 fps, 48 kHz stereo; must be normalised to the layout
    [InlineData(10.0, "ep02.mkv", "ED2.mkv")]
    [InlineData(22.0, "ep02.mkv", "ED2.mkv")]
    public void ProductionCommand_ProducesCorrectContent_ForSeek(double seekSeconds, string mainName, string edName)
    {
        var repoRoot = FfmpegTestHelpers.FindRepositoryRoot();
        Assert.NotNull(repoRoot);

        var dir = Path.Combine(Path.GetTempPath(), "jf-ordered-prod-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.Equal(0, FfmpegTestHelpers.RunProcess("bash", Path.Combine(repoRoot!, "tests", "fixtures", "ordered", "make.sh"), dir).ExitCode);

            var timeline = BuildTimeline(dir, mainName, edName, out var mainId);
            var seekTicks = (long)(seekSeconds * TimeSpan.TicksPerSecond);
            var commandLine = BuildProductionCommandLine(timeline, mainId, Path.Combine(dir, mainName), seekTicks, Path.Combine(dir, "out"));

            var result = FfmpegTestHelpers.RunProcess("ffmpeg", Tokenize(commandLine).ToArray());
            Assert.True(result.ExitCode == 0, "ffmpeg " + commandLine + "\n" + result.StandardError);

            var playlist = Path.Combine(dir, "out", "main.m3u8");
            Assert.True(File.Exists(playlist), commandLine);

            // Output must cover exactly the remaining virtual duration.
            var duration = ProbeDuration(playlist);
            Assert.InRange(duration, 24.36 - seekSeconds - 0.3, 24.36 - seekSeconds + 0.3);

            // Sample times are relative to the start of the output; content is looked up on the virtual timeline.
            var samples = new List<(double Time, int Channel, double Frequency)>();
            foreach (var dt in new[] { 1.0, 4.0, 11.0, 20.0, 23.0 })
            {
                var virtualTime = seekSeconds + dt;
                if (virtualTime > 24.36 - 0.5 || Math.Abs(virtualTime - 5.0) < 0.5 || Math.Abs(virtualTime - 19.4) < 0.5)
                {
                    continue;
                }

                var (channel, frequency) = virtualTime < 5.0 ? (0, 440.0) : virtualTime < 19.4 ? (1, 880.0) : (2, 1320.0);
                samples.Add((dt, channel, frequency));
            }

            Assert.NotEmpty(samples);
            FfmpegTestHelpers.AssertSamples(dir, playlist, samples.ToArray());

            // First output timestamp is the requested virtual time (+ the mpegts 1.4 s mux delay stock Jellyfin also has).
            var firstTs = ProbeVideoStart(Directory.GetFiles(Path.Combine(dir, "out"), "*.ts").OrderBy(f => f, StringComparer.Ordinal).First());
            Assert.InRange(firstTs, seekSeconds, seekSeconds + 1.6);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static OrderedChapterTimelineResult BuildTimeline(string dir, string mainName, string edName, out Guid mainId)
    {
        var mainMkv = Path.Combine(dir, mainName);
        var info = MatroskaChapterExtractor.GetSegmentInfo(mainMkv, NullLogger.Instance);
        var edition = info.Editions.First(e => !e.IsHidden && e.IsOrdered);
        mainId = Guid.NewGuid();
        var id = mainId;
        var byUuid = new Dictionary<string, (Guid Id, string Path)>(StringComparer.OrdinalIgnoreCase)
        {
            [info.SegmentUuid!] = (id, mainMkv)
        };
        foreach (var name in new[] { "OP.mkv", edName })
        {
            var path = Path.Combine(dir, name);
            byUuid[MatroskaChapterExtractor.GetSegmentInfo(path, NullLogger.Instance).SegmentUuid!] = (Guid.NewGuid(), path);
        }

        var parts = edition.Chapters.Select(c =>
        {
            var source = byUuid[c.SegmentUuid ?? info.SegmentUuid!];
            return new OrderedTimelinePart(source.Id, source.Path, c.TimeStartTicks, c.TimeEndTicks!.Value, false);
        }).ToArray();
        return new OrderedChapterTimelineResult(parts, 0, id, mainMkv);
    }

    private static string BuildProductionCommandLine(OrderedChapterTimelineResult timeline, Guid mainId, string mainPath, long seekTicks, string outDir)
    {
        Directory.CreateDirectory(outDir);

        var encoder = new Mock<IMediaEncoder>();
        encoder.Setup(e => e.GetTimeParameter(It.IsAny<long>()))
            .Returns((long t) => TimeSpan.FromTicks(t).TotalSeconds.ToString("0.#######", CultureInfo.InvariantCulture));
        encoder.Setup(e => e.GetInputPathArgument(It.IsAny<string>(), It.IsAny<MediaSourceInfo>()))
            .Returns((string p, MediaSourceInfo _) => "file:\"" + p + "\"");
        encoder.Setup(e => e.GetInputPathArgument(It.IsAny<EncodingJobInfo>()))
            .Returns("file:\"" + mainPath + "\"");

        var timelineBuilder = new Mock<IOrderedChapterTimelineBuilder>();
        timelineBuilder.Setup(b => b.BuildAll(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<ILogger>())).Returns([timeline]);

        var helper = new EncodingHelper(
            Mock.Of<IApplicationPaths>(),
            encoder.Object,
            Mock.Of<ISubtitleEncoder>(),
            new ConfigurationBuilder().Build(),
            Mock.Of<IConfigurationManager>(),
            Mock.Of<IPathManager>(),
            timelineBuilder.Object,
            NullLogger<EncodingHelper>.Instance);

        var video = new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = "h264", Width = 320, Height = 240, AverageFrameRate = 24, RealFrameRate = 24, PixelFormat = "yuv420p" };
        var audio = new MediaStream { Type = MediaStreamType.Audio, Index = 1, Codec = "aac", SampleRate = 44100, ChannelLayout = "mono" };
        var state = new EncodingJobInfo(TranscodingJobType.Hls)
        {
            HasOrderedChapters = true,
            IsInputVideo = true,
            InputContainer = "mkv",
            InputProtocol = MediaProtocol.File,
            MediaSource = new MediaSourceInfo { VideoType = VideoType.VideoFile, Path = mainPath, MediaStreams = new[] { video, audio } },
            VideoStream = video,
            AudioStream = audio,
            BaseRequest = new BaseEncodingJobOptions { StartTimeTicks = seekTicks },
            LibraryItemId = mainId,
            LibraryItemPath = mainPath,
            OutputVideoCodec = "h264",
            SubtitleDeliveryMethod = SubtitleDeliveryMethod.Drop
        };

        var options = new EncodingOptions();
        // Same order as DynamicHlsController: map args first, then the input modifier and input args.
        var map = helper.GetMapArgs(state);
        var modifier = helper.GetInputModifier(state, options, "ts");
        var input = helper.GetInputArgument(state, options, "ts");

        // Mirrors DynamicHlsController.GetCommandLineArguments, with a representative -vf/-af like real transcodes.
        var command = string.Format(
            CultureInfo.InvariantCulture,
            "-v error -y {0} {1} -map_metadata -1 -map_chapters -1 {2} -c:v libx264 -preset ultrafast -vf \"scale=320:240,format=yuv420p\" -force_key_frames \"expr:gte(t,n_forced*6)\" -c:a aac -ac 1 -af \"aresample=44100\" -copyts -avoid_negative_ts disabled -max_muxing_queue_size 128 -f hls -hls_time 6 -hls_segment_type mpegts -start_number 0 -hls_segment_filename \"{3}\" -hls_playlist_type vod -hls_list_size 0 \"{4}\"",
            modifier,
            input,
            map,
            Path.Combine(outDir, "main%d.ts"),
            Path.Combine(outDir, "main.m3u8"));

        return helper.FinalizeOrderedChapterCommandLine(state, command);
    }

    private static double ProbeDuration(string playlist)
    {
        var r = FfmpegTestHelpers.RunProcess("ffprobe", "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", playlist);
        return double.Parse(r.StandardOutput.Trim(), CultureInfo.InvariantCulture);
    }

    private static double ProbeVideoStart(string segment)
    {
        var r = FfmpegTestHelpers.RunProcess("ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=start_time", "-of", "csv=p=0", segment);
        return double.Parse(r.StandardOutput.Trim(), CultureInfo.InvariantCulture);
    }

    /// <summary>Splits a command line on spaces, keeping double-quoted sections together and stripping the quotes.</summary>
    private static List<string> Tokenize(string commandLine)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var hasToken = false;
        foreach (var c in commandLine)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
            }
            else if (c == ' ' && !inQuotes)
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
            }
            else
            {
                current.Append(c);
                hasToken = true;
            }
        }

        if (hasToken)
        {
            tokens.Add(current.ToString());
        }

        // The mocked path argument is file:"<path>"; ffmpeg needs file:<path> once quotes are stripped, which Tokenize does.
        return tokens;
    }
}
