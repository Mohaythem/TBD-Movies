using System;
using System.Collections.Generic;
using System.Linq;

namespace TBDMovies.Application.Services;

/// <summary>
/// Manages a non-repeating random pick session over a snapshot of candidate items.
/// Each call to <see cref="Next"/> returns a candidate not yet shown in the current cycle.
/// Once all candidates have been exhausted, the pool resets cleanly for a new cycle and
/// avoids immediately repeating the last shown item when more than one candidate exists.
/// </summary>
public sealed class RandomPickSession<T>
{
    private readonly T[] _candidates;
    private readonly Func<int, int> _nextIndex;
    private readonly List<int> _remainingIndices = new();
    private int _lastIndex = -1;

    public RandomPickSession(IReadOnlyList<T> candidates, Func<int, int>? nextIndex = null)
    {
        if (candidates is null)
        {
            throw new ArgumentNullException(nameof(candidates));
        }

        _candidates = candidates.ToArray();
        _nextIndex = nextIndex ?? Random.Shared.Next;
    }

    public int TotalCount => _candidates.Length;

    public bool HasCandidates => _candidates.Length > 0;

    public bool CanReroll => _candidates.Length > 1;

    public int RemainingCount => _remainingIndices.Count;

    public int ShownCount => _candidates.Length == 0 || CycleCount == 0
        ? 0
        : _candidates.Length - _remainingIndices.Count;

    public int CycleCount { get; private set; }

    public T? Current { get; private set; }

    public T? Next()
    {
        if (_candidates.Length == 0)
        {
            Current = default;
            return default;
        }

        var justReset = false;
        if (_remainingIndices.Count == 0)
        {
            for (var i = 0; i < _candidates.Length; i++)
            {
                _remainingIndices.Add(i);
            }

            CycleCount++;
            justReset = true;
        }

        var chosenPoolPosition = ChoosePoolPosition(justReset);
        var candidateIndex = _remainingIndices[chosenPoolPosition];
        _remainingIndices.RemoveAt(chosenPoolPosition);

        _lastIndex = candidateIndex;
        Current = _candidates[candidateIndex];
        return Current;
    }

    public void Reset()
    {
        _remainingIndices.Clear();
        _lastIndex = -1;
        CycleCount = 0;
        Current = default;
    }

    private int ChoosePoolPosition(bool justReset)
    {
        if (_remainingIndices.Count == 1)
        {
            return 0;
        }

        if (justReset && _lastIndex >= 0)
        {
            var eligiblePositions = new List<int>(_remainingIndices.Count - 1);
            for (var i = 0; i < _remainingIndices.Count; i++)
            {
                if (_remainingIndices[i] != _lastIndex)
                {
                    eligiblePositions.Add(i);
                }
            }

            if (eligiblePositions.Count > 0)
            {
                var pick = NormalizeIndex(_nextIndex(eligiblePositions.Count), eligiblePositions.Count);
                return eligiblePositions[pick];
            }
        }

        return NormalizeIndex(_nextIndex(_remainingIndices.Count), _remainingIndices.Count);
    }

    private static int NormalizeIndex(int rawIndex, int count)
    {
        if (count <= 1)
        {
            return 0;
        }

        var normalized = rawIndex % count;
        return normalized < 0 ? normalized + count : normalized;
    }
}

/// <summary>
/// Pure candidate-selection helpers for random pick flows across Library and My Lists.
/// </summary>
public static class RandomPickCandidates
{
    public static IReadOnlyList<T> SelectForLibrary<T>(
        IReadOnlyList<T> displayed,
        Func<T, bool> hasLocalFile,
        Func<T, bool> isWatched)
    {
        if (displayed is null)
        {
            throw new ArgumentNullException(nameof(displayed));
        }

        if (hasLocalFile is null)
        {
            throw new ArgumentNullException(nameof(hasLocalFile));
        }

        if (isWatched is null)
        {
            throw new ArgumentNullException(nameof(isWatched));
        }

        if (displayed.Count == 0)
        {
            return Array.Empty<T>();
        }

        var localItems = displayed.Where(hasLocalFile).ToArray();
        if (localItems.Length > 0)
        {
            var unwatchedLocal = localItems.Where(item => !isWatched(item)).ToArray();
            return unwatchedLocal.Length > 0 ? unwatchedLocal : localItems;
        }

        var unwatchedAny = displayed.Where(item => !isWatched(item)).ToArray();
        return unwatchedAny.Length > 0 ? unwatchedAny : displayed.ToArray();
    }

    public static IReadOnlyList<T> SelectForList<T>(
        IReadOnlyList<T> filteredItems,
        Func<T, bool> isWatched)
    {
        if (filteredItems is null)
        {
            throw new ArgumentNullException(nameof(filteredItems));
        }

        if (isWatched is null)
        {
            throw new ArgumentNullException(nameof(isWatched));
        }

        if (filteredItems.Count == 0)
        {
            return Array.Empty<T>();
        }

        return filteredItems.Where(item => !isWatched(item)).ToArray();
    }
}
