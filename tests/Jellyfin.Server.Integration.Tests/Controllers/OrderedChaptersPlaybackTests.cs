using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Api.Models.LibraryStructureDto;
using Jellyfin.Data.Enums;
using Jellyfin.Extensions.Json;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Jellyfin.Server.Integration.Tests.Controllers;

/// <summary>
/// End to end: scan the ordered-chapters fixture, check the virtual media source, then play it through the real
/// HLS endpoint with a real ffmpeg and verify the decoded content on the virtual timeline
/// (0-5 s red/440 Hz, 5-19.4 s green/880 Hz, 19.4-24.36 s blue/1320 Hz).
/// </summary>
public sealed class OrderedChaptersPlaybackTests : IClassFixture<OrderedChaptersApplicationFactory>
{
    private const long VirtualRuntimeTicks = 243_600_000L;
    private const long SecondEditionRuntimeTicks = 193_600_000L;
    private readonly OrderedChaptersApplicationFactory _factory;

    public OrderedChaptersPlaybackTests(OrderedChaptersApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task OrderedEdition_IsListedFirst_AndPlaysTheStitchedTimeline()
    {
        foreach (var tool in new[] { "ffmpeg", "ffprobe", "mkvmerge", "bash" })
        {
            Assert.SkipWhen(OrderedChaptersApplicationFactory.FindExecutable(tool) is null, "Requires " + tool + " on PATH.");
        }

        var root = Path.Combine(Path.GetTempPath(), "jf-ordered-it-" + Guid.NewGuid().ToString("N"));
        var media = Path.Combine(root, "media");
        Directory.CreateDirectory(media);
        try
        {
            var script = Path.Combine(FindRepositoryRoot(), "tests", "fixtures", "ordered", "make.sh");
            Run("bash", script, media);

            // Only the three Matroska files are library content.
            foreach (var junk in Directory.GetFiles(media).Where(f => !f.EndsWith("ep01.mkv", StringComparison.Ordinal)
                                                                    && !f.EndsWith("OP.mkv", StringComparison.Ordinal)
                                                                    && !f.EndsWith("ED.mkv", StringComparison.Ordinal)))
            {
                File.Delete(junk);
            }

            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.AddAuthHeader(await AuthHelper.CompleteStartupAsync(client));
            var user = await AuthHelper.GetUserDtoAsync(client);

            // Experimental feature, off by default.
            _factory.Services.GetRequiredService<IServerConfigurationManager>().Configuration.EnableOrderedChapters = true;

            var body = new AddVirtualFolderDto
            {
                LibraryOptions = new LibraryOptions
                {
                    PathInfos = [new MediaPathInfo(media)],
                    EnableRealtimeMonitor = false
                }
            };
            using (var add = await client.PostAsJsonAsync("Library/VirtualFolders?name=ordered&collectionType=movies&refreshLibrary=true", body, JsonDefaults.Options, TestContext.Current.CancellationToken))
            {
                Assert.Equal(HttpStatusCode.NoContent, add.StatusCode);
            }

            // Wait for the scan, including the post-scan timeline refresh, to resolve the ordered edition.
            var (itemId, sources) = await WaitForOrderedSourceAsync(client, user.Id, _factory);

            var ordered = sources[0];
            Assert.True(ordered.GetProperty("IsOrderedEdition").GetBoolean(), "ordered edition must be listed first");
            Assert.False(ordered.GetProperty("SupportsDirectPlay").GetBoolean(), ordered.GetRawText());
            Assert.False(ordered.GetProperty("SupportsDirectStream").GetBoolean());
            Assert.InRange(ordered.GetProperty("RunTimeTicks").GetInt64(), VirtualRuntimeTicks - 100_000, VirtualRuntimeTicks + 100_000);
            Assert.Contains(sources.Skip(1), s => !s.GetProperty("IsOrderedEdition").GetBoolean());
            var sourceId = ordered.GetProperty("Id").GetString()!;

            // The second ordered edition is a separate source with its own id, name and runtime, listed before the file.
            var second = sources[1];
            Assert.True(second.GetProperty("IsOrderedEdition").GetBoolean(), "every ordered edition must be listed before the physical file");
            Assert.NotEqual(sourceId, second.GetProperty("Id").GetString());
            Assert.NotEqual(ordered.GetProperty("Name").GetString(), second.GetProperty("Name").GetString());
            Assert.Equal("No opening", second.GetProperty("Name").GetString());
            Assert.InRange(second.GetProperty("RunTimeTicks").GetInt64(), SecondEditionRuntimeTicks - 100_000, SecondEditionRuntimeTicks + 100_000);
            Assert.False(sources[2].GetProperty("IsOrderedEdition").GetBoolean());

            // Linear playback from the start.
            var output = Path.Combine(root, "linear");
            Directory.CreateDirectory(output);
            var playlist = await DownloadHlsAsync(_factory, client, itemId, sourceId, "linear", output, onlySegment: null);
            Assert.InRange(PlaylistDuration(playlist), 24.0, 24.8);
            AssertContent(playlist, 0, new[] { 2.0, 10.0, 22.0 });

            // The subtitle tracks of the opening and of the episode are stitched into one track on the virtual timeline:
            // "op line" at 1 s, and "body line" at 5 s + (10 s - 3.3 s) = 11.7 s (the episode slice starts at 3.3 s).
            var subtitleIndex = ordered.GetProperty("MediaStreams").EnumerateArray()
                .Single(s => s.GetProperty("Type").GetString() == "Subtitle").GetProperty("Index").GetInt32();
            using (var subtitles = await client.GetAsync($"Videos/{itemId}/{sourceId}/Subtitles/{subtitleIndex}/0/Stream.srt", TestContext.Current.CancellationToken))
            {
                var srt = (await subtitles.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Replace("\r\n", "\n", StringComparison.Ordinal);
                Assert.True(subtitles.IsSuccessStatusCode, srt);
                Assert.Contains("00:00:01,000 --> 00:00:02,000\nop line", srt, StringComparison.Ordinal);
                Assert.Contains("00:00:11,700 --> 00:00:13,700\nbody line", srt, StringComparison.Ordinal);
            }

            // The second edition plays its own timeline: it is the first one without the opening, so it matches the
            // first edition shifted by the 5 s opening.
            var secondOutput = Path.Combine(root, "second");
            Directory.CreateDirectory(secondOutput);
            var secondPlaylist = await DownloadHlsAsync(_factory, client, itemId, second.GetProperty("Id").GetString()!, "second", secondOutput, onlySegment: null);
            Assert.InRange(PlaylistDuration(secondPlaylist), 19.0, 19.8);
            AssertContent(secondPlaylist, 5.0, new[] { 2.0, 10.0, 16.0 });

            // Cold seek: the first request is a late segment, which restarts ffmpeg mid-timeline.
            var seekOutput = Path.Combine(root, "seek");
            Directory.CreateDirectory(seekOutput);
            var seekSegment = await DownloadHlsAsync(_factory, client, itemId, sourceId, "seek", seekOutput, onlySegment: 3);
            AssertContent(seekSegment, 18.0, new[] { 0.5, 2.5 });
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static async Task<(string ItemId, List<JsonElement> Sources)> WaitForOrderedSourceAsync(HttpClient client, Guid userId, OrderedChaptersApplicationFactory factory)
    {
        var deadline = DateTime.UtcNow.AddSeconds(90);
        string lastState = "no items";
        while (DateTime.UtcNow < deadline)
        {
            using var items = await client.GetAsync($"Items?userId={userId}&recursive=true&includeItemTypes=Movie&fields=Path", TestContext.Current.CancellationToken);
            if (items.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await items.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
                var ep = doc.RootElement.GetProperty("Items").EnumerateArray()
                    .FirstOrDefault(i => (i.GetProperty("Path").GetString() ?? string.Empty).EndsWith("ep01.mkv", StringComparison.Ordinal));
                if (ep.ValueKind == JsonValueKind.Object)
                {
                    var id = ep.GetProperty("Id").GetString()!;
                    using var info = await client.GetAsync($"Items/{id}/PlaybackInfo?userId={userId}", TestContext.Current.CancellationToken);
                    var text = await info.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                    if (!info.IsSuccessStatusCode || !text.StartsWith('{'))
                    {
                        lastState = $"PlaybackInfo {(int)info.StatusCode}: {text}";
                        await Task.Delay(1000, TestContext.Current.CancellationToken);
                        continue;
                    }

                    using var infoDoc = JsonDocument.Parse(text);
                    var sources = infoDoc.RootElement.GetProperty("MediaSources").EnumerateArray().Select(s => s.Clone()).ToList();
                    lastState = $"{sources.Count} sources";
                    if (sources.Count > 0 && sources[0].GetProperty("IsOrderedEdition").GetBoolean())
                    {
                        // The scan-time timeline can miss parts scanned later; the post-scan refresh completes it.
                        var runtime = sources[0].GetProperty("RunTimeTicks").GetInt64();
                        lastState = $"ordered edition runtime {runtime}";
                        if (Math.Abs(runtime - VirtualRuntimeTicks) < 100_000)
                        {
                            return (id, sources);
                        }
                    }
                }
            }

            await Task.Delay(1000, TestContext.Current.CancellationToken);
        }

        var library = factory.Services.GetRequiredService<ILibraryManager>();
        var dump = string.Join(
            "; ",
            library.GetItemList(new InternalItemsQuery { MediaTypes = [MediaType.Video], IsVirtualItem = false })
                .Select(i => $"{Path.GetFileName(i.Path)} ordered={i.HasOrderedChapters} uuid={i.SegmentUuid} timeline={(i.OrderedChapterTimelines is null ? "null" : string.Join(",", i.OrderedChapterTimelines.SelectMany(t => t.Parts).Select(p => Path.GetFileName(p.Path) + (p.IsMissing ? "(missing)" : string.Empty))))}"));
        var encoder = factory.Services.GetRequiredService<MediaBrowser.Controller.MediaEncoding.IMediaEncoder>();
        var streams = string.Join(",", library.GetItemList(new InternalItemsQuery { MediaTypes = [MediaType.Video], IsVirtualItem = false }).Select(i => i.GetMediaSources(false).FirstOrDefault()?.MediaStreams.Count));
        var builder = factory.Services.GetRequiredService<MediaBrowser.Controller.Streaming.IOrderedChapterTimelineBuilder>();
        var epItem = library.GetItemList(new InternalItemsQuery { MediaTypes = [MediaType.Video], IsVirtualItem = false }).First(i => i.Path.EndsWith("ep01.mkv", StringComparison.Ordinal));
        var direct = builder.Build(epItem.Id, epItem.Path, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        dump += " | DIRECT BUILD: " + string.Join(",", direct.Parts.Select(p => Path.GetFileName(p.Path) + (p.IsMissing ? "(missing)" : string.Empty))) + " missing=" + direct.MissingTicks;
        Assert.Fail("The ordered edition was not exposed within 90 s (" + lastState + "). Encoder=" + encoder.EncoderPath + " Probe=" + encoder.ProbePath + " streams=" + streams + " Items: " + dump);
        return default;
    }

    private static async Task<string> DownloadHlsAsync(OrderedChaptersApplicationFactory factory, HttpClient client, string itemId, string sourceId, string session, string outputDir, int? onlySegment)
    {
        var query = $"mediaSourceId={sourceId}&DeviceId=itest-{session}&PlaySessionId={session}&VideoCodec=h264&AudioCodec=aac&"
            + "SegmentContainer=ts&MinSegments=1&BreakOnNonKeyFrames=true&TranscodingMaxAudioChannels=2&SegmentLength=6&"
            + "MaxStreamingBitrate=20000000&TranscodeReasons=ContainerNotSupported";
        using var playlistResponse = await client.GetAsync($"Videos/{itemId}/main.m3u8?{query}", TestContext.Current.CancellationToken);
        var text = await playlistResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(playlistResponse.IsSuccessStatusCode, $"main.m3u8 returned {(int)playlistResponse.StatusCode}: {text}");
        var uris = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
        Assert.NotEmpty(uris);

        var local = new List<string>();
        var index = 0;
        foreach (var uri in uris)
        {
            if (onlySegment is null || onlySegment == index)
            {
                using var segmentResponse = await client.GetAsync($"Videos/{itemId}/{uri}", TestContext.Current.CancellationToken);
                if (!segmentResponse.IsSuccessStatusCode)
                {
                    var logDir = factory.Services.GetRequiredService<MediaBrowser.Common.Configuration.IApplicationPaths>().LogDirectoryPath;
                    var log = Directory.GetFiles(logDir, "FFmpeg.Transcode*").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                    var logText = log is null ? "none" : await File.ReadAllTextAsync(log, TestContext.Current.CancellationToken);
                    Assert.Fail($"segment {uri} returned {(int)segmentResponse.StatusCode}. ffmpeg log: {logText}");
                }

                var bytes = await segmentResponse.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
                var path = Path.Combine(outputDir, index.ToString(CultureInfo.InvariantCulture) + ".ts");
                await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);
                local.Add(path);
            }

            index++;
        }

        // Write a local playlist so ffmpeg/ffprobe can read the downloaded segments as one stream.
        var durations = text.Split('\n').Where(l => l.StartsWith("#EXTINF:", StringComparison.Ordinal))
            .Select(l => l.Substring("#EXTINF:".Length).Split(',')[0]).ToList();
        var lines = new List<string> { "#EXTM3U", "#EXT-X-VERSION:3", "#EXT-X-TARGETDURATION:7", "#EXT-X-MEDIA-SEQUENCE:0" };
        foreach (var path in local)
        {
            var n = int.Parse(Path.GetFileNameWithoutExtension(path), CultureInfo.InvariantCulture);
            lines.Add("#EXTINF:" + durations[n] + ",");
            lines.Add(path);
        }

        lines.Add("#EXT-X-ENDLIST");
        var playlist = Path.Combine(outputDir, "local.m3u8");
        await File.WriteAllLinesAsync(playlist, lines, TestContext.Current.CancellationToken);
        return playlist;
    }

    private static double PlaylistDuration(string playlist)
        => File.ReadLines(playlist).Where(l => l.StartsWith("#EXTINF:", StringComparison.Ordinal))
            .Sum(l => double.Parse(l.Substring("#EXTINF:".Length).Split(',')[0], CultureInfo.InvariantCulture));

    /// <summary>
    /// Asserts decoded colour and audio frequency at times relative to the start of <paramref name="playlist"/>,
    /// which begins at <paramref name="startSeconds"/> on the virtual timeline.
    /// </summary>
    private static void AssertContent(string playlist, double startSeconds, double[] relativeTimes)
    {
        var dir = Path.GetDirectoryName(playlist)!;
        var video = Path.Combine(dir, "v.rgb");
        var audio = Path.Combine(dir, "a.f32");
        Run("ffmpeg", "-v", "error", "-y", "-allowed_extensions", "ALL", "-protocol_whitelist", "file,crypto", "-i", playlist, "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", "64x48", video);
        Run("ffmpeg", "-v", "error", "-y", "-allowed_extensions", "ALL", "-protocol_whitelist", "file,crypto", "-i", playlist, "-vn", "-ac", "1", "-ar", "44100", "-f", "f32le", audio);

        // The decoded streams may start slightly after the segment start (mux delay), so measure the real first frame.
        var frames = new FileInfo(video).Length / (64 * 48 * 3);
        foreach (var dt in relativeTimes)
        {
            var virtualTime = startSeconds + dt;
            var (channel, frequency) = virtualTime < 5.0 ? (0, 440.0) : virtualTime < 19.4 ? (1, 880.0) : (2, 1320.0);

            var frame = (int)Math.Min(frames - 1, dt * 24);
            var rgb = new byte[64 * 48 * 3];
            using (var s = File.OpenRead(video))
            {
                s.Position = (long)frame * rgb.Length;
                Assert.Equal(rgb.Length, s.Read(rgb));
            }

            var means = new double[3];
            for (var i = 0; i < rgb.Length; i++)
            {
                means[i % 3] += rgb[i];
            }

            Assert.True(
                Array.IndexOf(means, means.Max()) == channel,
                $"At virtual {virtualTime:0.0}s expected channel {channel} but means were {string.Join(", ", means)}");

            using var a = File.OpenRead(audio);
            a.Position = (long)(dt * 44100) * sizeof(float);
            using var reader = new BinaryReader(a);
            var crossings = 0;
            var prev = reader.ReadSingle();
            for (var i = 1; i < 44100 * 2 / 5 && a.Position + sizeof(float) <= a.Length; i++)
            {
                var cur = reader.ReadSingle();
                if (prev <= 0 && cur > 0)
                {
                    crossings++;
                }

                prev = cur;
            }

            Assert.InRange(crossings / 0.4, frequency * 0.9, frequency * 1.1);
        }
    }

    private static void Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, file + " failed: " + err.GetAwaiter().GetResult());
    }

    private static string FindRepositoryRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir) && !File.Exists(Path.Combine(dir, "Jellyfin.sln")) && !File.Exists(Path.Combine(dir, "Jellyfin.slnx")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return dir ?? throw new InvalidOperationException("repository root not found");
    }
}
