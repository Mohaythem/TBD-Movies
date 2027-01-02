namespace TBDMovies.Domain.Media;

/// <summary>
/// A subtitle file detected on the local filesystem associated with a media file.
/// </summary>
public sealed record DetectedSubtitle(
    string FilePath,
    string FileName,
    string Extension,
    string LanguageCode,
    string LanguageName,
    bool IsForced = false,
    bool IsSdh = false,
    // Audit 2026-12-27 S9: duplicate ordinal (Movie.2.ar.srt -> 2, primary -> 0)
    // computed at discovery time against the media stem, so a title number
    // (Apollo.13.ar.srt) is never mistaken for an ordinal. Null = unknown
    // (constructed outside discovery); ordering then falls back to parsing
    // the file name alone.
    int? DuplicateOrdinal = null);
