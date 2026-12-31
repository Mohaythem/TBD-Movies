using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Configuration;
using TBDMovies.Application.Diagnostics;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Playback;

namespace TBDMovies.Application.Playback;

public sealed record PlaybackMediaTarget(
    int MediaFileId,
    string FilePath,
    double? TotalDurationSeconds,
    bool IsMovie,
    int? MovieId = null,
    int? MovieTmdbId = null,
    string? MovieTitle = null,
    int? MovieYear = null,
    int? EpisodeId = null,
    int? ShowTmdbId = null,
    string? ShowTitle = null,
    int? ShowYear = null,
    int? SeasonNumber = null,
    int? EpisodeNumber = null,
    string? EpisodeTitle = null,
    string? SubtitleFilePath = null);

public sealed record PlaybackEndedSnapshot(
    int MediaFileId,
    double FinalPositionSeconds,
    double? DurationSeconds,
    double CompletionPercent,
    bool QualifiedAsWatched,
    bool IsNaturalExit);

public sealed record UpNextEpisodeCandidate(
    int EpisodeId,
    int SeasonNumber,
    int EpisodeNumber,
    bool HasLocalFile,
    bool IsFileMissing);

public sealed class PlaybackTrackingService
{
    // Derived from the entry (UI) assembly so it tracks the csproj version instead of
    // drifting as a hand-bumped literal; same pattern as TraktRequestHeaders.
    private static readonly string ScrobbleAppVersion =
        Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0";

    private sealed record ActivePlaybackSession(
        Guid SessionId,
        PlaybackMediaTarget Target,
        double StartPosition,
        double CurrentPosition,
        double? Duration,
        bool IsPaused,
        DateTimeOffset StartedAt,
        // D-A16: stamped when LaunchAndTrackAsync returns (player process
        // started). Launch prep (NAS File.Exists, MPC INI/registry, cold
        // start) happens between StartedAt and here and must not eat the
        // instant-exit window.
        DateTimeOffset? LaunchedAt = null);

    private readonly IPlayerProcessLauncher _launcher;
    private readonly ISettingsRepository? _settingsRepository;
    private readonly Func<ITraktDataClient?>? _getTraktData;
    private readonly Func<ITraktAuthService?>? _getTraktAuth;
    private readonly Func<string?>? _getTraktClientId;
    private readonly IPersonalLibraryRepository? _personalLibraryRepository;
    private readonly IWatchHistoryRepository? _watchHistoryRepository;
    private readonly IViewingActivityRepository? _viewingActivityRepository;
    private readonly Func<string, string, int?, int?, string?>? _resolvePreferredSubtitlePath;
    private readonly Func<DateTimeOffset> _clock;

    private ActivePlaybackSession? _activeSession;
    private PlaybackEndedSnapshot? _lastPlaybackEnded;
    private readonly object _sessionLock = new();
    private readonly HashSet<Guid> _stoppedSessionIds = [];
    private readonly Queue<Guid> _stoppedOrder = new();
    private readonly SemaphoreSlim _startPlaybackGate = new(1, 1);
    private readonly SemaphoreSlim _scrobbleGate = new(1, 1);
    private readonly HashSet<Guid> _endedSessionIds = [];
    private readonly Queue<Guid> _endedOrder = new();
    private readonly object _scrobbleChainLock = new();
    private Task _scrobbleChain = Task.CompletedTask;
    // A-M8: completes once the in-flight exit handler has persisted/cleared progress.
    // A new StartPlayback awaits it before reading the resume point, so a delayed
    // exit save/clear can never land on top of the new session's progress.
    private Task _exitPersistTask = Task.CompletedTask;

    private void MarkSessionEnded(Guid id)
    {
        lock (_sessionLock)
        {
            if (_endedSessionIds.Add(id))
            {
                _endedOrder.Enqueue(id);
                while (_endedOrder.Count > 32)
                {
                    _endedSessionIds.Remove(_endedOrder.Dequeue());
                }
            }
        }
    }

    private bool HasSessionEnded(Guid id)
    {
        lock (_sessionLock)
        {
            return _endedSessionIds.Contains(id);
        }
    }

    private void MarkSessionStopped(Guid id)
    {
        lock (_sessionLock)
        {
            // A-L9: only enqueue on first add, else eviction can drop an id whose
            // duplicate is still queued.
            if (_stoppedSessionIds.Add(id))
            {
                _stoppedOrder.Enqueue(id);
                while (_stoppedOrder.Count > 32)
                {
                    var oldest = _stoppedOrder.Dequeue();
                    _stoppedSessionIds.Remove(oldest);
                }
            }
        }
    }

    public event EventHandler<PlaybackMediaTarget>? PlaybackStarted;
    public event EventHandler<int>? PlaybackEnded;

    public PlaybackEndedSnapshot? LastPlaybackEnded
    {
        get
        {
            lock (_sessionLock)
            {
                return _lastPlaybackEnded;
            }
        }
    }

    public bool ShouldOfferUpNext(int mediaFileId)
    {
        if (mediaFileId <= 0) return false;
        lock (_sessionLock)
        {
            return _lastPlaybackEnded is { IsNaturalExit: true, QualifiedAsWatched: true } snapshot
                && snapshot.MediaFileId == mediaFileId;
        }
    }

    public static UpNextEpisodeCandidate? FindNextLocalEpisode(
        IReadOnlyList<UpNextEpisodeCandidate> episodes,
        int finishedSeasonNumber,
        int finishedEpisodeNumber)
    {
        if (episodes is null || episodes.Count == 0) return null;

        UpNextEpisodeCandidate? best = null;
        foreach (var candidate in episodes)
        {
            // A-L6: skip null/invalid rows instead of NRE-ing or offering id <= 0.
            if (candidate is null || candidate.EpisodeId <= 0
                || !candidate.HasLocalFile || candidate.IsFileMissing)
            {
                continue;
            }

            if (finishedSeasonNumber > 0 && candidate.SeasonNumber <= 0)
            {
                continue;
            }

            var isAfter = candidate.SeasonNumber > finishedSeasonNumber
                || (candidate.SeasonNumber == finishedSeasonNumber && candidate.EpisodeNumber > finishedEpisodeNumber);
            if (!isAfter)
            {
                continue;
            }

            if (best is null
                || candidate.SeasonNumber < best.SeasonNumber
                || (candidate.SeasonNumber == best.SeasonNumber && candidate.EpisodeNumber < best.EpisodeNumber)
                // Deterministic pick among duplicate files for the same episode.
                || (candidate.SeasonNumber == best.SeasonNumber
                    && candidate.EpisodeNumber == best.EpisodeNumber
                    && candidate.EpisodeId < best.EpisodeId))
            {
                best = candidate;
            }
        }

        return best;
    }

    public bool IsTrackingActive
    {
        get
        {
            lock (_sessionLock)
            {
                return _activeSession is not null;
            }
        }
    }

    public PlaybackTrackingService(
        IPlayerProcessLauncher launcher,
        ISettingsRepository? settingsRepository = null,
        ITraktDataClient? traktDataClient = null,
        ITraktAuthService? traktAuthService = null,
        string? traktClientId = null,
        IPersonalLibraryRepository? personalLibraryRepository = null,
        IWatchHistoryRepository? watchHistoryRepository = null,
        Func<DateTimeOffset>? clock = null,
        Func<ITraktDataClient?>? getTraktData = null,
        Func<ITraktAuthService?>? getTraktAuth = null,
        Func<string?>? getTraktClientId = null,
        IViewingActivityRepository? viewingActivityRepository = null,
        Func<string, string, int?, int?, string?>? resolvePreferredSubtitlePath = null)
    {
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _settingsRepository = settingsRepository;
        _getTraktData = getTraktData ?? (() => traktDataClient);
        _getTraktAuth = getTraktAuth ?? (() => traktAuthService);
        _getTraktClientId = getTraktClientId ?? (() => traktClientId);
        _personalLibraryRepository = personalLibraryRepository;
        _watchHistoryRepository = watchHistoryRepository;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _viewingActivityRepository = viewingActivityRepository;
        _resolvePreferredSubtitlePath = resolvePreferredSubtitlePath;
    }

    public async Task<bool> StartPlaybackAsync(
        PlaybackMediaTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);

        await _startPlaybackGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A-M8: never read/save progress while a previous exit handler is still
            // persisting; its delayed save/clear must land before this session starts.
            Task exitPersist;
            lock (_sessionLock)
            {
                exitPersist = _exitPersistTask;
            }
            await exitPersist.WaitAsync(cancellationToken).ConfigureAwait(false);

            double startPosition = 0.0;
            if (target.MediaFileId > 0 && _personalLibraryRepository is not null)
            {
                try
                {
                    var saved = _personalLibraryRepository.GetPlaybackProgress(target.MediaFileId);
                    var effectiveDur = saved?.TotalDurationSeconds ?? target.TotalDurationSeconds;
                    if (saved is { PositionSeconds: >= 10.0 } && !QualifiesAsWatched(saved.PositionSeconds, effectiveDur))
                    {
                        startPosition = saved.PositionSeconds;
                    }
                }
                catch (Exception ex)
                {
                    // Audit 2026-12-31 B-M5: a failed resume read silently
                    // restarted playback at 0 with no trace anywhere.
                    AppDiagnosticsLog.RecordError("PlaybackTracking.ResumeRead", ex);
                }
            }

            // A-M1/A-M2: a corrupt/huge saved position must not reach the player argv.
            // Review 2026-12-27 #15: clamp only — a resume point past the 80% watched
            // threshold against the *target* duration (file replaced by a shorter
            // edition / metadata duration differs) still resumes there so the last
            // stretch can be finished; the instant-exit guard prevents a false
            // watched event. Restart-from-0 for >=80% needs moha's explicit OK.
            // Only at/past the duration itself does the clamp restart from 0.
            startPosition = ClampStartPosition(startPosition, target.TotalDurationSeconds);

            var playerType = ResolvePlayerType();
            var customPath = _settingsRepository?.Get(SettingsKeys.PlaybackPlayerCustomPath);
            var customArgs = _settingsRepository?.Get(SettingsKeys.PlaybackPlayerCustomArgs);
            var preferredSubLang = Services.SettingsService.NormalizePreferredSubtitleLanguage(
                _settingsRepository?.Get(SettingsKeys.PreferredSubtitleLanguage));
            var subtitlePath = target.SubtitleFilePath;
            if (string.IsNullOrWhiteSpace(subtitlePath) && _resolvePreferredSubtitlePath is not null)
            {
                try
                {
                    subtitlePath = await Task.Run(
                        () => _resolvePreferredSubtitlePath(target.FilePath, preferredSubLang, target.SeasonNumber, target.EpisodeNumber),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    subtitlePath = null;
                }
            }

            ActivePlaybackSession? existingSession;
            lock (_sessionLock)
            {
                existingSession = _activeSession;
            }

            // Cleanly stop any existing active session before launching new video to avoid Trakt 409 Conflict
            if (existingSession != null)
            {
                await StopActivePlaybackAsync(cancellationToken).ConfigureAwait(false);
            }

            // A-L3: a cancellation swallowed by the stop wait must not launch anyway.
            cancellationToken.ThrowIfCancellationRequested();

            var sessionId = Guid.NewGuid();
            lock (_sessionLock)
            {
                // A-L5: a stale qualified snapshot must not offer Up Next for this
                // (possibly failing) launch or while another item plays.
                _lastPlaybackEnded = null;
                _activeSession = new ActivePlaybackSession(
                    sessionId,
                    target,
                    startPosition,
                    startPosition,
                    target.TotalDurationSeconds,
                    false,
                    _clock());
            }

            // Trakt Scrobble Start (non-blocking) - dispatched immediately upon starting session
            _ = TryScrobbleAsync(target, startPosition, TraktScrobbleAction.Start);

            bool launched;
            try
            {
                launched = await _launcher.LaunchAndTrackAsync(
                target.FilePath,
                startPosition,
                target.TotalDurationSeconds,
                playerType,
                customPath,
                customArgs,
                async (finalPosition, discoveredDuration) =>
                {
                    await HandlePlaybackExitAsync(sessionId, target, finalPosition, discoveredDuration).ConfigureAwait(false);
                },
                cancellationToken,
                (currentPosition, discoveredDuration, isPaused) =>
                {
                    // A-L2: a NaN/negative snapshot must never become session state.
                    if (!double.IsFinite(currentPosition) || currentPosition < 0)
                    {
                        return Task.CompletedTask;
                    }
                    var duration = (discoveredDuration is > 0 && double.IsFinite(discoveredDuration.Value))
                        ? discoveredDuration
                        : target.TotalDurationSeconds;

                    bool shouldScrobblePause = false;
                    bool shouldScrobbleResume = false;
                    PlaybackMediaTarget scrobbleTarget;
                    double pos;

                    lock (_sessionLock)
                    {
                        if (_activeSession is { SessionId: var activeId } session && activeId == sessionId)
                        {
                            var wasPaused = session.IsPaused;
                            _activeSession = session with
                            {
                                CurrentPosition = currentPosition,
                                Duration = duration,
                                IsPaused = isPaused
                            };

                            scrobbleTarget = (duration.HasValue && !target.TotalDurationSeconds.HasValue)
                                ? target with { TotalDurationSeconds = duration }
                                : target;
                            pos = currentPosition;

                            var progressPercent = duration is > 0 ? (currentPosition / duration.Value) * 100.0 : 0.0;

                            // On pause transition: send Pause if progress >= 1.0% (Trakt requires progress >= 1.0% on pause)
                            if (isPaused && !wasPaused && progressPercent >= 1.0)
                            {
                                shouldScrobblePause = true;
                            }
                            // On resume transition: send Start to resume "Watching Now"
                            else if (!isPaused && wasPaused)
                            {
                                shouldScrobbleResume = true;
                            }
                        }
                        else
                        {
                            return Task.CompletedTask;
                        }
                    }

                    // A-L4: fire-and-forget; the scrobble chain preserves order, and
                    // awaiting Trakt HTTP here froze the launcher's tracking loop
                    // (position state + process-exit detection) for its duration.
                    if (shouldScrobblePause)
                    {
                        SaveLivePlaybackProgress(target.MediaFileId, pos, duration, _clock());
                        _ = TryScrobbleAsync(scrobbleTarget, pos, TraktScrobbleAction.Pause);
                    }
                    else if (shouldScrobbleResume)
                    {
                        _ = TryScrobbleAsync(scrobbleTarget, pos, TraktScrobbleAction.Start);
                    }
                    else if (pos >= 10.0)
                    {
                        SaveLivePlaybackProgress(target.MediaFileId, pos, duration, _clock());
                    }
                    return Task.CompletedTask;
                },
                subtitleFilePath: subtitlePath).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // A-M1: a throwing launcher must not leak the session (IsTrackingActive
                // stuck true, Trakt stuck "Watching Now", next Stop recording a watch
                // event for a playback that never happened).
                Trace.WriteLine($"[PlaybackTrackingService] Player launch threw: {ex.Message}");
                lock (_sessionLock)
                {
                    if (_activeSession?.SessionId == sessionId)
                    {
                        _activeSession = null;
                    }
                }
                _ = TryScrobbleAsync(target, 0, TraktScrobbleAction.Stop);
                return false;
            }

            if (!launched)
            {
                lock (_sessionLock)
                {
                    if (_activeSession?.SessionId == sessionId)
                    {
                        _activeSession = null;
                    }
                }
                // Send stop scrobble to cancel the start scrobble if launch failed
                _ = TryScrobbleAsync(target, 0, TraktScrobbleAction.Stop);
                return false;
            }

            // D-A16: anchor the instant-exit window at actual launch, not at
            // session creation before launch prep.
            lock (_sessionLock)
            {
                if (_activeSession is { SessionId: var launchedId, LaunchedAt: null } launchedSession
                    && launchedId == sessionId)
                {
                    _activeSession = launchedSession with { LaunchedAt = _clock() };
                }
            }

            if (_viewingActivityRepository is not null && !string.IsNullOrWhiteSpace(target.FilePath))
            {
                try
                {
                    _viewingActivityRepository.RecordSuccessfulPlay(target.FilePath, _clock().ToUniversalTime());
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[PlaybackTrackingService] Failed to record active viewing: {ex.Message}");
                }
            }

            // A fast-exiting player can fire the exit callback (and PlaybackEnded) before
            // launch returns; firing Started after Ended would invert UI state.
            if (!HasSessionEnded(sessionId))
            {
                try
                {
                    PlaybackStarted?.Invoke(this, target);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[PlaybackTrackingService] PlaybackStarted invocation error: {ex.Message}");
                }
            }

            return true;
        }
        finally
        {
            _startPlaybackGate.Release();
        }
    }

    private async Task HandlePlaybackExitAsync(Guid sessionId, PlaybackMediaTarget target, double finalPosition, double? discoveredDuration)
    {
        ActivePlaybackSession? session;
        TaskCompletionSource? persistDone = null;
        lock (_sessionLock)
        {
            if (_stoppedSessionIds.Remove(sessionId))
            {
                session = null;
            }
            else if (_activeSession?.SessionId == sessionId)
            {
                session = _activeSession;
                _activeSession = null;
                // A-M8: publish the in-flight persist so a fast re-play waits for it
                // (completed below, before PlaybackEnded fires).
                persistDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _exitPersistTask = persistDone.Task;
            }
            else
            {
                session = null;
            }
        }

        if (session is null)
        {
            // Already stopped via StopActivePlaybackAsync (which fired PlaybackEnded) or a
            // superseded session: never fire PlaybackEnded twice / for a stale session,
            // or it can clear a newer session's UI state.
            return;
        }

        MarkSessionEnded(sessionId);

        var now = _clock();
        // A-L2: never let a NaN/negative final position reach persist/scrobble;
        // fall back to the last known-good session position.
        if (!double.IsFinite(finalPosition) || finalPosition < 0)
        {
            finalPosition = double.IsFinite(session.CurrentPosition) && session.CurrentPosition > 0
                ? session.CurrentPosition
                : 0.0;
        }
        var effectiveDuration = (discoveredDuration.HasValue && discoveredDuration.Value > 0
                && double.IsFinite(discoveredDuration.Value))
            ? discoveredDuration
            : target.TotalDurationSeconds;

        var scrobbleTarget = (effectiveDuration.HasValue && !target.TotalDurationSeconds.HasValue)
            ? target with { TotalDurationSeconds = effectiveDuration }
            : target;

        // Auto mark as watched locally if progress qualifies as watched
        // (80% parity with Trakt's scrobble stop threshold — single rule below).
        // A-M2: an instant exit at (or before) the resume point is not evidence of
        // playback — e.g. the player seeked past EOF of a shorter edition and quit.
        var instantExitAtResume = IsInstantExitAtResume(session, finalPosition, now);
        var qualified = !instantExitAtResume && QualifiesAsWatched(finalPosition, effectiveDuration);
        var completionPercent = effectiveDuration is > 0
            ? Math.Clamp((Math.Max(0.0, finalPosition) / effectiveDuration.Value) * 100.0, 0.0, 100.0)
            : 0.0;
        lock (_sessionLock)
        {
            _lastPlaybackEnded = new PlaybackEndedSnapshot(
                target.MediaFileId,
                Math.Max(0.0, finalPosition),
                effectiveDuration,
                completionPercent,
                qualified,
                IsNaturalExit: true);
        }

        try
        {
            if (qualified)
            {
                RecordLocalWatchIfQualified(target, finalPosition, effectiveDuration, now);
            }
            // Review 2026-12-27 M1: on an instant exit the reported final
            // position may be 0 (player still loading / seek not yet applied);
            // persisting it fell into the seek-back branch and cleared the
            // resume point. Persist the resume point we started from instead.
            PersistOrClearProgress(
                target.MediaFileId,
                instantExitAtResume ? session.StartPosition : finalPosition,
                effectiveDuration, now,
                suppressWatchedQualification: instantExitAtResume);
        }
        finally
        {
            persistDone?.TrySetResult();
        }

        try
        {
            PlaybackEnded?.Invoke(this, target.MediaFileId);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[PlaybackTrackingService] PlaybackEnded invocation error: {ex.Message}");
        }

        // 2. Trakt Scrobble Stop: wait at most 5 seconds for it here so local durability
        // and UI reactivity are never blocked, but never DROP the Stop when that bound
        // expires (e.g. it is still queued behind a slow Start/Pause in the scrobble
        // chain): it keeps running in the background, in chain order, and only a final
        // failure enqueues the pending-watched fallback. Dropping it left Trakt stuck
        // on "Watching Now" and lost the stop progress for sub-80% plays, which the
        // pending-watched queue does not cover.
        using var scrobbleCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        // A-M2: cap the Stop progress below Trakt's watched threshold on an instant
        // exit at the resume point, or Trakt marks watched a playback that never ran.
        // M1: base the capped Stop on the resume point, not a possibly-0
        // reported final position, so Trakt keeps the resume progress too.
        var scrobblePosition = instantExitAtResume && effectiveDuration is > 0
            ? Math.Min(session.StartPosition, effectiveDuration.Value * 0.79)
            : Math.Max(0.0, finalPosition);
        await SendStopScrobbleAsync(
            scrobbleTarget, target, scrobblePosition, effectiveDuration, now, scrobbleCts.Token)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Enqueues a Stop scrobble that is not bound to <paramref name="awaitToken" />: the
    /// caller waits only until that token fires, while the Stop itself continues in the
    /// background (the Trakt HTTP layer bounds each request). If the Stop ultimately
    /// fails and the play qualified as watched, the pending-watched fallback is enqueued
    /// exactly once — inline when the result is already known, otherwise from the
    /// background continuation.
    /// </summary>
    private async Task SendStopScrobbleAsync(
        PlaybackMediaTarget scrobbleTarget,
        PlaybackMediaTarget target,
        double positionSeconds,
        double? durationSeconds,
        DateTimeOffset now,
        CancellationToken awaitToken)
    {
        var stopTask = TryScrobbleAsync(scrobbleTarget, positionSeconds, TraktScrobbleAction.Stop, CancellationToken.None);
        var pendingHandled = 0;

        void EnqueuePendingOnce(bool scrobbleOk)
        {
            if (!scrobbleOk
                && QualifiesAsWatched(positionSeconds, durationSeconds)
                && Interlocked.Exchange(ref pendingHandled, 1) == 0)
            {
                EnqueuePendingWatchedIfConnected(target, now);
            }
        }

        _ = stopTask.ContinueWith(
            t =>
            {
                if (t.Status == TaskStatus.RanToCompletion)
                {
                    EnqueuePendingOnce(t.Result);
                }
                else
                {
                    _ = t.Exception;
                    EnqueuePendingOnce(false);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);

        try
        {
            var scrobbleOk = await stopTask.WaitAsync(awaitToken).ConfigureAwait(false);
            EnqueuePendingOnce(scrobbleOk);
        }
        catch (OperationCanceledException) when (awaitToken.IsCancellationRequested)
        {
            // Caller bound expired; the Stop continues in the background and the
            // continuation above owns the pending-watched fallback.
            Trace.WriteLine("[PlaybackTrackingService] Stop scrobble still in flight; continuing in background.");
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[PlaybackTrackingService] Stop scrobble error: {ex.Message}");
            EnqueuePendingOnce(false);
        }
    }

    private void EnqueuePendingWatchedIfConnected(PlaybackMediaTarget target, DateTimeOffset watchedAt)
    {
        if (_personalLibraryRepository is null) return;

        try
        {
            // A-L1: the auth probe itself can throw; it must not escape into the
            // Stop continuation / exit callback after PlaybackEnded already fired.
            var auth = _getTraktAuth?.Invoke()?.GetAuthState();
            if (auth is not { } state || (!state.IsConnected && !state.RequiresReconnect && string.IsNullOrWhiteSpace(state.AccountId))) return;

            if (target.IsMovie && target.MovieTmdbId is > 0)
            {
                _personalLibraryRepository.EnqueueTraktPendingWatched(
                    "MOVIE",
                    target.MovieTmdbId.Value,
                    null,
                    null,
                    watchedAt,
                    isWatched: true,
                    watchedAt);
            }
            else if (!target.IsMovie && target.ShowTmdbId is > 0 && target.SeasonNumber.HasValue && target.EpisodeNumber.HasValue)
            {
                _personalLibraryRepository.EnqueueTraktPendingWatched(
                    "EPISODE",
                    target.ShowTmdbId.Value,
                    target.SeasonNumber.Value,
                    target.EpisodeNumber.Value,
                    watchedAt,
                    isWatched: true,
                    watchedAt);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[PlaybackTrackingService] Failed to enqueue pending Trakt watch: {ex.Message}");
        }
    }

    public async Task StopActivePlaybackAsync(CancellationToken cancellationToken = default)
    {
        ActivePlaybackSession? session;
        lock (_sessionLock)
        {
            if (_activeSession is not { } active) return;
            session = active;
            _activeSession = null;
            MarkSessionStopped(session.SessionId);
        }

        var target = session.Target;
        var pos = double.IsFinite(session.CurrentPosition) && session.CurrentPosition > 0
            ? session.CurrentPosition
            : 0.0;
        var duration = session.Duration;

        var scrobbleTarget = (duration.HasValue && !target.TotalDurationSeconds.HasValue)
            ? target with { TotalDurationSeconds = duration }
            : target;

        var now = _clock();

        // Local durability first, network second (same order as the player-exit path):
        // this is the shutdown path, so awaiting the Stop scrobble before persisting
        // meant a shutdown timeout/kill during a slow scrobble lost the watched event
        // and the resume point entirely.
        // Auto mark as watched locally if progress qualifies as watched
        // (80% parity with Trakt's scrobble stop threshold — single rule below).
        // A-M2: superseding/shutting down seconds after a resume, with the position
        // still at the resume point, is not evidence the item was watched.
        var instantExitAtResume = IsInstantExitAtResume(session, pos, now);
        var qualified = !instantExitAtResume && QualifiesAsWatched(pos, duration);
        var completionPercent = duration is > 0
            ? Math.Clamp((Math.Max(0.0, pos) / duration.Value) * 100.0, 0.0, 100.0)
            : 0.0;
        lock (_sessionLock)
        {
            _lastPlaybackEnded = new PlaybackEndedSnapshot(
                target.MediaFileId,
                Math.Max(0.0, pos),
                duration,
                completionPercent,
                qualified,
                IsNaturalExit: false);
        }

        if (qualified)
        {
            RecordLocalWatchIfQualified(target, pos, duration, now);
        }
        // M1: same as the exit path — a tick may have overwritten the session
        // position with 0 before the seek applied; keep the resume point.
        PersistOrClearProgress(
            target.MediaFileId,
            instantExitAtResume ? session.StartPosition : pos,
            duration, now,
            suppressWatchedQualification: instantExitAtResume);
        MarkSessionEnded(session.SessionId);
        try
        {
            PlaybackEnded?.Invoke(this, target.MediaFileId);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[PlaybackTrackingService] PlaybackEnded invocation error: {ex.Message}");
        }

        // The caller's token bounds only how long we wait here; a cancelled/expired
        // wait no longer drops the Stop itself (see SendStopScrobbleAsync).
        var scrobblePosition = instantExitAtResume && duration is > 0
            ? Math.Min(session.StartPosition, duration.Value * 0.79)
            : Math.Max(0.0, pos);
        await SendStopScrobbleAsync(
            scrobbleTarget, target, scrobblePosition, duration, now, cancellationToken)
            .ConfigureAwait(false);
    }

    internal enum LiveProgressAction
    {
        Skip,
        Save,
        Clear,
    }

    /// <summary>
    /// Live-save decision, aligned with <see cref="PersistOrClearProgress"/>: at/after the
    /// 80% watched threshold no resume point may persist (a kill at 95% would otherwise
    /// leave the item in Continue Watching at 95%, never marked watched), so clear instead
    /// of saving. The exit path still owns marking watched. Positions are clamped to a
    /// known duration; non-finite positions never save.
    /// </summary>
    internal static (LiveProgressAction Action, double PositionSeconds) ResolveLiveProgressSave(
        double positionSeconds,
        double? durationSeconds)
    {
        if (!double.IsFinite(positionSeconds) || positionSeconds < 10.0)
            return (LiveProgressAction.Skip, 0.0);
        if (QualifiesAsWatched(positionSeconds, durationSeconds))
            return (LiveProgressAction.Clear, 0.0);
        var clamped = durationSeconds is > 0 && double.IsFinite(durationSeconds.Value)
            ? Math.Min(positionSeconds, durationSeconds.Value)
            : positionSeconds;
        return (LiveProgressAction.Save, clamped);
    }

    private void SaveLivePlaybackProgress(
        int mediaFileId,
        double positionSeconds,
        double? durationSeconds,
        DateTimeOffset now)
    {
        if (_personalLibraryRepository is null || mediaFileId <= 0) return;
        try
        {
            var (action, clampedPosition) = ResolveLiveProgressSave(positionSeconds, durationSeconds);
            switch (action)
            {
                case LiveProgressAction.Save:
                    _personalLibraryRepository.SavePlaybackProgress(mediaFileId, clampedPosition, durationSeconds, now);
                    break;
                case LiveProgressAction.Clear:
                    _personalLibraryRepository.ClearPlaybackProgress(mediaFileId);
                    break;
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.RecordError("PlaybackTracking.SaveLiveProgress", ex);
            // Audit 2026-12-31 B-M5: was Trace-only (nowhere); a lost
            // resume point / watch event must at least be diagnosable.
        }
    }

    private void PersistOrClearProgress(
        int mediaFileId,
        double positionSeconds,
        double? durationSeconds,
        DateTimeOffset now,
        bool suppressWatchedQualification = false)
    {
        if (_personalLibraryRepository is null || mediaFileId <= 0) return;
        if (!double.IsFinite(positionSeconds) || positionSeconds < 0) return;
        try
        {
            if (!suppressWatchedQualification && QualifiesAsWatched(positionSeconds, durationSeconds))
            {
                _personalLibraryRepository.ClearPlaybackProgress(mediaFileId);
            }
            else if (positionSeconds >= 10.0)
            {
                _personalLibraryRepository.SavePlaybackProgress(mediaFileId, positionSeconds, durationSeconds, now);
            }
            else if (positionSeconds >= 0.0)
            {
                // Seeked back to (near) the start: the old resume point is stale and
                // would yank the next play forward. Clear it.
                _personalLibraryRepository.ClearPlaybackProgress(mediaFileId);
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.RecordError("PlaybackTracking.PersistProgress", ex);
            // Audit 2026-12-31 B-M5: was Trace-only (nowhere); a lost
            // resume point / watch event must at least be diagnosable.
        }
    }

    private void RecordLocalWatchIfQualified(
        PlaybackMediaTarget target,
        double positionSeconds,
        double? durationSeconds,
        DateTimeOffset now)
    {
        if (!QualifiesAsWatched(positionSeconds, durationSeconds)) return;
        try
        {
            // A-L10: never record against a non-positive id.
            if (target.IsMovie && target.MovieId is > 0 && _personalLibraryRepository is not null)
            {
                _personalLibraryRepository.AddWatchEvent(target.MovieId.Value, now, now);
            }
            else if (!target.IsMovie && target.EpisodeId is > 0 && _watchHistoryRepository is not null)
            {
                _watchHistoryRepository.AddEpisodeWatchEvent(target.EpisodeId.Value, now, now);
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.RecordError("PlaybackTracking.RecordLocalWatch", ex);
            // Audit 2026-12-31 B-M5: was Trace-only (nowhere); a lost
            // resume point / watch event must at least be diagnosable.
        }
    }

    /// <summary>
    /// The single watched-completion rule, kept at parity with Trakt's scrobble threshold:
    /// at least 80% of a known duration (unified local/Trakt completion invariant) and at
    /// least a few seconds of real playback so an accidental sub-3-second open of a tiny
    /// clip is never recorded as watched. Both the tracked-player exit path and the
    /// shutdown stop path must use this one rule.
    /// </summary>
    private const double WatchedPercentThreshold = 80.0;
    private const double WatchedMinimumPositionSeconds = 3.0;

    private static bool QualifiesAsWatched(double positionSeconds, double? durationSeconds)
        => positionSeconds >= WatchedMinimumPositionSeconds
           && durationSeconds is > 0
           && (positionSeconds / durationSeconds.Value) * 100.0 >= WatchedPercentThreshold;

    public static bool IsQualifiedAsWatched(double positionSeconds, double? durationSeconds)
        => QualifiesAsWatched(positionSeconds, durationSeconds);

    /// <summary>
    /// A-M1/A-M2 resume clamp, narrowed by review 2026-12-27 #15 to clamp-only:
    /// non-finite/negative becomes 0, an absurd saved position is capped (no real
    /// media runs a week), and a resume point at/after the target duration
    /// restarts from 0 rather than seeking to EOF. A resume point merely past
    /// the 80% watched threshold is kept (finishing the last stretch is
    /// legitimate; the instant-exit guard blocks a false watched event) —
    /// restarting those from 0 needs moha's explicit OK.
    /// </summary>
    internal static double ClampStartPosition(double startPositionSeconds, double? durationSeconds)
    {
        if (!double.IsFinite(startPositionSeconds) || startPositionSeconds < 10.0)
        {
            return 0.0;
        }

        const double maxStartPositionSeconds = 7 * 24 * 3600;
        var clamped = Math.Min(startPositionSeconds, maxStartPositionSeconds);
        if (durationSeconds is > 0 && double.IsFinite(durationSeconds.Value)
            && clamped >= durationSeconds.Value)
        {
            return 0.0;
        }

        return clamped;
    }

    /// <summary>
    /// A-M2: the session ended within seconds of launch without the position ever
    /// advancing past the resume point — no evidence anything actually played.
    /// </summary>
    private static bool IsInstantExitAtResume(
        ActivePlaybackSession session,
        double finalPositionSeconds,
        DateTimeOffset now)
        => session.StartPosition >= 10.0
           && double.IsFinite(finalPositionSeconds)
           && finalPositionSeconds <= session.StartPosition + 1.0
           // D-A16: prep time before the player actually launched does not
           // count against the 10s window.
           && (now - (session.LaunchedAt ?? session.StartedAt)).TotalSeconds < 10.0;

    // Scrobbles are chained in enqueue order: the fire-and-forget Start dispatched at
    // launch must reach Trakt before a fast exit's Stop, or "Watching Now" sticks on a
    // finished item. The gate alone does not guarantee that ordering.
    private Task<bool> TryScrobbleAsync(
        PlaybackMediaTarget target,
        double currentPositionSeconds,
        TraktScrobbleAction action,
        CancellationToken cancellationToken = default)
    {
        lock (_scrobbleChainLock)
        {
            var previous = _scrobbleChain;
            var task = RunScrobbleAfterAsync(previous, target, currentPositionSeconds, action, cancellationToken);
            _scrobbleChain = task;
            // A-M7: each task captures its predecessor, so an ever-growing tail
            // retained every scrobble (and payload) for the app lifetime. When the
            // tail completes and nothing newer was chained, drop the reference.
            _ = task.ContinueWith(
                completed =>
                {
                    _ = completed.Exception;
                    lock (_scrobbleChainLock)
                    {
                        if (ReferenceEquals(_scrobbleChain, completed))
                        {
                            _scrobbleChain = Task.CompletedTask;
                        }
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
            return task;
        }
    }

    private async Task<bool> RunScrobbleAfterAsync(
        Task previous,
        PlaybackMediaTarget target,
        double currentPositionSeconds,
        TraktScrobbleAction action,
        CancellationToken cancellationToken)
    {
        try
        {
            // Respect this call's bound (e.g. the 5s Stop budget) while waiting for the
            // prior scrobble; on timeout report failure instead of hanging or reordering.
            await previous.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch
        {
            // A prior scrobble fault must not poison the chain.
        }

        return await TryScrobbleCoreAsync(target, currentPositionSeconds, action, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<bool> TryScrobbleCoreAsync(
        PlaybackMediaTarget target,
        double currentPositionSeconds,
        TraktScrobbleAction action,
        CancellationToken cancellationToken = default)
    {
        ITraktDataClient? dataClient;
        ITraktAuthService? authService;
        string? clientId;
        try
        {
            dataClient = _getTraktData?.Invoke();
            authService = _getTraktAuth?.Invoke();
            clientId = _getTraktClientId?.Invoke();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[PlaybackTrackingService] Trakt scrobble {action} factory error: {ex.Message}");
            return false;
        }

        if (dataClient is null || authService is null || string.IsNullOrWhiteSpace(clientId))
        {
            return false;
        }

        try
        {
            await _scrobbleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Trace.WriteLine($"[PlaybackTrackingService] Trakt scrobble {action} timed out waiting for scrobble gate.");
            return false;
        }
        try
        {
            var auth = authService.GetAuthState();
            if (!auth.IsConnected || auth.RequiresReconnect) return false;

            var token = await authService.GetAccessTokenAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token)) return false;

            var duration = target.TotalDurationSeconds;
            var safePosition = double.IsFinite(currentPositionSeconds) && currentPositionSeconds > 0
                ? currentPositionSeconds
                : 0.0;
            var progress = duration is > 0 && double.IsFinite(duration.Value)
                ? Math.Clamp((safePosition / duration.Value) * 100.0, 0.0, 100.0)
                : 0.0;

            TraktScrobblePayload payload;
            if (target.IsMovie)
            {
                // A-L10: a non-positive TMDB id is not an identity; never send it.
                var movieTmdbId = target.MovieTmdbId is > 0 ? target.MovieTmdbId : null;
                if (!movieTmdbId.HasValue && string.IsNullOrWhiteSpace(target.MovieTitle)) return false;
                payload = new TraktScrobblePayload(
                    Movie: new TraktScrobbleMovie(
                        Title: target.MovieTitle,
                        Year: target.MovieYear,
                        Ids: new TraktSyncIds(Tmdb: movieTmdbId)),
                    Progress: progress,
                    AppVersion: ScrobbleAppVersion);
            }
            else
            {
                if (target.SeasonNumber is not >= 0 || target.EpisodeNumber is not >= 0) return false;
                payload = new TraktScrobblePayload(
                    Show: new TraktScrobbleShow(
                        Title: target.ShowTitle,
                        Year: target.ShowYear,
                        Ids: new TraktSyncIds(Tmdb: target.ShowTmdbId is > 0 ? target.ShowTmdbId : null)),
                    Episode: new TraktScrobbleEpisode(
                        Season: target.SeasonNumber.Value,
                        Number: target.EpisodeNumber.Value,
                        Title: target.EpisodeTitle),
                    Progress: progress,
                    AppVersion: ScrobbleAppVersion);
            }

            var result = await SendScrobbleAsync(dataClient, action, payload, clientId, token, cancellationToken).ConfigureAwait(false);
            if (result is { Success: false } && IsUnauthorizedError(result.Error))
            {
                var refreshedToken = await authService.GetAccessTokenAsync(
                    forceRefresh: true,
                    rejectedAccessToken: token,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(refreshedToken) && !string.Equals(refreshedToken, token, StringComparison.Ordinal))
                {
                    result = await SendScrobbleAsync(dataClient, action, payload, clientId, refreshedToken, cancellationToken).ConfigureAwait(false);
                    if (result is { Success: false } && IsUnauthorizedError(result.Error))
                    {
                        await authService.RejectAccessTokenAsync(refreshedToken, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    await authService.RejectAccessTokenAsync(token, cancellationToken).ConfigureAwait(false);
                }
            }

            return result?.Success == true;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[PlaybackTrackingService] Trakt scrobble {action} failed: {ex.Message}");
            return false;
        }
        finally
        {
            _scrobbleGate.Release();
        }
    }

    private static bool IsUnauthorizedError(string? error) =>
        !string.IsNullOrWhiteSpace(error) &&
        (string.Equals(error.Trim(), "Unauthorized", StringComparison.OrdinalIgnoreCase) ||
         error.Contains("401", StringComparison.OrdinalIgnoreCase));

    private static Task<TraktScrobbleResult> SendScrobbleAsync(
        ITraktDataClient dataClient,
        TraktScrobbleAction action,
        TraktScrobblePayload payload,
        string clientId,
        string token,
        CancellationToken cancellationToken) =>
        action switch
        {
            TraktScrobbleAction.Start => dataClient.ScrobbleStartAsync(payload, clientId, token, cancellationToken),
            TraktScrobbleAction.Pause => dataClient.ScrobblePauseAsync(payload, clientId, token, cancellationToken),
            TraktScrobbleAction.Stop => dataClient.ScrobbleStopAsync(payload, clientId, token, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, null)
        };

    public MediaPlayerType ResolvePlayerType()
    {
        var raw = _settingsRepository?.Get(SettingsKeys.PlaybackPlayerType)?.Trim().ToLowerInvariant();
        return raw switch
        {
            "vlc" => MediaPlayerType.Vlc,
            "mpc" => MediaPlayerType.Mpc,
            "mpv" => MediaPlayerType.Mpv,
            "custom" => MediaPlayerType.Custom,
            _ => MediaPlayerType.Default
        };
    }

    public void SetPlayerType(MediaPlayerType playerType)
    {
        var key = playerType switch
        {
            MediaPlayerType.Vlc => "vlc",
            MediaPlayerType.Mpc => "mpc",
            MediaPlayerType.Mpv => "mpv",
            MediaPlayerType.Custom => "custom",
            _ => "default"
        };
        _settingsRepository?.Set(SettingsKeys.PlaybackPlayerType, key, _clock());
    }

    public void SetCustomPlayerConfig(string? path, string? args)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            _settingsRepository?.Delete(SettingsKeys.PlaybackPlayerCustomPath);
        }
        else
        {
            _settingsRepository?.Set(SettingsKeys.PlaybackPlayerCustomPath, path.Trim(), _clock());
        }

        if (string.IsNullOrWhiteSpace(args))
        {
            _settingsRepository?.Delete(SettingsKeys.PlaybackPlayerCustomArgs);
        }
        else
        {
            _settingsRepository?.Set(SettingsKeys.PlaybackPlayerCustomArgs, args.Trim(), _clock());
        }
    }

    public bool IsAutoPlayNextEpisodeEnabled()
    {
        var raw = _settingsRepository?.Get(SettingsKeys.AutoPlayNextEpisode);
        return string.Equals(raw?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    public void SetAutoPlayNextEpisodeEnabled(bool enabled)
    {
        _settingsRepository?.Set(SettingsKeys.AutoPlayNextEpisode, enabled ? "true" : "false", _clock());
    }
}
