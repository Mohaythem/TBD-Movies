using System;
using System.Collections.Generic;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Library.Personal;

namespace TBDMovies.Application.Services;

/// <summary>
/// Chronological Watch Diary queries, rewatch logging, backdated watch-event editing,
/// and watch-event deletion backed by <see cref="IViewingActivityRepository" />.
/// </summary>
public sealed class WatchDiaryService
{
    private readonly IViewingActivityRepository _repository;
    private readonly Func<DateTimeOffset> _clock;

    public WatchDiaryService(IViewingActivityRepository repository, Func<DateTimeOffset>? clock = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public IReadOnlyList<WatchDiaryEntry> GetDiary(
        int? year = null,
        int? month = null,
        WatchEventMediaKind? kind = null,
        int limit = 500,
        int offset = 0)
    {
        if (month is < 1 or > 12)
            throw new ArgumentOutOfRangeException(nameof(month), "Month must be between 1 and 12.");
        if (year is < 1 or > 9999)
            throw new ArgumentOutOfRangeException(nameof(year), "Year must be between 1 and 9999.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        return _repository.ListWatchDiary(year, month, kind, limit, offset);
    }

    public IReadOnlyList<int> GetAvailableYears() => _repository.ListWatchDiaryYears();

    public WatchDiaryEntry LogRewatch(int movieId, DateTimeOffset watchedAt)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(movieId);
        return _repository.LogRewatch(movieId, watchedAt, _clock().ToUniversalTime());
    }

    public WatchDiaryEntry UpdateWatchEventDate(long eventId, DateTimeOffset newDate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(eventId);
        return _repository.UpdateWatchEventDate(eventId, newDate);
    }

    public WatchEventDeleteResult DeleteWatchEvent(long eventId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(eventId);
        return _repository.DeleteWatchEvent(eventId);
    }
}
