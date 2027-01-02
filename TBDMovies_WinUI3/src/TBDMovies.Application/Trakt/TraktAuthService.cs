using System;
using System.Threading;
using System.Threading.Tasks;

namespace TBDMovies.Application.Trakt;

/// <summary>
/// Service orchestrating Trakt device authentication, token refreshing,
/// credential persistence, thread-safe snapshot publishing, and disconnect operations.
/// </summary>
public sealed class TraktAuthService : ITraktAuthService
{
    private readonly ITraktAuthClient _authClient;
    private readonly ITraktCredentialStore _credentialStore;
    private readonly TraktAuthConfig _config;
    private readonly TimeProvider _timeProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    private readonly SemaphoreSlim _authGate = new(1, 1);
    private long _generation;
    private long _sessionSequence;

    private string? _activeDeviceCode;
    private long _activeSessionId;
    // D-A9: session id of a BeginDeviceAuthAsync that has claimed its
    // generation but not yet installed the device code (the
    // GenerateDeviceCodeAsync network window, where _activeDeviceCode is
    // still null). A detached refresh landing invalid_grant / store-failure
    // in that window must preserve the starting flow exactly like an
    // installed one, or it bumps the generation and the user's click is
    // silently wasted on a "superseded" throw. Guarded by _authGate; 0 = none.
    private long _deviceFlowStartingSessionId;
    private Task<string>? _inFlightRefreshTask;
    private long _inFlightRefreshGen;

    // C-M4: read on the GetAccessTokenAsync fast path outside _authGate.
    private volatile TraktTokenPair? _tokens;
    private string? _accountId;
    private volatile bool _requiresReconnect;
    private volatile TraktAuthState _state;

    public TraktAuthService(
        ITraktAuthClient authClient,
        ITraktCredentialStore credentialStore,
        TraktAuthConfig config,
        TimeProvider? timeProvider = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _authClient = authClient ?? throw new ArgumentNullException(nameof(authClient));
        _credentialStore = credentialStore ?? throw new ArgumentNullException(nameof(credentialStore));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _delay = delay ?? ((duration, ct) => Task.Delay(duration, _timeProvider, ct));

        // Read stored credentials during initialization without making startup network requests.
        try
        {
            var stored = _credentialStore.Read();
            if (stored != null && stored.IsValidForClient(_config.ClientId))
            {
                if (stored.RequiresReconnect)
                {
                    _tokens = null;
                    _accountId = null;
                    _requiresReconnect = true;
                    _state = TraktAuthState.RequiresReconnection;
                }
                else
                {
                    _tokens = new TraktTokenPair(
                        stored.AccessToken,
                        stored.RefreshToken,
                        stored.TokenType,
                        stored.ExpiresIn,
                        stored.Scope,
                        stored.CreatedAtUnixSeconds);
                    _accountId = stored.AccountId;
                    _requiresReconnect = false;
                    _state = TraktAuthState.ConnectedState(_accountId, _tokens.ExpiresAt);
                }
            }
            else
            {
                _tokens = null;
                _accountId = null;
                _requiresReconnect = false;
                _state = TraktAuthState.NotConfigured;
            }
        }
        catch
        {
            _tokens = null;
            _accountId = null;
            _requiresReconnect = true;
            _state = TraktAuthState.RequiresReconnection;
        }
    }

    public TraktAuthState GetAuthState() => _state;

    public async Task<TraktDeviceCode> BeginDeviceAuthAsync(CancellationToken cancellationToken = default)
    {
        long boundGen;
        long sessionId;

        await _authGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            boundGen = Interlocked.Increment(ref _generation);
            sessionId = Interlocked.Increment(ref _sessionSequence);
            _activeDeviceCode = null;
            Interlocked.Exchange(ref _activeSessionId, 0);
            _deviceFlowStartingSessionId = sessionId;
        }
        finally
        {
            _authGate.Release();
        }

        TraktDeviceCode rawCode;
        try
        {
            rawCode = await _authClient.GenerateDeviceCodeAsync(_config.ClientId, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await ClearDeviceFlowStartingAsync(sessionId).ConfigureAwait(false);
            throw;
        }

        await _authGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_deviceFlowStartingSessionId == sessionId)
            {
                _deviceFlowStartingSessionId = 0;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Read(ref _generation) != boundGen)
            {
                throw new TraktAuthException("Authentication flow superseded or disconnected.");
            }

            var boundCode = new TraktDeviceCode(
                rawCode.DeviceCode,
                rawCode.UserCode,
                rawCode.VerificationUrl,
                rawCode.ExpiresIn,
                rawCode.Interval,
                rawCode.CreatedAt,
                sessionId);

            _activeDeviceCode = boundCode.DeviceCode;
            Interlocked.Exchange(ref _activeSessionId, sessionId);

            return boundCode;
        }
        finally
        {
            _authGate.Release();
        }
    }

    private async Task ClearDeviceFlowStartingAsync(long sessionId)
    {
        await _authGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            // Only the owning Begin clears its flag; a newer Begin that
            // superseded this one owns the flag now.
            if (_deviceFlowStartingSessionId == sessionId)
            {
                _deviceFlowStartingSessionId = 0;
            }
        }
        finally
        {
            _authGate.Release();
        }
    }

    // Caller holds _authGate. True while a device flow is installed OR still
    // in its Begin network window (D-A9/D-A10).
    private bool DeviceFlowActiveOrStartingLocked =>
        _activeDeviceCode is not null || _deviceFlowStartingSessionId != 0;

    public async Task<TraktAuthState> CompleteDeviceAuthAsync(TraktDeviceCode deviceCode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(deviceCode);

        long boundGen;
        long boundSessionId;

        await _authGate.WaitAsync(cancellationToken);
        try
        {
            if (string.IsNullOrWhiteSpace(_activeDeviceCode) ||
                !string.Equals(_activeDeviceCode, deviceCode.DeviceCode, StringComparison.Ordinal) ||
                (deviceCode.SessionId > 0 && deviceCode.SessionId != _activeSessionId))
            {
                throw new TraktAuthException("Authentication flow superseded or invalid device code.");
            }

            boundGen = Interlocked.Read(ref _generation);
            boundSessionId = _activeSessionId;
        }
        finally
        {
            _authGate.Release();
        }

        var deadline = deviceCode.ExpiresAt;
        var currentInterval = TimeSpan.FromSeconds(Math.Max(1, deviceCode.Interval));

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (Interlocked.Read(ref _generation) != boundGen || Interlocked.Read(ref _activeSessionId) != boundSessionId)
            {
                throw new TraktAuthException("Authentication flow superseded or disconnected.");
            }

            var now = _timeProvider.GetUtcNow();
            if (now >= deadline)
            {
                throw new TraktAuthException("Trakt device code authorization expired.");
            }

            // Wait at least the server interval before polling, bounded to remaining lifetime.
            var remaining = deadline - now;
            var waitDuration = currentInterval > remaining ? remaining : currentInterval;
            await _delay(waitDuration, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            if (Interlocked.Read(ref _generation) != boundGen || Interlocked.Read(ref _activeSessionId) != boundSessionId)
            {
                throw new TraktAuthException("Authentication flow superseded or disconnected.");
            }

            if (_timeProvider.GetUtcNow() >= deadline)
            {
                throw new TraktAuthException("Trakt device code authorization expired.");
            }

            var pollResult = await _authClient.PollDeviceTokenAsync(deviceCode.DeviceCode, _config.ClientId, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            if (Interlocked.Read(ref _generation) != boundGen || Interlocked.Read(ref _activeSessionId) != boundSessionId)
            {
                throw new TraktAuthException("Authentication flow superseded or disconnected.");
            }

            switch (pollResult.Status)
            {
                case TraktPollStatus.Success:
                    if (pollResult.Tokens is null)
                    {
                        throw new TraktAuthException("Authorization succeeded but no tokens were returned.");
                    }

                    if (_timeProvider.GetUtcNow() >= deadline)
                    {
                        throw new TraktAuthException("Trakt device code authorization expired.");
                    }

                    await _authGate.WaitAsync(cancellationToken);
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (Interlocked.Read(ref _generation) != boundGen || _activeSessionId != boundSessionId)
                        {
                            throw new TraktAuthException("Authentication flow superseded or disconnected.");
                        }

                        if (_timeProvider.GetUtcNow() >= deadline)
                        {
                            throw new TraktAuthException("Trakt device code authorization expired.");
                        }

                        var tokens = pollResult.Tokens;
                        var payload = new TraktCredentialPayload(
                            _config.ClientId,
                            tokens.AccessToken,
                            tokens.RefreshToken,
                            tokens.TokenType,
                            tokens.ExpiresIn,
                            tokens.Scope,
                            tokens.CreatedAtUnixSeconds,
                            AccountId: null,
                            RequiresReconnect: false);

                        try
                        {
                            _credentialStore.Write(payload);

                            var readback = _credentialStore.Read();
                            if (readback is null || readback.RequiresReconnect ||
                                !string.Equals(readback.AccessToken, tokens.AccessToken, StringComparison.Ordinal))
                            {
                                throw new InvalidOperationException("Failed to verify persisted credentials after device completion.");
                            }

                            _tokens = tokens;
                            _accountId = null;
                            _requiresReconnect = false;
                            _activeDeviceCode = null;
                            Interlocked.Exchange(ref _activeSessionId, 0);
                            Interlocked.Increment(ref _generation);
                            _state = TraktAuthState.ConnectedState(_accountId, _tokens.ExpiresAt);
                            return _state;
                        }
                        catch (Exception storeEx)
                        {
                            try { _credentialStore.Delete(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Failed to delete credentials: {ex.Message}"); }
                            _requiresReconnect = true;
                            _tokens = null;
                            _state = TraktAuthState.RequiresReconnection;
                            throw new TraktAuthException("Failed to persist and verify Trakt credentials. Reconnect required.", storeEx);
                        }
                    }
                    finally
                    {
                        _authGate.Release();
                    }

                case TraktPollStatus.Pending:
                    break;

                case TraktPollStatus.Slowdown:
                    var retryAfter = pollResult.RetryAfterSeconds.HasValue && pollResult.RetryAfterSeconds.Value > 0
                        ? TimeSpan.FromSeconds(pollResult.RetryAfterSeconds.Value)
                        : TimeSpan.Zero;
                    var candidate = currentInterval + TimeSpan.FromSeconds(5);
                    currentInterval = retryAfter > candidate ? retryAfter : candidate;
                    break;

                case TraktPollStatus.Invalid:
                    throw new TraktAuthException("The device code was invalid or not found.");

                case TraktPollStatus.AlreadyUsed:
                    throw new TraktAuthException("The device code has already been used.");

                case TraktPollStatus.Expired:
                    throw new TraktAuthException("The device code expired.");

                case TraktPollStatus.Denied:
                    throw new TraktAuthException("Trakt authorization was denied by the user.");

                default:
                    throw new TraktAuthException($"Unexpected polling status: {pollResult.Status}.");
            }
        }
    }

    public async Task<string> GetAccessTokenAsync(
        bool forceRefresh = false,
        string? rejectedAccessToken = null,
        CancellationToken cancellationToken = default)
    {
        // Audit 2026-12-27 C-M4: snapshot the generation with the token and
        // recheck before any fast-path return. Without it, a caller that
        // read _tokens just before Disconnect/Reject completed still handed
        // out the disconnected/rejected token, bypassing every generation
        // guard the rest of the service maintains. A stale snapshot falls
        // through to the gated path, which re-reads current state.
        var generationAtStart = Interlocked.Read(ref _generation);

        if (_requiresReconnect)
        {
            throw new TraktAuthException("Trakt authentication requires reconnection.");
        }

        var currentTokens = _tokens;
        if (currentTokens is null)
        {
            throw new TraktAuthException("Trakt is not connected.");
        }

        bool SnapshotStillCurrent() =>
            Interlocked.Read(ref _generation) == generationAtStart
            && !_requiresReconnect
            && ReferenceEquals(_tokens, currentTokens);

        var now = _timeProvider.GetUtcNow();
        if (!forceRefresh && !currentTokens.IsExpired(now, TimeSpan.FromMinutes(5))
            && SnapshotStillCurrent())
        {
            return currentTokens.AccessToken;
        }

        // Fast coalesce: if a specific rejected token was provided and the active token already differs,
        // another concurrent thread has already refreshed the token.
        if (rejectedAccessToken != null
            && !string.Equals(currentTokens.AccessToken, rejectedAccessToken, StringComparison.Ordinal)
            && SnapshotStillCurrent())
        {
            return currentTokens.AccessToken;
        }

        var tokenBeforeGate = currentTokens.AccessToken;

        string oldRefreshToken;
        long currentGen;
        Task<string>? existingRefreshTask = null;
        TaskCompletionSource<string>? refreshTcs = null;

        await _authGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_requiresReconnect)
            {
                throw new TraktAuthException("Trakt authentication requires reconnection.");
            }

            if (_tokens is null)
            {
                throw new TraktAuthException("Trakt is not connected.");
            }

            now = _timeProvider.GetUtcNow();
            if (!forceRefresh && !_tokens.IsExpired(now, TimeSpan.FromMinutes(5)))
            {
                return _tokens.AccessToken;
            }

            // Coalesce concurrent forced refresh calls under lock.
            if (rejectedAccessToken != null)
            {
                if (!string.Equals(_tokens.AccessToken, rejectedAccessToken, StringComparison.Ordinal))
                {
                    return _tokens.AccessToken;
                }
            }
            else if (forceRefresh && !string.Equals(_tokens.AccessToken, tokenBeforeGate, StringComparison.Ordinal))
            {
                return _tokens.AccessToken;
            }

            cancellationToken.ThrowIfCancellationRequested();
            currentGen = Interlocked.Read(ref _generation);

            // Coalesce onto an already in-flight refresh for the same generation without holding _authGate over HTTP I/O.
            if (_inFlightRefreshTask is { IsCompleted: false } inFlight && _inFlightRefreshGen == currentGen)
            {
                existingRefreshTask = inFlight;
                oldRefreshToken = string.Empty;
            }
            else
            {
                oldRefreshToken = _tokens.RefreshToken;
                refreshTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = refreshTcs.Task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                _inFlightRefreshTask = refreshTcs.Task;
                _inFlightRefreshGen = currentGen;
            }
        }
        finally
        {
            _authGate.Release();
        }

        if (existingRefreshTask is not null)
        {
            return await existingRefreshTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        // The shared refresh is detached from the first caller's cancellation:
        // cancelling that caller must neither fault coalesced waiters nor discard
        // a rotated token pair after Trakt already invalidated the old refresh
        // token. The owner waits on the shared task with its own token, exactly
        // like coalesced callers; persistence is gated on the session still
        // being the one that started the refresh (C-M2: a BeginDeviceAuth
        // supersede alone must not drop the rotated pair).
        _ = RunSharedRefreshAsync(refreshTcs!, oldRefreshToken, currentGen);
        return await refreshTcs!.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RunSharedRefreshAsync(
        TaskCompletionSource<string> refreshTcs,
        string oldRefreshToken,
        long currentGen)
    {
        try
        {
            await RunSharedRefreshCoreAsync(refreshTcs, oldRefreshToken, currentGen).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The shared refresh is detached: if anything outside the core's own handlers
            // throws, the TCS must still complete and the in-flight slot must clear, or
            // every later caller coalesces onto a task that never finishes.
            try
            {
                await _authGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    if (ReferenceEquals(_inFlightRefreshTask, refreshTcs.Task))
                    {
                        _inFlightRefreshTask = null;
                    }
                }
                finally
                {
                    _authGate.Release();
                }
            }
            catch
            {
                // Best effort only; completing the TCS below is the critical part.
            }

            refreshTcs.TrySetException(new TraktAuthException(
                "Token refresh failed unexpectedly. Existing session preserved.", ex));
        }
    }

    private async Task RunSharedRefreshCoreAsync(
        TaskCompletionSource<string> refreshTcs,
        string oldRefreshToken,
        long currentGen)
    {
        TraktTokenPair newTokens;
        try
        {
            newTokens = await _authClient.RefreshTokenAsync(
                _config.ClientId,
                _config.RedirectUri,
                oldRefreshToken,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (TraktInvalidGrantException ex)
        {
            TraktAuthException authEx;
            await _authGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (ReferenceEquals(_inFlightRefreshTask, refreshTcs.Task))
                {
                    _inFlightRefreshTask = null;
                }

                if (Interlocked.Read(ref _generation) != currentGen && !SessionStillCurrentLocked(oldRefreshToken))
                {
                    authEx = new TraktAuthException("Authentication flow superseded or disconnected.", ex);
                }
                else
                {
                    // C-M2: the stored pair is dead even if a device-auth
                    // flow superseded this refresh generation. Mark
                    // requires-reconnect (so abandoning the reconnect does
                    // not leave a Connected state on a dead pair) but keep
                    // the in-progress device flow alive to replace it.
                    ApplyRequiresReconnectLocked(
                        throwOnStoreFailure: false,
                        preserveDeviceFlow: DeviceFlowActiveOrStartingLocked);
                    authEx = new TraktAuthException("Trakt authorization grant is invalid or expired. Reconnect required.", ex);
                }
            }
            finally
            {
                _authGate.Release();
            }

            refreshTcs.TrySetException(authEx);
            return;
        }
        catch (Exception ex)
        {
            await _authGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (ReferenceEquals(_inFlightRefreshTask, refreshTcs.Task))
                {
                    _inFlightRefreshTask = null;
                }
            }
            finally
            {
                _authGate.Release();
            }

            // Transient network / server failure: do not destroy session or wipe credentials.
            // Keep existing _tokens and _state; waiters can retry.
            refreshTcs.TrySetException(new TraktAuthException(
                "Token refresh encountered a transient network failure. Existing session preserved.", ex));
            return;
        }

        await _authGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_inFlightRefreshTask, refreshTcs.Task))
            {
                _inFlightRefreshTask = null;
            }

            if (Interlocked.Read(ref _generation) != currentGen && !SessionStillCurrentLocked(oldRefreshToken))
            {
                refreshTcs.TrySetException(new TraktAuthException("Authentication flow superseded or disconnected."));
                return;
            }

            // Audit 2026-12-27 C-M2: generation mismatch with the session
            // still current means BeginDeviceAuthAsync superseded this
            // refresh (Disconnect/Reject/Complete replace or clear the
            // pair, so SessionStillCurrentLocked is false for them).
            // Trakt already rotated the refresh token server-side, so
            // dropping the new pair would strand the stored old pair dead
            // if the user abandons the reconnect. Persist it below; a
            // completed device flow overwrites it as usual.

            // Persist unconditionally once HTTP succeeded: the refresh token has
            // already rotated server-side, so honoring any caller's cancellation
            // here would strand the possibly-invalidated old pair on disk.
            var newPayload = new TraktCredentialPayload(
                _config.ClientId,
                newTokens.AccessToken,
                newTokens.RefreshToken,
                newTokens.TokenType,
                newTokens.ExpiresIn,
                newTokens.Scope,
                newTokens.CreatedAtUnixSeconds,
                _accountId,
                RequiresReconnect: false);

            try
            {
                _credentialStore.Write(newPayload);
                var verifySaved = _credentialStore.Read();
                if (verifySaved is null || verifySaved.RequiresReconnect ||
                    !string.Equals(verifySaved.AccessToken, newTokens.AccessToken, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Stored credential verification readback failed.");
                }

                _tokens = newTokens;
                _requiresReconnect = false;
                _state = TraktAuthState.ConnectedState(_accountId, _tokens.ExpiresAt);
                refreshTcs.TrySetResult(newTokens.AccessToken);
            }
            catch (Exception storeEx)
            {
                try { _credentialStore.Delete(); } catch (Exception deleteEx) { System.Diagnostics.Debug.WriteLine($"Failed to delete credentials on store failure: {deleteEx.Message}"); }
                // D-A10: bumping the generation here invalidated a pending
                // device flow's bound generation (polling/Begin threw
                // "superseded") while leaving _activeDeviceCode set — the
                // reconnect the user was mid-way through died for a store
                // failure on the OLD pair. Preserve the flow like the
                // invalid-grant path does; it replaces the pair on success.
                if (!DeviceFlowActiveOrStartingLocked)
                {
                    Interlocked.Increment(ref _generation);
                }
                _requiresReconnect = true;
                _tokens = null;
                _accountId = null;
                _state = TraktAuthState.RequiresReconnection;
                refreshTcs.TrySetException(new TraktAuthException(
                    "Failed to persist and verify refreshed Trakt credentials. Reconnect required.", storeEx));
            }
        }
        finally
        {
            _authGate.Release();
        }
    }

    // Caller holds _authGate. True while the pair that started a refresh is
    // still the live session pair (no disconnect/reject/replacement since).
    private bool SessionStillCurrentLocked(string refreshToken) =>
        !_requiresReconnect
        && _tokens is not null
        && string.Equals(_tokens.RefreshToken, refreshToken, StringComparison.Ordinal);

    private void ApplyRequiresReconnectLocked(bool throwOnStoreFailure, bool preserveDeviceFlow = false)
    {
        try
        {
            _credentialStore.Write(new TraktCredentialPayload(_config.ClientId, "", "", "bearer", 0,
                "public", _timeProvider.GetUtcNow().ToUnixTimeSeconds(), RequiresReconnect: true));
            if (_credentialStore.Read()?.RequiresReconnect != true)
                throw new TraktAuthException("Failed to verify rejected credential state.");
        }
        catch (Exception ex)
        {
            // If the marker cannot be saved, try to remove the rejected pair.
            try { _credentialStore.Delete(); } catch (Exception deleteEx) { System.Diagnostics.Debug.WriteLine($"Failed to delete credentials on reject error: {deleteEx.Message}"); }
            if (throwOnStoreFailure)
            {
                throw new TraktAuthException("Failed to persist rejected credential state. Reconnect required.", ex);
            }
        }
        finally
        {
            if (!preserveDeviceFlow)
            {
                Interlocked.Increment(ref _generation);
                _activeDeviceCode = null;
                Interlocked.Exchange(ref _activeSessionId, 0);
                _deviceFlowStartingSessionId = 0;
            }
            _inFlightRefreshTask = null;
            _tokens = null;
            _accountId = null;
            _requiresReconnect = true;
            _state = TraktAuthState.RequiresReconnection;
        }
    }

    public async Task RejectAccessTokenAsync(string rejectedAccessToken, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rejectedAccessToken);
        await _authGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A late rejection must not invalidate a replacement authorization.
            if (_tokens is null || !string.Equals(_tokens.AccessToken, rejectedAccessToken, StringComparison.Ordinal)) return;
            ApplyRequiresReconnectLocked(throwOnStoreFailure: true);
        }
        finally
        {
            _authGate.Release();
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        string? activeToken;
        Exception? storeFailure = null;

        await _authGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            activeToken = _tokens?.AccessToken;

            Interlocked.Increment(ref _generation);
            _activeDeviceCode = null;
            Interlocked.Exchange(ref _activeSessionId, 0);
            _deviceFlowStartingSessionId = 0;
            _inFlightRefreshTask = null;
            try
            {
                // A durable marker prevents a failed deletion from restoring a disconnected session.
                _credentialStore.Write(new TraktCredentialPayload(_config.ClientId, "", "", "bearer", 0,
                    "public", _timeProvider.GetUtcNow().ToUnixTimeSeconds(), RequiresReconnect: true));
                if (_credentialStore.Read()?.RequiresReconnect != true)
                    throw new TraktAuthException("Failed to verify disconnected credential state.");
                _credentialStore.Delete();
                if (_credentialStore.Read() is not null)
                    throw new TraktAuthException("Failed to verify credential removal.");
                _tokens = null;
                _accountId = null;
                _requiresReconnect = false;
                _state = TraktAuthState.NotConfigured;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to write disconnect marker: {ex.Message}");
                _tokens = null;
                _accountId = null;
                // Removal can still succeed when writing the protective marker was unavailable.
                var deleted = false;
                try
                {
                    _credentialStore.Delete();
                    if (_credentialStore.Read() is null)
                    {
                        _requiresReconnect = false;
                        _state = TraktAuthState.NotConfigured;
                        deleted = true;
                    }
                }
                catch (Exception deleteEx)
                {
                    System.Diagnostics.Debug.WriteLine($"Credential deletion retry failed: {deleteEx.Message}");
                }

                if (!deleted)
                {
                    _requiresReconnect = true;
                    _state = TraktAuthState.RequiresReconnection;
                    storeFailure = new TraktAuthException("Credential removal failed. Reconnect required.", ex);
                }
            }
        }
        finally
        {
            _authGate.Release();
        }

        if (!string.IsNullOrWhiteSpace(activeToken))
        {
            try
            {
                await _authClient.RevokeTokenAsync(_config.ClientId, activeToken, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Trakt token revocation failed during disconnect: {ex.Message}");
            }
        }

        if (storeFailure is not null)
        {
            throw storeFailure;
        }
    }

    public async Task<bool> RecordVerifiedAccountAsync(
        string accountId,
        string expectedAccessToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAccessToken);

        await _authGate.WaitAsync(cancellationToken);
        try
        {
            if (_tokens is null || _requiresReconnect)
            {
                return false;
            }

            if (!string.Equals(_tokens.AccessToken, expectedAccessToken, StringComparison.Ordinal))
            {
                return false;
            }

            var payload = new TraktCredentialPayload(
                _config.ClientId,
                _tokens.AccessToken,
                _tokens.RefreshToken,
                _tokens.TokenType,
                _tokens.ExpiresIn,
                _tokens.Scope,
                _tokens.CreatedAtUnixSeconds,
                accountId,
                RequiresReconnect: false);

            _credentialStore.Write(payload);

            var verified = _credentialStore.Read();
            if (verified is null || !string.Equals(verified.AccountId, accountId, StringComparison.Ordinal))
            {
                // Audit 2026-12-27 C-L10: the payload is already written, so
                // throwing here left memory (old account) and store (new
                // account) disagreeing until restart. Best-effort restore
                // of the previous payload so they agree again; if even that
                // fails, adopt the written account in memory.
                var previous = payload with { AccountId = _accountId };
                var restored = false;
                try
                {
                    _credentialStore.Write(previous);
                    var readback = _credentialStore.Read();
                    restored = readback is not null
                        && string.Equals(readback.AccountId, _accountId, StringComparison.Ordinal)
                        && string.Equals(readback.AccessToken, _tokens.AccessToken, StringComparison.Ordinal);
                }
                catch
                {
                    // Fall through to adopting the written account below.
                }

                if (!restored)
                {
                    _accountId = accountId;
                    _state = TraktAuthState.ConnectedState(_accountId, _tokens.ExpiresAt);
                }

                throw new TraktAuthException("Failed to verify persisted account ID in credential store.");
            }

            _accountId = accountId;
            _state = TraktAuthState.ConnectedState(_accountId, _tokens.ExpiresAt);
            return true;
        }
        finally
        {
            _authGate.Release();
        }
    }

}
