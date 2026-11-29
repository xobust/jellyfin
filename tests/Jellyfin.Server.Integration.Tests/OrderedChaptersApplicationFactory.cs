using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace Jellyfin.Server.Integration.Tests;

/// <summary>
/// Application factory that points the server at the ffmpeg found on PATH, for tests that really transcode.
/// </summary>
public sealed class OrderedChaptersApplicationFactory : JellyfinApplicationFactory
{
    public OrderedChaptersApplicationFactory()
        : base(Prepare())
    {
    }

    /// <summary>
    /// Gets the full path of an executable on PATH, or null.
    /// </summary>
    /// <param name="name">The executable name.</param>
    /// <returns>The path or null.</returns>
    public static string? FindExecutable(string name)
        => Environment.GetEnvironmentVariable("PATH")?
            .Split(Path.PathSeparator)
            .Select(dir => Path.Combine(dir, name))
            .FirstOrDefault(File.Exists);

    /// <inheritdoc />
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        // The base factory skips ffmpeg validation; this one needs a real, validated ffmpeg. In-memory values added
        // after the base configuration win, and unlike environment variables they do not leak into other fixtures.
        var ffmpeg = FindExecutable("ffmpeg");
        if (ffmpeg is not null)
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ffmpeg"] = ffmpeg,
                    ["ffmpeg:novalidation"] = "false"
                }));
        }
    }

    private static string Prepare()
    {
        return Path.Combine(Path.GetTempPath(), "jellyfin-test-data", "ordered-" + Guid.NewGuid().ToString("N"));
    }
}
