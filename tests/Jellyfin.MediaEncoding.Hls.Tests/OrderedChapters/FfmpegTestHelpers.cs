using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

namespace Jellyfin.MediaEncoding.Hls.Tests.OrderedChapters;

/// <summary>
/// Helpers for tests that run the system ffmpeg against the generated ordered-chapter fixture.
/// </summary>
internal static class FfmpegTestHelpers
{
    private const int AudioSampleRate = 44100;

    internal static void AssertSamples(
        string fixtureDir,
        string playlist,
        (double Time, int DominantChannel, double Frequency)[] samples)
    {
        var videoPath = Path.Combine(fixtureDir, "ordered.rgb");
        var videoResult = RunProcess(
            "ffmpeg",
            "-v",
            "error",
            "-i",
            playlist,
            "-f",
            "rawvideo",
            "-pix_fmt",
            "rgb24",
            videoPath);
        Assert.Equal(0, videoResult.ExitCode);
        var frameSize = 320 * 240 * 3;
        var frameCount = (int)(new FileInfo(videoPath).Length / frameSize);

        var audioPath = Path.Combine(fixtureDir, "ordered.f32");
        var audioResult = RunProcess(
            "ffmpeg",
            "-v",
            "error",
            "-i",
            playlist,
            "-vn",
            "-ac",
            "1",
            "-ar",
            AudioSampleRate.ToString(CultureInfo.InvariantCulture),
            "-f",
            "f32le",
            audioPath);
        Assert.Equal(0, audioResult.ExitCode);

        foreach (var sample in samples)
        {
            var frameIndex = (int)(sample.Time * 24);
            Assert.InRange(frameIndex, 0, frameCount - 1);
            var rgb = new byte[frameSize];
            using (var stream = File.OpenRead(videoPath))
            {
                stream.Position = (long)frameIndex * frameSize;
                Assert.Equal(frameSize, stream.Read(rgb));
            }

            var means = new double[3];
            for (var index = 0; index < rgb.Length; index++)
            {
                means[index % 3] += rgb[index];
            }

            var dominantChannel = Array.IndexOf(means, means.Max());
            Assert.True(
                sample.DominantChannel == dominantChannel,
                $"Expected channel {sample.DominantChannel} at {sample.Time}s but got {dominantChannel}; means: {string.Join(", ", means)}.");

            var audioStart = (long)(sample.Time * AudioSampleRate);
            var crossings = CountPositiveZeroCrossings(audioPath, audioStart, AudioSampleRate * 2 / 5);
            var estimatedFrequency = crossings / 0.4;
            Assert.InRange(estimatedFrequency, sample.Frequency * 0.9, sample.Frequency * 1.1);
        }
    }

    private static int CountPositiveZeroCrossings(string path, long startSample, int sampleCount)
    {
        using var stream = File.OpenRead(path);
        stream.Position = startSample * sizeof(float);
        using var reader = new BinaryReader(stream);
        var crossings = 0;
        var previous = reader.ReadSingle();
        for (var index = 1; index < sampleCount && stream.Position + sizeof(float) <= stream.Length; index++)
        {
            var current = reader.ReadSingle();
            if (previous <= 0 && current > 0)
            {
                crossings++;
            }

            previous = current;
        }

        return crossings;
    }

    internal static string? FindRepositoryRoot()
    {
        var current = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "Jellyfin.sln"))
                || File.Exists(Path.Combine(current, "Jellyfin.slnx")))
            {
                return current;
            }

            var parent = Directory.GetParent(current);
            if (parent is null || string.Equals(parent.FullName, current, StringComparison.Ordinal))
            {
                break;
            }

            current = parent.FullName;
        }

        return null;
    }

    internal static (int ExitCode, string StandardOutput, string StandardError) RunProcess(string fileName, params string[] arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        using var process = Process.Start(psi)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
    }
}
