using System.Collections.Generic;

namespace Jellyfin.MediaEncoding.Keyframes.Matroska.Models;

/// <summary>
/// A Matroska edition entry with its chapter atoms. <c>Name</c> is the first <c>EditionString</c> of its
/// <c>EditionDisplay</c>, empty when the muxer wrote none.
/// </summary>
public sealed record MatroskaEdition(
    ulong EditionUid,
    bool IsOrdered,
    bool IsDefault,
    bool IsHidden,
    IReadOnlyList<MatroskaChapter> Chapters,
    string Name = "");
