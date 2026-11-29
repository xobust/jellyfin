using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Model.Entities;

namespace MediaBrowser.Controller.Streaming;

/// <summary>
/// Finds the subtitle stream of a linked file that corresponds to a subtitle stream of the main file, so the same
/// track can be stitched across the parts of an ordered edition.
/// </summary>
public static class OrderedChapterSubtitleMatcher
{
    /// <summary>
    /// Finds the best text subtitle stream among <paramref name="candidates"/> for <paramref name="wanted"/>.
    /// Streams must have the same language (or both none); the forced flag, title and default flag break ties in that order.
    /// </summary>
    /// <param name="wanted">The subtitle stream of the main file the user selected.</param>
    /// <param name="candidates">The streams of the linked file.</param>
    /// <returns>The matching stream, or null when the linked file has no equivalent track.</returns>
    public static MediaStream? FindMatch(MediaStream wanted, IEnumerable<MediaStream> candidates)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        ArgumentNullException.ThrowIfNull(candidates);

        return candidates
            .Where(c => c.Type == MediaStreamType.Subtitle
                        && c.IsTextSubtitleStream
                        && string.Equals(Normalize(c.Language), Normalize(wanted.Language), StringComparison.OrdinalIgnoreCase))
            .Select(c => (Stream: c, Score: Score(wanted, c)))
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Stream.Index)
            .Select(x => x.Stream)
            .FirstOrDefault();
    }

    private static int Score(MediaStream wanted, MediaStream candidate)
    {
        var score = 0;
        if (candidate.IsForced == wanted.IsForced)
        {
            score += 4;
        }

        if (!string.IsNullOrEmpty(wanted.Title) && string.Equals(candidate.Title, wanted.Title, StringComparison.OrdinalIgnoreCase))
        {
            score += 2;
        }

        if (candidate.IsDefault)
        {
            score += 1;
        }

        return score;
    }

    private static string Normalize(string? language)
        => string.IsNullOrWhiteSpace(language) || string.Equals(language, "und", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : language.Trim();
}
