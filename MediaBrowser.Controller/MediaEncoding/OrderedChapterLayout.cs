using System;
using System.Globalization;

namespace MediaBrowser.Controller.MediaEncoding;

/// <summary>
/// Properties of the layout (main file) streams that every ordered-chapter part is normalised to before the
/// concat filter, which requires identical size, SAR, frame rate, pixel format, sample rate and channel layout.
/// Null members leave the corresponding property untouched.
/// </summary>
/// <param name="Width">Video width.</param>
/// <param name="Height">Video height.</param>
/// <param name="FrameRate">Video frame rate.</param>
/// <param name="PixelFormat">Video pixel format name, e.g. <c>yuv420p</c>.</param>
/// <param name="SampleRate">Audio sample rate.</param>
/// <param name="ChannelLayout">Audio channel layout name, e.g. <c>stereo</c> or <c>5.1</c>.</param>
public sealed record OrderedChapterLayout(
    int? Width,
    int? Height,
    double? FrameRate,
    string? PixelFormat,
    int? SampleRate,
    string? ChannelLayout)
{
    /// <summary>
    /// Builds the video normalisation filter chain, or an empty string when nothing is known.
    /// </summary>
    /// <returns>A comma-separated filter chain.</returns>
    public string BuildVideoFilters()
    {
        var filters = new System.Collections.Generic.List<string>();
        if (Width is > 0 && Height is > 0)
        {
            var w = Width.Value;
            var h = Height.Value;
            filters.Add(string.Create(CultureInfo.InvariantCulture, $"scale={w}:{h}:force_original_aspect_ratio=decrease"));
            filters.Add(string.Create(CultureInfo.InvariantCulture, $"pad={w}:{h}:(ow-iw)/2:(oh-ih)/2"));
        }

        if (filters.Count > 0)
        {
            filters.Add("setsar=1");
        }

        if (FrameRate is > 0)
        {
            filters.Add("fps=" + FormatFrameRate(FrameRate.Value));
        }

        if (!string.IsNullOrWhiteSpace(PixelFormat))
        {
            filters.Add("format=" + PixelFormat);
        }

        return string.Join(',', filters);
    }

    /// <summary>
    /// Builds the audio normalisation filter chain, or an empty string when nothing is known.
    /// </summary>
    /// <returns>A filter chain.</returns>
    public string BuildAudioFilters()
    {
        var options = new System.Collections.Generic.List<string>();
        if (SampleRate is > 0)
        {
            options.Add(string.Create(CultureInfo.InvariantCulture, $"sample_rates={SampleRate.Value}"));
        }

        if (!string.IsNullOrWhiteSpace(ChannelLayout))
        {
            options.Add("channel_layouts=" + ChannelLayout);
        }

        return options.Count == 0 ? string.Empty : "aformat=" + string.Join(':', options);
    }

    /// <summary>
    /// Formats a frame rate as an exact rational for the <c>fps</c> filter (23.976 becomes 24000/1001).
    /// </summary>
    /// <param name="fps">The frame rate.</param>
    /// <returns>The filter argument.</returns>
    public static string FormatFrameRate(double fps)
    {
        var ntsc = Math.Round(fps * 1001.0 / 1000.0);
        if (ntsc > 0 && Math.Abs(fps - (ntsc * 1000.0 / 1001.0)) < 0.005 && Math.Abs(fps - Math.Round(fps)) > 0.001)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{ntsc * 1000:0}/1001");
        }

        return Math.Abs(fps - Math.Round(fps)) < 0.001
            ? Math.Round(fps).ToString("0", CultureInfo.InvariantCulture)
            : fps.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
