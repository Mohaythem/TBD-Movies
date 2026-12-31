using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Subtitles;
using TBDMovies.Domain.Core.Safety;
using TBDMovies.FileSystem.Safety;

namespace TBDMovies.FileSystem.Subtitles;

/// <summary>
/// Service for extracting subtitle archives, normalizing Arabic and other encodings to UTF-8 without BOM,
/// and atomically saving subtitles directly beside target media files.
/// </summary>
public sealed partial class SubtitleDownloadService : ISubtitleDownloadService
{
        public const int MaxSubtitleBytes = 10 * 1024 * 1024;
    public const int MaxArchiveEntries = 200;

    private static readonly string[] PreferredSubtitleExtensions = [".srt", ".ass", ".ssa", ".vtt", ".sub"];

    private static readonly HashSet<string> AllowedExtensions = new(PreferredSubtitleExtensions, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ReservedDosNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    [GeneratedRegex("^[a-z0-9]{2,8}(?:[-_][a-z0-9]{2,8})?$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeLanguageCodeRegex();

    static SubtitleDownloadService()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
        catch
        {
            // Ignore if already registered
        }
    }

    public async Task<string> SaveSubtitleAsync(
        byte[] archiveBytes,
        string mediaFilePath,
        string languageCode,
        CancellationToken ct = default,
        int? season = null,
        int? episode = null)
    {
        // B4-M8: the sync prologue (reparse stats, Directory.Exists, zip extraction,
        // normalization) ran on the caller's UI thread; a sleeping NAS froze the
        // window and cancellation could not interrupt a blocked stat.
        return await Task.Run(
            () => SaveSubtitleCoreAsync(archiveBytes, mediaFilePath, languageCode, ct, season, episode),
            ct).ConfigureAwait(false);
    }

    private async Task<string> SaveSubtitleCoreAsync(
        byte[] archiveBytes,
        string mediaFilePath,
        string languageCode,
        CancellationToken ct,
        int? season,
        int? episode)
    {
        ArgumentNullException.ThrowIfNull(archiveBytes);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaFilePath);

        if (!Path.IsPathFullyQualified(mediaFilePath))
        {
            throw new UnsafePathException("Target media file path must be an absolute path.");
        }

        ct.ThrowIfCancellationRequested();

        var canonicalMediaPath = Path.GetFullPath(mediaFilePath);
        PathPolicy.AssertNoReparseComponents(canonicalMediaPath);

        var targetDir = Path.GetDirectoryName(canonicalMediaPath);
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
        {
            throw new DirectoryNotFoundException("Target media directory does not exist.");
        }

        PathPolicy.AssertNoReparseComponents(targetDir);

        // B4-H2: callers that cannot pass season/episode (season batch download)
        // still get episode matching from the media file name itself.
        if (season is null || episode is null)
        {
            var (fileSeason, fileEpisode) = ParseSeasonEpisode(Path.GetFileName(canonicalMediaPath));
            season ??= fileSeason;
            episode ??= fileEpisode;
        }

        var (rawContentBytes, extension) = ExtractSubtitleEntry(archiveBytes, languageCode, season, episode);
        // B4-M2: never save an empty/HTML/error payload as a successful subtitle.
        ValidateSubtitleContent(rawContentBytes, extension);
        var normalizedBytes = NormalizeEncoding(rawContentBytes, languageCode, extension);

        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // Audit 2026-12-29 D: embedding the media stem overflowed the
        // 255-char component limit for long movie names (the write then
        // failed before any candidate was tried), and the name did not match
        // the stale-temp pattern, so a crash-orphaned temp was never
        // surfaced. Same short fixed shape as SafeTransferEngine temps.
        var tempPath = Path.Combine(targetDir, $".tbdmovies-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(tempPath, normalizedBytes, ct).ConfigureAwait(false);

            for (var attempt = 1; attempt <= 1000; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var candidatePath = GenerateSubtitlePath(canonicalMediaPath, languageCode, extension, attempt == 1 ? null : attempt);
                var canonicalTargetPath = Path.GetFullPath(candidatePath);

                var resolvedTargetDir = Path.GetDirectoryName(canonicalTargetPath);
                if (string.IsNullOrWhiteSpace(resolvedTargetDir) ||
                    !string.Equals(
                        Path.TrimEndingDirectorySeparator(resolvedTargetDir),
                        Path.TrimEndingDirectorySeparator(targetDir),
                        pathComparison))
                {
                    throw new UnsafePathException("Subtitle destination escaped target media directory.");
                }

                // Audit 2026-12-29 D: a dangling symlink at the candidate name
                // is invisible to File.Exists, so the move below threw and the
                // catch filter (also File.Exists) let it abort the whole
                // download instead of advancing to the next index. A reparse
                // candidate is a taken slot, never a target.
                if (File.Exists(canonicalTargetPath) || Directory.Exists(canonicalTargetPath) ||
                    PathSafetyGuards.IsReparsePoint(canonicalTargetPath))
                {
                    continue;
                }

                PathPolicy.AssertNoReparseComponents(canonicalTargetPath);
                try
                {
                    File.Move(tempPath, canonicalTargetPath, overwrite: false);
                    return canonicalTargetPath;
                }
                catch (IOException) when (File.Exists(canonicalTargetPath) ||
                                          PathSafetyGuards.IsReparsePoint(canonicalTargetPath))
                {
                    // Another concurrent download claimed this slot; advance to the next unique index.
                }
            }

            throw new IOException("Unable to allocate a unique subtitle filename after 1000 attempts.");
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best effort cleanup of temp file
                }
            }
        }
    }

    /// <summary>
    /// Extracts the best supported subtitle entry (.srt, .ass, .ssa, .vtt, .sub) from the provided zip archive bytes
    /// with strict archive and uncompressed size caps. If the bytes are not a zip archive, treats them as raw subtitle bytes.
    /// </summary>
    public static (byte[] ContentBytes, string Extension) ExtractSubtitleEntry(byte[] archiveBytes)
        => ExtractSubtitleEntry(archiveBytes, languageCode: null, season: null, episode: null);

    /// <summary>
    /// B4-H2: multi-subtitle archives (season packs, multi-language, forced+full)
    /// must not silently attach the first .srt in zip order. Entries are scored by
    /// season/episode match, language match, forced/SDH qualifiers and extension
    /// preference; entries for a different episode are excluded, and a tie between
    /// distinct contents is rejected so the user can pick another candidate instead
    /// of getting the wrong episode/language saved as success.
    /// </summary>
    public static (byte[] ContentBytes, string Extension) ExtractSubtitleEntry(
        byte[] archiveBytes,
        string? languageCode,
        int? season,
        int? episode)
    {
        ArgumentNullException.ThrowIfNull(archiveBytes);

        if (archiveBytes.Length > SubtitleTransferLimits.MaxArchiveBytes)
        {
            throw new InvalidDataException($"Subtitle archive exceeds maximum allowed size of {SubtitleTransferLimits.MaxArchiveBytes} bytes.");
        }

        if (IsZipArchive(archiveBytes))
        {
            using var ms = new MemoryStream(archiveBytes, writable: false);
            using var archive = new ZipArchive(ms, ZipArchiveMode.Read);

            if (archive.Entries.Count > MaxArchiveEntries)
            {
                throw new InvalidDataException($"Subtitle archive contains {archive.Entries.Count} entries, exceeding the maximum of {MaxArchiveEntries}.");
            }

            var candidateEntries = archive.Entries
                .Where(e => !e.FullName.StartsWith("__MACOSX", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(e.Name) &&
                            AllowedExtensions.Contains(Path.GetExtension(e.Name).ToLowerInvariant()))
                .ToList();

            if (candidateEntries.Count == 0)
            {
                throw new InvalidOperationException("No supported subtitle entry (.srt, .ass, .ssa, .vtt, .sub) found in the downloaded archive.");
            }

            var scored = candidateEntries
                .Select(e => (Entry: e, Score: ScoreArchiveEntry(e.FullName, languageCode, season, episode)))
                .Where(s => s.Score is not null)
                .OrderByDescending(s => s.Score!.Value)
                .ToList();

            if (scored.Count == 0)
            {
                throw new InvalidOperationException(
                    season.HasValue && episode.HasValue
                        ? $"The downloaded archive contains no subtitle for S{season.Value:D2}E{episode.Value:D2}."
                        : "No supported subtitle entry (.srt, .ass, .ssa, .vtt, .sub) found in the downloaded archive.");
            }

            var topScore = scored[0].Score!.Value;
            var tied = scored.Where(s => s.Score!.Value == topScore).Select(s => s.Entry).ToList();

            byte[]? chosenBytes = null;
            string? chosenExt = null;
            foreach (var entry in tied)
            {
                if (entry.Length > MaxSubtitleBytes)
                {
                    throw new InvalidDataException($"Subtitle entry exceeds maximum allowed uncompressed size of {MaxSubtitleBytes} bytes.");
                }

                using var entryStream = entry.Open();
                var bytes = ReadBoundedBytes(entryStream, MaxSubtitleBytes);
                if (chosenBytes is null)
                {
                    chosenBytes = bytes;
                    chosenExt = Path.GetExtension(entry.Name).ToLowerInvariant();
                }
                else if (!bytes.AsSpan().SequenceEqual(chosenBytes))
                {
                    throw new InvalidOperationException(
                        "The downloaded archive contains several equally matching subtitles; " +
                        "refusing to guess which one belongs to this title. Try another result.");
                }
            }

            return (chosenBytes!, chosenExt!);
        }

        if (archiveBytes.Length > MaxSubtitleBytes)
        {
            throw new InvalidDataException($"Subtitle content exceeds maximum allowed size of {MaxSubtitleBytes} bytes.");
        }

        return (archiveBytes, ".srt");
    }

    private static readonly HashSet<string> KnownLanguageTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "ar", "ara", "arabic", "en", "eng", "english", "fr", "fra", "fre", "french",
        "de", "deu", "ger", "german", "es", "spa", "spanish", "it", "ita", "italian",
        "pt", "por", "portuguese", "ru", "rus", "russian", "ja", "jpn", "japanese",
        "ko", "kor", "korean", "zh", "chi", "zho", "chinese", "hi", "hin", "hindi",
        "tr", "tur", "turkish", "nl", "nld", "dut", "dutch", "pl", "pol", "polish",
        "sv", "swe", "swedish", "da", "dan", "danish", "no", "nor", "norwegian",
        "fi", "fin", "finnish", "cs", "ces", "cze", "czech", "el", "ell", "gre", "greek",
        "he", "heb", "hebrew", "id", "ind", "indonesian", "ms", "msa", "may", "malay",
        "th", "tha", "thai", "vi", "vie", "vietnamese", "uk", "ukr", "ukrainian",
        "fa", "fas", "per", "persian", "ur", "urd", "urdu"
    };

    private static string CanonicalLanguageToken(string token) => token.ToLowerInvariant() switch
    {
        "ara" or "arabic" => "ar",
        "eng" or "english" => "en",
        "fra" or "fre" or "french" => "fr",
        "deu" or "ger" or "german" => "de",
        "spa" or "spanish" => "es",
        "ita" or "italian" => "it",
        "por" or "portuguese" => "pt",
        "rus" or "russian" => "ru",
        "jpn" or "japanese" => "ja",
        "kor" or "korean" => "ko",
        "chi" or "zho" or "chinese" => "zh",
        var other => other
    };

    internal static (int? Season, int? Episode) ParseSeasonEpisode(string? name)
    {
        var (season, episodes) = ParseSeasonEpisodes(name);
        return episodes.Count > 0 ? (season, episodes[0]) : (null, null);
    }

    /// <summary>
    /// D-A19: like <see cref="ParseSeasonEpisode"/> but returns every episode
    /// the name covers. Handles the common pack spellings the old regex
    /// missed — a version suffix (S01E06v2), the EP form (S01EP06), and
    /// multi-episode files (S01E05E06, S01E05-E06). Missing these meant a
    /// wrong-episode entry parsed as "no S/E" (plausible, scored low) and
    /// could be saved as the requested episode's subtitle.
    /// </summary>
    internal static (int? Season, IReadOnlyList<int> Episodes) ParseSeasonEpisodes(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return (null, Array.Empty<int>());
        }

        // Audit 2026-12-29 D: \b before S never matches after '_' (both are
        // word characters), so "Show_S01E05.srt" parsed as carrying no S/E at
        // all — a wrong-episode entry in a season pack then scored as
        // plausible instead of being excluded. Use the same
        // not-after-a-letter-or-digit boundary as the discovery parser.
        var match = Regex.Match(
            name,
            @"(?i)(?<![A-Za-z0-9])S(\d{1,3})[ ._-]*EP?(\d{1,4})((?:[ ._-]*EP?\d{1,4})*)(?:v\d+)?(?!\d)");
        if (match.Success && int.TryParse(match.Groups[1].Value, out var season))
        {
            var episodes = new List<int>();
            if (int.TryParse(match.Groups[2].Value, out var first))
            {
                episodes.Add(first);
            }

            foreach (Match extra in Regex.Matches(match.Groups[3].Value, @"(?i)EP?(\d{1,4})"))
            {
                if (int.TryParse(extra.Groups[1].Value, out var episode) && !episodes.Contains(episode))
                {
                    episodes.Add(episode);
                }
            }

            return episodes.Count > 0 ? (season, episodes) : (null, Array.Empty<int>());
        }

        match = Regex.Match(name, @"(?i)(?<![A-Za-z0-9])(\d{1,2})x(\d{1,3})(?:v\d+)?(?!\d)");
        return match.Success
            && int.TryParse(match.Groups[1].Value, out var nxSeason)
            && int.TryParse(match.Groups[2].Value, out var nxEpisode)
            ? (nxSeason, new[] { nxEpisode })
            : (null, Array.Empty<int>());
    }

    /// <summary>Null score = entry is for a different episode and must be excluded.</summary>
    internal static int? ScoreArchiveEntry(string entryName, string? languageCode, int? season, int? episode)
    {
        var ext = Path.GetExtension(entryName).ToLowerInvariant();
        var extRank = Array.IndexOf(PreferredSubtitleExtensions, ext);
        var score = extRank >= 0 ? (PreferredSubtitleExtensions.Length - extRank) * 2 : 0;

        // D-A18: entryName is the full archive path — season packs commonly
        // carry the episode/language in folder names (S01E05/sub.srt,
        // Arabic/sub.srt). The file name's own S/E wins when present; the
        // folder path is the fallback.
        var fileName = entryName.Replace('\\', '/').Split('/')[^1];
        var (entrySeason, entryEpisodes) = ParseSeasonEpisodes(fileName);
        if (!entrySeason.HasValue)
        {
            (entrySeason, entryEpisodes) = ParseSeasonEpisodes(entryName);
        }

        if (season.HasValue && episode.HasValue)
        {
            if (entrySeason.HasValue && entryEpisodes.Count > 0)
            {
                if (entrySeason.Value != season.Value || !entryEpisodes.Contains(episode.Value))
                {
                    return null;
                }
                score += 100;
            }
            // No S/E in the name or folders: plausible (single-episode
            // archive), scored below an exact match but not excluded.
        }

        var withoutExtension = ext.Length > 0 && entryName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
            ? entryName[..^ext.Length]
            : entryName;
        var tokens = withoutExtension
            .Split(['.', '_', '-', ' ', '[', ']', '(', ')', '/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var wantedLanguage = string.IsNullOrWhiteSpace(languageCode)
            ? null
            : CanonicalLanguageToken(NormalizeLanguageCode(languageCode));

        var languageMatched = false;
        var languageMismatched = false;
        foreach (var token in tokens)
        {
            if (KnownLanguageTokens.Contains(token))
            {
                if (wantedLanguage is not null
                    && string.Equals(CanonicalLanguageToken(token), wantedLanguage, StringComparison.OrdinalIgnoreCase))
                {
                    languageMatched = true;
                }
                else if (wantedLanguage is not null)
                {
                    languageMismatched = true;
                }
            }
            else if (token.Equals("forced", StringComparison.OrdinalIgnoreCase))
            {
                // Forced subtitles cover only foreign-language dialogue; the full
                // track is what a download for this language means.
                score -= 15;
            }
            else if (token.Equals("sdh", StringComparison.OrdinalIgnoreCase)
                     || token.Equals("hi", StringComparison.OrdinalIgnoreCase))
            {
                score -= 2;
            }
        }

        if (languageMatched)
        {
            score += 40;
        }
        else if (languageMismatched)
        {
            score -= 40;
        }

        return score;
    }

    /// <summary>
    /// B4-M2: reject payloads that are obviously not subtitles — empty/whitespace,
    /// an HTML error page, or a JSON error body — before they are saved under the
    /// canonical name and reported as success (an empty primary then shadows later
    /// good duplicates). Binary VobSub (.sub) is exempt from text checks.
    /// </summary>
    public static void ValidateSubtitleContent(byte[] contentBytes, string? extension)
    {
        ArgumentNullException.ThrowIfNull(contentBytes);

        if (string.Equals(extension, ".sub", StringComparison.OrdinalIgnoreCase))
        {
            if (contentBytes.Length == 0)
            {
                throw new InvalidDataException("Downloaded subtitle is empty.");
            }
            return;
        }

        // Decode leniently for sniffing only; NormalizeEncoding owns real decoding.
        var text = DecodeForSniffing(contentBytes).TrimStart('\uFEFF').Trim();
        if (text.Length == 0)
        {
            throw new InvalidDataException("Downloaded subtitle is empty.");
        }

        if (text.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase)
            || (text.StartsWith('{') && text.Contains("\"error\"", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("Downloaded content is not a subtitle file.");
        }
    }

    private static string DecodeForSniffing(byte[] contentBytes)
    {
        if (TryDecodeUnicode(contentBytes, out var unicodeText))
        {
            return unicodeText;
        }

        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(contentBytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(contentBytes);
        }
    }

    /// <summary>
    /// B4-M1: UTF-16/32 subtitles (BOM, or the tell-tale null-byte pattern when the
    /// BOM is missing) must decode as Unicode, not fall into the Windows-1256/Latin1
    /// fallback and come out as mojibake with embedded nulls.
    /// </summary>
    private static bool TryDecodeUnicode(byte[] contentBytes, out string text)
    {
        text = string.Empty;
        if (contentBytes.Length >= 4)
        {
            // UTF-32 LE/BE BOMs (check before UTF-16 LE, whose BOM prefixes UTF-32 LE).
            if (contentBytes[0] == 0xFF && contentBytes[1] == 0xFE && contentBytes[2] == 0x00 && contentBytes[3] == 0x00)
            {
                text = Encoding.UTF32.GetString(contentBytes);
                return true;
            }
            if (contentBytes[0] == 0x00 && contentBytes[1] == 0x00 && contentBytes[2] == 0xFE && contentBytes[3] == 0xFF)
            {
                text = new UTF32Encoding(bigEndian: true, byteOrderMark: true).GetString(contentBytes);
                return true;
            }
        }

        if (contentBytes.Length >= 2)
        {
            if (contentBytes[0] == 0xFF && contentBytes[1] == 0xFE)
            {
                text = Encoding.Unicode.GetString(contentBytes);
                return true;
            }
            if (contentBytes[0] == 0xFE && contentBytes[1] == 0xFF)
            {
                text = Encoding.BigEndianUnicode.GetString(contentBytes);
                return true;
            }
        }

        // BOM-less UTF-16: ASCII-heavy subtitle text has a null in every other byte.
        var sample = Math.Min(contentBytes.Length, 512);
        if (sample >= 16)
        {
            var evenNulls = 0;
            var oddNulls = 0;
            for (var i = 0; i < sample; i++)
            {
                if (contentBytes[i] != 0) continue;
                if (i % 2 == 0) evenNulls++; else oddNulls++;
            }

            var pairs = sample / 2;
            if (oddNulls > pairs / 3 && evenNulls == 0)
            {
                text = Encoding.Unicode.GetString(contentBytes);
                return true;
            }
            if (evenNulls > pairs / 3 && oddNulls == 0)
            {
                text = Encoding.BigEndianUnicode.GetString(contentBytes);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Checks if valid UTF-8. If not, decodes via Windows-1256 (for Arabic) or Latin1, and re-encodes to UTF-8 without BOM.
    /// Also strips UTF-8 BOM if present.
    /// </summary>
    public static byte[] NormalizeEncoding(byte[] contentBytes, string languageCode)
        => NormalizeEncoding(contentBytes, languageCode, extension: null);

    public static byte[] NormalizeEncoding(byte[] contentBytes, string languageCode, string? extension)
    {
        ArgumentNullException.ThrowIfNull(contentBytes);

        if (contentBytes.Length > MaxSubtitleBytes)
        {
            throw new InvalidDataException($"Subtitle content exceeds maximum allowed size of {MaxSubtitleBytes} bytes.");
        }

        if (contentBytes.Length == 0)
        {
            return [];
        }

        // B4-M1: binary VobSub .sub must pass through byte-for-byte; text
        // normalization expanded every byte above 127 and corrupted it.
        if (string.Equals(extension, ".sub", StringComparison.OrdinalIgnoreCase))
        {
            return contentBytes;
        }

        bool isArabic = string.Equals(languageCode?.Trim(), "ar", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(languageCode?.Trim(), "ara", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(languageCode?.Trim(), "arabic", StringComparison.OrdinalIgnoreCase);

        string text;
        if (TryDecodeUnicode(contentBytes, out var unicodeText))
        {
            text = unicodeText;
        }
        else
        {
            var utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            try
            {
                text = utf8Strict.GetString(contentBytes);
            }
            catch (DecoderFallbackException)
            {
                if (isArabic)
                {
                    var win1256 = CodePagesEncodingProvider.Instance.GetEncoding(1256) ?? Encoding.GetEncoding(1256);
                    text = win1256.GetString(contentBytes);
                }
                else
                {
                    text = Encoding.Latin1.GetString(contentBytes);
                }
            }
        }

        // Strip BOM if present
        text = text.TrimStart('\uFEFF');

        // Re-encode to UTF-8 without BOM
        var utf8WithoutBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        return utf8WithoutBom.GetBytes(text);
    }

    /// <summary>
    /// Generates a standardized subtitle file path: {videoBaseName}.{lang}.{ext}
    /// </summary>
    public static string GenerateSubtitlePath(string mediaFilePath, string languageCode, string extension = ".srt") =>
        GenerateSubtitlePath(mediaFilePath, languageCode, extension, duplicateIndex: null);

    private static string GenerateSubtitlePath(string mediaFilePath, string languageCode, string extension, int? duplicateIndex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaFilePath);

        var ext = (extension ?? ".srt").Trim().ToLowerInvariant();
        if (!ext.StartsWith('.'))
        {
            ext = $".{ext}";
        }

        if (!AllowedExtensions.Contains(ext))
        {
            throw new ArgumentException($"Unsupported subtitle extension '{extension}'.", nameof(extension));
        }

        var langCode = NormalizeLanguageCode(languageCode);

        // Preserve directory separator style of the input path so cross-platform path formatting tests
        // (including Windows drive paths run on Linux) produce exact beside-file paths without mangling.
        var lastBackslash = mediaFilePath.LastIndexOf('\\');
        var lastSlash = mediaFilePath.LastIndexOf('/');
        var lastSep = Math.Max(lastBackslash, lastSlash);

        string dir;
        string fileName;
        char separator;
        if (lastSep >= 0)
        {
            separator = mediaFilePath[lastSep];
            dir = mediaFilePath[..lastSep];
            fileName = mediaFilePath[(lastSep + 1)..];
        }
        else
        {
            separator = Path.DirectorySeparatorChar;
            dir = string.Empty;
            fileName = mediaFilePath;
        }

        var videoBaseName = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(videoBaseName))
        {
            throw new ArgumentException("Media file path must include a valid file name.", nameof(mediaFilePath));
        }

        var subtitleFileName = duplicateIndex is > 1
            ? $"{videoBaseName}.{duplicateIndex.Value}.{langCode}{ext}"
            : $"{videoBaseName}.{langCode}{ext}";
        if (lastSep == 0)
        {
            return $"{separator}{subtitleFileName}";
        }

        if (string.IsNullOrEmpty(dir))
        {
            return subtitleFileName;
        }

        return $"{dir}{separator}{subtitleFileName}";
    }

    public static string NormalizeLanguageCode(string? rawLang)
    {
        if (string.IsNullOrWhiteSpace(rawLang))
        {
            return "sub";
        }

        var lower = rawLang.Trim().ToLowerInvariant();
        if (lower is "ar" or "ara" or "arabic")
        {
            return "ar";
        }
        if (lower is "en" or "eng" or "english")
        {
            return "en";
        }

        if (lower.Length <= 15 &&
            SafeLanguageCodeRegex().IsMatch(lower) &&
            !ReservedDosNames.Contains(lower))
        {
            return lower;
        }

        return "sub";
    }

    private static byte[] ReadBoundedBytes(Stream stream, int maxBytes)
    {
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var totalRead = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            totalRead += read;
            if (totalRead > maxBytes)
            {
                throw new InvalidDataException($"Extracted subtitle exceeds maximum allowed size of {maxBytes} bytes.");
            }
            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static bool IsZipArchive(byte[] bytes)
    {
        if (bytes.Length < 4) return false;
        // Check zip signatures: PK\x03\x04 or PK\x05\x06 or PK\x07\x08
        return bytes[0] == 0x50 && bytes[1] == 0x4B &&
               ((bytes[2] == 0x03 && bytes[3] == 0x04) ||
                (bytes[2] == 0x05 && bytes[3] == 0x06) ||
                (bytes[2] == 0x07 && bytes[3] == 0x08));
    }
}
