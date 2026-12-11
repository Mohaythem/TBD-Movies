using System;
using System.Collections.Generic;

namespace TBDMovies.Application.Dto;

public enum DuplicateGroupKind
{
    MultiFileMovie,
    MultiFileEpisode,
    SameExternalIdMovie,
    ExactBinaryMatch
}

public sealed record MediaFileStorageRow(
    int MediaFileId,
    string FilePath,
    string PathKey,
    long FileSizeBytes,
    string? Resolution,
    string? Codec,
    string? Source,
    bool IsPresent,
    int? MovieId,
    string? MovieTitle,
    string? MovieProvider,
    string? MovieExternalId,
    int? ShowId,
    string? ShowTitle,
    int? SeasonNumber,
    int? EpisodeNumber);

public sealed record StorageBreakdownBucket(
    string Key,
    string Label,
    long TotalBytes,
    int FileCount,
    double Percent);

public sealed record StorageLargestItem(
    string Kind,
    int ItemId,
    string Title,
    long TotalBytes,
    int FileCount);

public sealed record DuplicateFileCandidate(
    int? MediaFileId,
    string FilePath,
    long FileSizeBytes,
    string? Resolution,
    string? Codec,
    string? Source,
    bool IsRecommendedToKeep,
    bool IsPresent);

public sealed record DuplicateGroup(
    DuplicateGroupKind Kind,
    int? PrimaryItemId,
    string Title,
    long TotalBytes,
    long ReclaimableBytes,
    IReadOnlyList<DuplicateFileCandidate> Files);

public sealed record StorageAnalysisSummary(
    long TotalBytes,
    long MoviesBytes,
    long TvBytes,
    int TotalFileCount,
    int MovieFileCount,
    int TvFileCount,
    long ReclaimableDuplicateBytes,
    int DuplicateGroupCount,
    int DuplicateExtraFileCount,
    IReadOnlyList<StorageBreakdownBucket> ResolutionBreakdown,
    IReadOnlyList<StorageBreakdownBucket> DriveBreakdown,
    IReadOnlyList<StorageLargestItem> LargestItems)
{
    public static StorageAnalysisSummary Empty { get; } = new(
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        Array.Empty<StorageBreakdownBucket>(),
        Array.Empty<StorageBreakdownBucket>(),
        Array.Empty<StorageLargestItem>());
}
