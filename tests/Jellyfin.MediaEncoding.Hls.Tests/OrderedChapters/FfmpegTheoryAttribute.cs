using System.Runtime.CompilerServices;
using Xunit;

namespace Jellyfin.MediaEncoding.Hls.Tests.OrderedChapters;

public sealed class FfmpegTheoryAttribute : TheoryAttribute
{
    public FfmpegTheoryAttribute(
        [CallerFilePath] string? sourceFilePath = null,
        [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (new FfmpegFactAttribute().Skip is { } skip)
        {
            Skip = skip;
        }
    }
}
