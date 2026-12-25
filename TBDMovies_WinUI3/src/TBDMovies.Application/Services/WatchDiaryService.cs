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
        var now = _clock().ToUniversalTime();
        ThrowIfFuture(watchedAt, now, nameof(watchedAt));
        return _repository.LogRewatch(movieId, watchedAt, now);
    }

    /// <summary>
    /// Edits a watch date. A date-only value (local midnight from a date picker) keeps the
    /// original local time-of-day. NOTE for Trakt sync: pushing only the new date adds a
    /// second Trakt play and the next history pull resurrects the old date locally. Use
    /// <see cref="UpdateWatchEventDateReturningPrevious"/> and remove the old play first —
    /// which needs a timestamped history/remove; the current Push*WatchedAsync(isWatched:
    /// false) sends a timestamp-less remove that deletes ALL plays, so until that plumbing
    /// exists a date edit must stay local-only rather than push the new date alone.
    /// </summary>
    public WatchDiaryEntry UpdateWatchEventDate(long eventId, DateTimeOffset newDate) =>
        UpdateWatchEventDateReturningPrevious(eventId, newDate).Entry;

    /// <inheritdoc cref="UpdateWatchEventDate"/>
    public WatchEventDateEditResult UpdateWatchEventDateReturningPrevious(long eventId, DateTimeOffset newDate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(eventId);
        ThrowIfFuture(newDate, _clock().ToUniversalTime(), nameof(newDate));
        return _repository.UpdateWatchEventDateReturningPrevious(eventId, newDate);
    }

    public WatchEventDeleteResult DeleteWatchEvent(long eventId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(eventId);
        return _repository.DeleteWatchEvent(eventId);
    }

    private static void ThrowIfFuture(DateTimeOffset value, DateTimeOffset now, string paramName)
    {
        // Small skew allowance so "today" from a picker/clock rounding is never rejected.
        if (value > now.AddMinutes(5))
            throw new ArgumentOutOfRangeException(paramName, "Watch date cannot be in the future.");
    }
}
