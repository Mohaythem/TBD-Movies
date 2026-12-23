using TBDMovies.Application.Contracts;
using TBDMovies.Application.Diagnostics;
using TBDMovies.Application.Dto;
using TBDMovies.Application.External;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Subtitles;
using TBDMovies.Domain.Configuration;

namespace TBDMovies.Application.Services;

public sealed class SettingsService : ISettingsUiActions
{
    public const string SecurityVacuumPendingKey = Configuration.SettingsKeys.SecurityVacuumPending;
    public const string SecurityL6BaselineVacuumedKey = Configuration.SettingsKeys.SecurityL6BaselineVacuumed;
    public const string LegacyTmdbPlaintextKey = Configuration.SettingsKeys.LegacyTmdbReadAccessToken;
    public const string LegacySubDlPlaintextKey = Configuration.SettingsKeys.LegacySubDlApiKey;
    public const string LegacyTmdbDpapiKey = Configuration.SettingsKeys.LegacyTmdbDpapiCredential;
    public const string LegacyTraktDpapiKey = Configuration.SettingsKeys.LegacyTraktDpapiCredential;

    private readonly ILibraryMaintenanceRepository _maintenanceRepository;
    private readonly IPosterCacheMaintenance? _posterCache;
    private readonly ISettingsRepository? _settings;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ITmdbCredentialStore? _credentialStore;
    private readonly ISubDlCredentialStore? _subDlCredentialStore;
    private readonly object _clearGate = new();
    private readonly SemaphoreSlim _credentialGate = new(1, 1);
    private readonly object _credentialStateGate = new();
    private readonly object _subDlStateGate = new();
    private string? _tmdbToken;
    private TmdbCredentialState _tmdbState = TmdbCredentialState.NotConfigured;
    private string? _subDlApiKey;

    public bool DeletedLegacySecretRowDuringStartup { get; }

    public SettingsService(
        ILibraryMaintenanceRepository maintenanceRepository,
        IPosterCacheMaintenance? posterCache = null,
        ISettingsRepository? settings = null,
        Func<DateTimeOffset>? clock = null,
        ITmdbCredentialStore? credentialStore = null,
        Func<string?>? environmentTokenProvider = null,
        ISubDlCredentialStore? subDlCredentialStore = null,
        bool deferStartupSecretReclaim = false)
    {
        _maintenanceRepository = maintenanceRepository;
        _posterCache = posterCache;
        _settings = settings;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _credentialStore = credentialStore;
        _subDlCredentialStore = subDlCredentialStore;

        var deletedLegacyRow = false;
        var vaultReadFailed = false;
        try
        {
            var rawStored = credentialStore?.Read();
            lock (_credentialStateGate)
            {
                if (string.IsNullOrWhiteSpace(rawStored))
                {
                    _tmdbToken = null;
                    _tmdbState = TmdbCredentialState.NotConfigured;
                }
                else
                {
                    var validStored = SanitizeAndValidateTmdbToken(rawStored);
                    if (validStored is not null)
                    {
                        _tmdbToken = validStored;
                        _tmdbState = TmdbCredentialState.Configured;
                    }
                    else
                    {
                        _tmdbToken = null;
                        _tmdbState = TmdbCredentialState.AuthenticationFailed;
                        SecurityDiagnostics.Record("SettingsService", "Stored TMDB credential failed ingress validation.");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            vaultReadFailed = true;
            SecurityDiagnostics.Record("SettingsService", $"Failed to read TMDB credential from protected store: {ex.GetType().Name}: {ex.Message}");
            lock (_credentialStateGate)
            {
                _tmdbToken = null;
                _tmdbState = TmdbCredentialState.StorageUnavailable;
            }
        }

        try
        {
            if (MigrateLegacyCredential(vaultReadFailed))
            {
                deletedLegacyRow = true;
            }
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("SettingsService", $"Legacy TMDB credential migration/cleanup failed: {ex.GetType().Name}: {ex.Message}");
            // Legacy cleanup cannot invalidate a credential already verified in protected storage.
            lock (_credentialStateGate)
            {
                if (_tmdbToken is null)
                {
                    _tmdbState = TmdbCredentialState.StorageUnavailable;
                }
            }
        }

        if (!vaultReadFailed)
        {
            // Only evaluate environment fallback when the secure vault is empty and legacy migration produced no token,
            // and only if the user hasn't explicitly removed their credentials.
            try
            {
                var explicitRemoval = string.Equals(settings?.Get("tmdb_explicitly_removed"), "true", StringComparison.Ordinal);
                lock (_credentialStateGate)
                {
                    if (_tmdbToken is null && _tmdbState == TmdbCredentialState.NotConfigured && !explicitRemoval && environmentTokenProvider != null)
                    {
                        var envToken = SanitizeAndValidateTmdbToken(environmentTokenProvider());
                        if (!string.IsNullOrWhiteSpace(envToken))
                        {
                            _tmdbToken = envToken;
                            _tmdbState = TmdbCredentialState.Configured;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                SecurityDiagnostics.Record("SettingsService", $"Environment TMDB token fallback failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (InitializeSubDlCredential())
        {
            deletedLegacyRow = true;
        }

        DeletedLegacySecretRowDuringStartup = deletedLegacyRow;
        if (!deferStartupSecretReclaim)
        {
            TryCompletePendingSecretReclaim(deletedLegacyRow);
        }
    }

    public static bool HasAnyRemainingLegacySecretRows(ISettingsRepository? settings)
    {
        if (settings is null)
        {
            return false;
        }

        return settings.Get(LegacyTmdbPlaintextKey) is not null
            || settings.Get(LegacySubDlPlaintextKey) is not null
            || settings.Get(LegacyTmdbDpapiKey) is not null
            || settings.Get(LegacyTraktDpapiKey) is not null;
    }

    public bool IsTmdbConfigured() { lock (_credentialStateGate) return _tmdbToken is not null; }
    public TmdbCredentialState GetTmdbCredentialState() { lock (_credentialStateGate) return _tmdbState; }
    public string? GetTmdbToken() { lock (_credentialStateGate) return _tmdbToken; }

    public bool IsSubDlConfigured() { lock (_subDlStateGate) return _subDlApiKey is not null; }
    public string? GetSubDlApiKey() { lock (_subDlStateGate) return _subDlApiKey; }

    public static string? SanitizeAndValidateTmdbToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim().Trim('"', '\'').Trim();
        if (trimmed.Length < 20 || trimmed.Length > 2048) return null;
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (c <= 0x20 || c > 0x7E) return null;
        }
        return trimmed;
    }

    public static string? SanitizeAndValidateSubDlApiKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim().Trim('"', '\'').Trim();
        if (trimmed.Length < 4 || trimmed.Length > 512) return null;
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (c <= 0x20 || c > 0x7E) return null;
        }
        return trimmed;
    }

    public bool SaveSubDlApiKey(string? apiKey)
    {
        var candidate = SanitizeAndValidateSubDlApiKey(apiKey);
        if (candidate is null || _subDlCredentialStore is null)
        {
            return false;
        }

        lock (_subDlStateGate)
        {
            string? previous;
            var previousInMemory = _subDlApiKey;
            try
            {
                previous = _subDlCredentialStore.Read();
            }
            catch (Exception ex)
            {
                SecurityDiagnostics.Record("SettingsService", $"Failed to read existing SubDL credential before save: {ex.GetType().Name}: {ex.Message}");
                return false;
            }

            try
            {
                _subDlCredentialStore.Write(candidate);
                if (!string.Equals(_subDlCredentialStore.Read(), candidate, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("SubDL credential roundtrip verification failed.");
                }

                _subDlApiKey = candidate;
            }
            catch (Exception ex)
            {
                SecurityDiagnostics.Record("SettingsService", $"Failed to save SubDL API key: {ex.GetType().Name}: {ex.Message}");
                var rollbackVerified = false;
                try
                {
                    if (previous is null) _subDlCredentialStore.Delete();
                    else _subDlCredentialStore.Write(previous);
                    rollbackVerified = string.Equals(_subDlCredentialStore.Read(), previous, StringComparison.Ordinal);
                }
                catch
                {
                    // Uncertain protected state; clear in-memory cache.
                }

                // Restore the sanitized in-memory value, not the raw vault bytes: the previous
                // vault content may be an unsanitized legacy form (quotes/whitespace) that was
                // never what callers were using.
                _subDlApiKey = rollbackVerified ? previousInMemory : null;
                return false;
            }

            try
            {
                if (_settings is { } settings)
                {
                    if (DeleteLegacyRowWithVacuumMarkerBestEffort(settings, LegacySubDlPlaintextKey, "SettingsService", diagnosticDataFolder: null, _clock))
                    {
                        CompleteSecretReclaimBestEffort();
                    }
                }
            }
            catch (Exception cleanupEx)
            {
                SecurityDiagnostics.Record("SettingsService", $"Post-save legacy SubDL SQLite cleanup failed: {cleanupEx.GetType().Name}: {cleanupEx.Message}");
            }

            return true;
        }
    }

    public bool RemoveSubDlApiKey()
    {
        if (_subDlCredentialStore is null)
        {
            PurgeLegacyPlaintextSecretBestEffort(LegacySubDlPlaintextKey);
            return false;
        }

        lock (_subDlStateGate)
        {
            var deletedFromVault = false;
            try
            {
                _subDlCredentialStore.Delete();
                deletedFromVault = true;
                _subDlApiKey = null;

                if (_subDlCredentialStore.Read() is not null)
                {
                    return false;
                }

                if (_settings is { } settings)
                {
                    if (DeleteLegacyRowWithVacuumMarkerBestEffort(settings, LegacySubDlPlaintextKey, "SettingsService", diagnosticDataFolder: null, _clock))
                    {
                        CompleteSecretReclaimBestEffort();
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                SecurityDiagnostics.Record("SettingsService", $"Failed to remove SubDL API key: {ex.GetType().Name}: {ex.Message}");
                if (deletedFromVault)
                {
                    _subDlApiKey = null;
                }
                return false;
            }
        }
    }

    public void RecordTmdbAuthenticationResult(string token, bool success)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        lock (_credentialStateGate)
        {
            if (!string.Equals(_tmdbToken, token, StringComparison.Ordinal)) return;
            _tmdbState = success ? TmdbCredentialState.Configured : TmdbCredentialState.AuthenticationFailed;
        }
    }

    public async Task<TmdbCredentialResult> SaveTmdbCredentialAsync(string credential, ITmdbCredentialValidator validator, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(validator);
        if (string.IsNullOrWhiteSpace(credential)) return new(false, TmdbCredentialFailure.Empty);
        var candidate = SanitizeAndValidateTmdbToken(credential);
        if (string.IsNullOrWhiteSpace(candidate)) return new(false, TmdbCredentialFailure.Empty);

        await _credentialGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ConnectionTestResult validation;
            try
            {
                validation = await validator.ValidateCredentialAsync(candidate, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);
                return new(false, TmdbCredentialFailure.Timeout);
            }
            catch (System.Net.Http.HttpRequestException) { return new(false, TmdbCredentialFailure.Network); }
            catch (Exception) { return new(false, TmdbCredentialFailure.Service); }
            if (!validation.Success)
            {
                return new(false, validation.FailureKind switch
                {
                    MetadataFailureKind.Authentication => TmdbCredentialFailure.Authentication,
                    MetadataFailureKind.Network => TmdbCredentialFailure.Network,
                    MetadataFailureKind.Timeout => TmdbCredentialFailure.Timeout,
                    _ => TmdbCredentialFailure.Service
                });
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (_credentialStore is null) return new(false, TmdbCredentialFailure.Storage);
            string? previous;
            try
            {
                previous = _credentialStore.Read();
            }
            catch (Exception ex)
            {
                SecurityDiagnostics.Record("SettingsService", $"Failed to read existing TMDB credential before save: {ex.GetType().Name}: {ex.Message}");
                return new(false, TmdbCredentialFailure.Storage);
            }

            TmdbCredentialState previousState;
            string? previousInMemoryToken;
            lock (_credentialStateGate) { previousState = _tmdbState; previousInMemoryToken = _tmdbToken; }

            try
            {
                _credentialStore.Write(candidate);
                if (!string.Equals(_credentialStore.Read(), candidate, StringComparison.Ordinal))
                    throw new InvalidOperationException("TMDB credential roundtrip verification failed.");

                lock (_credentialStateGate) { _tmdbToken = candidate; _tmdbState = TmdbCredentialState.Configured; }
            }
            catch (Exception ex)
            {
                SecurityDiagnostics.Record("SettingsService", $"Failed to save TMDB credential: {ex.GetType().Name}: {ex.Message}");
                var rollbackVerified = false;
                try
                {
                    if (previous is null) _credentialStore.Delete(); else _credentialStore.Write(previous);
                    rollbackVerified = string.Equals(_credentialStore.Read(), previous, StringComparison.Ordinal);
                }
                catch { /* The protected state is uncertain. Do not keep using a stale token. */ }
                lock (_credentialStateGate)
                {
                    // Restore the previous in-memory token/state pair, not the raw vault value:
                    // with an empty vault and a working environment-fallback token, restoring
                    // `previous` (null) alongside previousState (Configured) left a contradictory
                    // state and dropped the still-valid fallback token for the session.
                    _tmdbToken = rollbackVerified ? previousInMemoryToken : null;
                    _tmdbState = rollbackVerified ? previousState : TmdbCredentialState.StorageUnavailable;
                }
                return new(false, TmdbCredentialFailure.Storage);
            }

            if (_settings is { } settings)
            {
                try
                {
                    settings.Delete("tmdb_explicitly_removed");
                }
                catch (Exception cleanupEx)
                {
                    SecurityDiagnostics.Record("SettingsService", $"Post-save tmdb_explicitly_removed cleanup failed: {cleanupEx.GetType().Name}: {cleanupEx.Message}");
                }

                var deletedLegacyPlaintext = false;
                try
                {
                    deletedLegacyPlaintext = DeleteLegacyRowWithVacuumMarkerBestEffort(
                        settings,
                        LegacyTmdbPlaintextKey,
                        "SettingsService",
                        diagnosticDataFolder: null,
                        _clock);
                }
                catch (Exception cleanupEx)
                {
                    SecurityDiagnostics.Record("SettingsService", $"Post-save legacy TMDB SQLite cleanup failed: {cleanupEx.GetType().Name}: {cleanupEx.Message}");
                }

                if (deletedLegacyPlaintext)
                {
                    CompleteSecretReclaimBestEffort();
                }
            }

            return new(true, TmdbCredentialFailure.None);
        }
        finally { _credentialGate.Release(); }
    }

    public async Task<bool> RemoveTmdbCredentialAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _credentialGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_credentialStore is null)
            {
                lock (_credentialStateGate)
                {
                    _tmdbToken = null;
                    _tmdbState = TmdbCredentialState.NotConfigured;
                }
                PurgeLegacyTmdbWhenStoreNullBestEffort();
                return false;
            }

            var deleted = false;
            try
            {
                // SEC-04: Never write legacy SQLite tokens into Credential Manager during removal, and execute
                // vault + SQLite deletion non-cancellably once mutation starts so cancellation cannot leave a secret behind.
                _credentialStore.Delete();
                deleted = true;
                lock (_credentialStateGate) { _tmdbToken = null; _tmdbState = TmdbCredentialState.StorageUnavailable; }
                if (_credentialStore.Read() is not null) return false;

                var deletedLegacyPlaintext = false;
                if (_settings is { } settings)
                {
                    deletedLegacyPlaintext = DeleteLegacyRowWithVacuumMarkerBestEffort(
                        settings,
                        LegacyTmdbPlaintextKey,
                        "SettingsService",
                        diagnosticDataFolder: null,
                        _clock);
                }

                try
                {
                    _settings?.Set("tmdb_explicitly_removed", "true", _clock());
                }
                catch (Exception flagEx)
                {
                    SecurityDiagnostics.Record("SettingsService", $"Failed to set tmdb_explicitly_removed flag: {flagEx.GetType().Name}: {flagEx.Message}");
                }

                if (deletedLegacyPlaintext)
                {
                    CompleteSecretReclaimBestEffort();
                }

                lock (_credentialStateGate) { _tmdbToken = null; _tmdbState = TmdbCredentialState.NotConfigured; }
                return true;
            }
            catch (Exception ex)
            {
                SecurityDiagnostics.Record("SettingsService", $"Failed to remove TMDB credential: {ex.GetType().Name}: {ex.Message}");
                if (deleted)
                    lock (_credentialStateGate) { _tmdbToken = null; _tmdbState = TmdbCredentialState.StorageUnavailable; }
                return false;
            }
        }
        finally { _credentialGate.Release(); }
    }

    public Task<ConnectionTestResult> TestTmdbConnectionAsync(IMetadataProvider provider, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return provider.TestConnectionAsync(cancellationToken);
    }

    private bool MigrateLegacyCredential(bool vaultReadFailed)
    {
        if (_settings is not { } settings) return false;
        var rawLegacy = settings.Get(LegacyTmdbPlaintextKey);
        if (rawLegacy is null) return false;

        // Purge empty, whitespace, or invalid legacy rows even when the vault is unconfigured or transiently
        // unreadable so corrupt rows never block HasAnyRemainingLegacySecretRows or trigger perpetual VACUUM loops.
        var sanitizedLegacy = SanitizeAndValidateTmdbToken(rawLegacy);
        if (sanitizedLegacy is null)
        {
            SecurityDiagnostics.Record("SettingsService", "Purging invalid legacy plaintext TMDB token without writing to vault.");
            return DeleteLegacyRowWithVacuumMarkerBestEffort(settings, LegacyTmdbPlaintextKey, "SettingsService", diagnosticDataFolder: null, _clock);
        }

        // Strictly preserve valid legacy secret rows whenever the protected store is null or transiently unreadable.
        if (_credentialStore is null || vaultReadFailed)
        {
            return false;
        }

        // A successful startup read already verified the existing protected value. It wins
        // over an obsolete settings value, including after an interrupted migration.
        if (GetTmdbToken() is not null)
        {
            return DeleteLegacyRowWithVacuumMarkerBestEffort(settings, LegacyTmdbPlaintextKey, "SettingsService", diagnosticDataFolder: null, _clock);
        }

        // Capture the current vault content (empty, or an invalid value that failed ingress
        // validation) so a failed write/verify can be rolled back instead of leaving a
        // half-migrated vault value behind while the legacy row is preserved.
        var previousVaultValue = _credentialStore.Read();
        try
        {
            _credentialStore.Write(sanitizedLegacy);
            if (!string.Equals(_credentialStore.Read(), sanitizedLegacy, StringComparison.Ordinal))
                throw new InvalidOperationException("Credential roundtrip verification failed.");
        }
        catch
        {
            try
            {
                if (previousVaultValue is null) _credentialStore.Delete();
                else _credentialStore.Write(previousVaultValue);
            }
            catch
            {
                // Rollback is best effort; the legacy row still exists and the next startup
                // re-runs migration (a vault value that verifies wins, otherwise legacy wins).
            }
            throw;
        }
        lock (_credentialStateGate) { _tmdbToken = sanitizedLegacy; _tmdbState = TmdbCredentialState.Configured; }
        return DeleteLegacyRowWithVacuumMarkerBestEffort(settings, LegacyTmdbPlaintextKey, "SettingsService", diagnosticDataFolder: null, _clock);
    }

    public static bool MigrateLegacySubDlPlaintext(
        ISettingsRepository settings,
        ISubDlCredentialStore store,
        string? diagnosticDataFolder = null,
        Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(store);

        string? rawLegacy;
        try
        {
            rawLegacy = settings.Get(LegacySubDlPlaintextKey);
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record(
                "SubDlCredentialStore",
                $"Failed to inspect legacy SubDL plaintext row: {ex.GetType().Name}: {ex.Message}",
                diagnosticDataFolder);
            return false;
        }

        if (rawLegacy is null)
        {
            return false;
        }

        var vaultReadFailed = false;
        string? stored = null;
        try
        {
            stored = SanitizeAndValidateSubDlApiKey(store.Read());
        }
        catch (Exception ex)
        {
            vaultReadFailed = true;
            SecurityDiagnostics.Record(
                "SubDlCredentialStore",
                $"Failed to read SubDL API key from protected store during migration: {ex.GetType().Name}: {ex.Message}",
                diagnosticDataFolder);
        }

        return MigrateLegacySubDlAfterInitialRead(
            settings,
            rawLegacy,
            store,
            vaultReadFailed,
            ref stored,
            "SubDlCredentialStore",
            diagnosticDataFolder,
            clock);
    }

    private bool InitializeSubDlCredential()
    {
        var subDlReadFailed = false;
        string? stored = null;
        if (_subDlCredentialStore is not null)
        {
            try
            {
                stored = SanitizeAndValidateSubDlApiKey(_subDlCredentialStore.Read());
            }
            catch (Exception ex)
            {
                subDlReadFailed = true;
                SecurityDiagnostics.Record("SettingsService", $"Failed to read SubDL API key from protected store: {ex.GetType().Name}: {ex.Message}");
            }
        }

        lock (_subDlStateGate)
        {
            _subDlApiKey = stored;
        }

        if (_settings is not { } settings)
        {
            return false;
        }

        string? rawLegacy;
        try
        {
            rawLegacy = settings.Get(LegacySubDlPlaintextKey);
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("SettingsService", $"Failed to inspect legacy SubDL plaintext row: {ex.GetType().Name}: {ex.Message}");
            return false;
        }

        if (rawLegacy is null)
        {
            return false;
        }

        var deleted = MigrateLegacySubDlAfterInitialRead(
            settings,
            rawLegacy,
            _subDlCredentialStore,
            subDlReadFailed,
            ref stored,
            "SettingsService",
            diagnosticDataFolder: null,
            _clock);

        lock (_subDlStateGate)
        {
            _subDlApiKey = stored;
        }

        return deleted;
    }

    private static bool MigrateLegacySubDlAfterInitialRead(
        ISettingsRepository settings,
        string rawLegacy,
        ISubDlCredentialStore? store,
        bool vaultReadFailed,
        ref string? storedInVault,
        string diagnosticCategory,
        string? diagnosticDataFolder,
        Func<DateTimeOffset>? clock)
    {
        var sanitizedLegacy = SanitizeAndValidateSubDlApiKey(rawLegacy);
        if (sanitizedLegacy is null)
        {
            return DeleteLegacyRowWithVacuumMarkerBestEffort(
                settings,
                LegacySubDlPlaintextKey,
                diagnosticCategory,
                diagnosticDataFolder,
                clock);
        }

        if (store is null || vaultReadFailed)
        {
            return false;
        }

        if (storedInVault is null)
        {
            string? previousVaultValue;
            try
            {
                previousVaultValue = store.Read();
            }
            catch (Exception ex)
            {
                SecurityDiagnostics.Record(
                    diagnosticCategory,
                    $"Deferred legacy SubDL API key migration due to vault error: {ex.GetType().Name}: {ex.Message}",
                    diagnosticDataFolder);
                return false;
            }

            try
            {
                store.Write(sanitizedLegacy);
                if (!string.Equals(SanitizeAndValidateSubDlApiKey(store.Read()), sanitizedLegacy, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("SubDL credential roundtrip verification failed.");
                }

                storedInVault = sanitizedLegacy;
            }
            catch (Exception ex)
            {
                // Roll the vault back: a half-written value left behind would sanitize to a
                // non-null garbage key on the next startup, and migration would then delete
                // the still-valid legacy row without ever migrating it.
                try
                {
                    if (previousVaultValue is null) store.Delete();
                    else store.Write(previousVaultValue);
                }
                catch
                {
                    // Best effort only; legacy row is preserved either way.
                }

                SecurityDiagnostics.Record(
                    diagnosticCategory,
                    $"Deferred legacy SubDL API key migration due to vault error: {ex.GetType().Name}: {ex.Message}",
                    diagnosticDataFolder);
                return false;
            }
        }

        return DeleteLegacyRowWithVacuumMarkerBestEffort(
            settings,
            LegacySubDlPlaintextKey,
            diagnosticCategory,
            diagnosticDataFolder,
            clock);
    }

    public static bool DeleteLegacyRowWithVacuumMarkerBestEffort(
        ISettingsRepository settings,
        string key,
        string diagnosticCategory,
        string? diagnosticDataFolder,
        Func<DateTimeOffset>? clock)
    {
        ArgumentNullException.ThrowIfNull(settings);

        try
        {
            if (settings.Get(key) is null)
            {
                return false;
            }
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record(
                diagnosticCategory,
                $"Failed to inspect existing legacy row '{key}' before deletion: {ex.GetType().Name}: {ex.Message}",
                diagnosticDataFolder);
            return false;
        }

        bool hadPending;
        try
        {
            hadPending = string.Equals(
                settings.Get(SecurityVacuumPendingKey),
                "1",
                StringComparison.Ordinal);
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record(
                diagnosticCategory,
                $"Aborting legacy secret row deletion; failed to inspect existing security_vacuum_pending before '{key}' deletion: {ex.GetType().Name}: {ex.Message}",
                diagnosticDataFolder);
            return false;
        }

        var now = clock ?? (static () => DateTimeOffset.UtcNow);
        try
        {
            settings.Set(SecurityVacuumPendingKey, "1", now());
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record(
                diagnosticCategory,
                $"Aborting legacy secret row deletion; failed to set security_vacuum_pending before '{key}' deletion: {ex.GetType().Name}: {ex.Message}",
                diagnosticDataFolder);
            return false;
        }

        try
        {
            settings.Delete(key);
            return true;
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record(
                diagnosticCategory,
                $"Failed to delete legacy secret row '{key}': {ex.GetType().Name}: {ex.Message}",
                diagnosticDataFolder);

            if (!hadPending)
            {
                try
                {
                    if (settings.Get(key) is not null)
                    {
                        settings.Delete(SecurityVacuumPendingKey);
                    }
                }
                catch (Exception rollbackEx)
                {
                    SecurityDiagnostics.Record(
                        diagnosticCategory,
                        $"Failed to rollback security_vacuum_pending marker after failed '{key}' deletion: {rollbackEx.GetType().Name}: {rollbackEx.Message}",
                        diagnosticDataFolder);
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Completes the startup secret page reclamation and one-time [L6] pre-existing DB baseline VACUUM state machine.
    /// Never marks baseline complete or clears <c>security_vacuum_pending</c> while legacy secret rows remain or
    /// <see cref="ILibraryMaintenanceRepository.ReclaimSecretPages" /> fails.
    /// </summary>
    public static void CompleteStartupSecretReclaim(
        ISettingsRepository settings,
        ILibraryMaintenanceRepository maintenance,
        bool dbExistedBeforeMigrate,
        bool deletedLegacyRowDuringStartup,
        string? diagnosticDataFolder = null,
        Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(maintenance);

        var now = clock ?? (static () => DateTimeOffset.UtcNow);
        try
        {
            var vacuumPending = string.Equals(
                settings.Get(SecurityVacuumPendingKey),
                "1",
                StringComparison.Ordinal);

            if (!dbExistedBeforeMigrate && !deletedLegacyRowDuringStartup && !vacuumPending)
            {
                if (!HasAnyRemainingLegacySecretRows(settings))
                {
                    settings.Set(SecurityL6BaselineVacuumedKey, "1", now());
                }
                return;
            }

            var needsBaselineReclaim = dbExistedBeforeMigrate
                && !string.Equals(settings.Get(SecurityL6BaselineVacuumedKey), "1", StringComparison.Ordinal);

            if (!deletedLegacyRowDuringStartup && !vacuumPending && !needsBaselineReclaim)
            {
                return;
            }

            if (maintenance.ReclaimSecretPages())
            {
                if (!HasAnyRemainingLegacySecretRows(settings))
                {
                    settings.Delete(SecurityVacuumPendingKey);
                    settings.Set(SecurityL6BaselineVacuumedKey, "1", now());
                }
            }
            else
            {
                SecurityDiagnostics.Record(
                    "SettingsService",
                    "Startup secret page reclamation incomplete; retaining pending marker for retry.",
                    diagnosticDataFolder);
                if (deletedLegacyRowDuringStartup && !vacuumPending)
                {
                    settings.Set(SecurityVacuumPendingKey, "1", now());
                }
            }
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record(
                "SettingsService",
                $"CompleteStartupSecretReclaim failed: {ex.GetType().Name}: {ex.Message}",
                diagnosticDataFolder);
        }
    }

    private void PurgeLegacyTmdbWhenStoreNullBestEffort()
    {
        if (_settings is not { } settings)
        {
            return;
        }

        var purged = DeleteLegacyRowWithVacuumMarkerBestEffort(settings, LegacyTmdbPlaintextKey, "SettingsService", diagnosticDataFolder: null, _clock);
        try
        {
            settings.Set("tmdb_explicitly_removed", "true", _clock());
        }
        catch (Exception flagEx)
        {
            SecurityDiagnostics.Record("SettingsService", $"Failed to set tmdb_explicitly_removed flag: {flagEx.GetType().Name}: {flagEx.Message}");
        }

        if (purged)
        {
            CompleteSecretReclaimBestEffort();
        }
    }

    private void PurgeLegacyPlaintextSecretBestEffort(string key)
    {
        if (_settings is not { } settings)
        {
            return;
        }

        if (DeleteLegacyRowWithVacuumMarkerBestEffort(settings, key, "SettingsService", diagnosticDataFolder: null, _clock))
        {
            CompleteSecretReclaimBestEffort();
        }
    }

    private void MarkSecretReclaimPendingBestEffort()
    {
        try
        {
            _settings?.Set(SecurityVacuumPendingKey, "1", _clock());
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("SettingsService", $"Failed to persist security_vacuum_pending marker: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void CompleteSecretReclaimBestEffort()
    {
        try
        {
            if (_maintenanceRepository.ReclaimSecretPages())
            {
                if (!HasAnyRemainingLegacySecretRows(_settings))
                {
                    _settings?.Delete(SecurityVacuumPendingKey);
                }
            }
            else
            {
                MarkSecretReclaimPendingBestEffort();
            }
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("SettingsService", $"Failed to complete secret page reclaim: {ex.GetType().Name}: {ex.Message}");
            MarkSecretReclaimPendingBestEffort();
        }
    }

    private void TryCompletePendingSecretReclaim(bool forceReclaim)
    {
        var shouldReclaim = forceReclaim;
        if (!shouldReclaim)
        {
            try
            {
                shouldReclaim = string.Equals(_settings?.Get(SecurityVacuumPendingKey), "1", StringComparison.Ordinal);
            }
            catch (Exception ex)
            {
                SecurityDiagnostics.Record("SettingsService", $"Failed to inspect security_vacuum_pending marker: {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (shouldReclaim)
        {
            CompleteSecretReclaimBestEffort();
        }
    }

    public ClearLibraryDataResult ClearLibraryData()
    {
        if (!Monitor.TryEnter(_clearGate))
            throw new InvalidOperationException("TBDMovies is busy with another catalog clear.");
        // Exclude credential save/remove (and their legacy-row cleanup + secret-page VACUUM)
        // from running concurrently with the catalog clear. Non-blocking: report busy rather
        // than queue behind a network credential validation. Lock order is always
        // _clearGate -> _credentialGate -> _subDlStateGate; no path acquires them in reverse.
        if (!_credentialGate.Wait(0))
        {
            Monitor.Exit(_clearGate);
            throw new InvalidOperationException("TBDMovies is busy with a credential operation.");
        }
        if (!Monitor.TryEnter(_subDlStateGate, 250))
        {
            _credentialGate.Release();
            Monitor.Exit(_clearGate);
            throw new InvalidOperationException("TBDMovies is busy with a credential operation.");
        }
        try
        {
            var counts = _maintenanceRepository.ClearCatalog();
            var posterFiles = 0;
            string? warning = null;
            try
            {
                posterFiles = _posterCache?.Clear() ?? 0;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                SecurityDiagnostics.Record("SettingsService", $"Poster cache cleanup incomplete during ClearLibraryData: {exception.GetType().Name}: {exception.Message}");
                warning = "POSTER_CACHE_CLEANUP_FAILED";
            }
            return new ClearLibraryDataResult(
                counts.Movies,
                counts.MediaFiles,
                counts.MetadataEntries,
                posterFiles,
                warning,
                counts.Shows,
                counts.Seasons,
                counts.Episodes);
        }
        finally
        {
            Monitor.Exit(_subDlStateGate);
            _credentialGate.Release();
            Monitor.Exit(_clearGate);
        }
    }

    public UiLanguage CurrentUiLanguage()
    {
        var raw = _settings?.Get(Configuration.SettingsKeys.UiLanguage);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return UiLanguage.English;
        }

        var normalized = raw.Trim();
        if (string.Equals(normalized, "ar", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "arabic", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("ar-", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("ar_", StringComparison.OrdinalIgnoreCase))
        {
            return UiLanguage.Arabic;
        }

        return UiLanguage.English;
    }

    public UiLanguage SetUiLanguage(UiLanguage language)
    {
        if (!Enum.IsDefined(language)) throw new ArgumentOutOfRangeException(nameof(language));
        _settings?.Set(Configuration.SettingsKeys.UiLanguage, language == UiLanguage.Arabic ? "ar" : "en", _clock());
        return language;
    }

    public static string NormalizePreferredSubtitleLanguage(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "ar,en";
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "ar" or "arabic" => "ar",
            "en" or "english" => "en",
            _ => "ar,en"
        };
    }

    public string CurrentPreferredSubtitleLanguage() =>
        NormalizePreferredSubtitleLanguage(_settings?.Get(Configuration.SettingsKeys.PreferredSubtitleLanguage));

    public string SetPreferredSubtitleLanguage(string? preference)
    {
        var normalized = NormalizePreferredSubtitleLanguage(preference);
        _settings?.Set(Configuration.SettingsKeys.PreferredSubtitleLanguage, normalized, _clock());
        return normalized;
    }

    public UiTheme CurrentUiTheme() => (_settings?.Get(Configuration.SettingsKeys.UiTheme))?.Trim().ToLowerInvariant() switch
    {
        "dark" or "charcoal" => UiTheme.Dark,
        "light" or "light_blue" => UiTheme.Light,
        "slate" or "main" or "deep_ink" or "system" => UiTheme.Slate,
        _ => UiTheme.Slate
    };

    public UiTheme SetUiTheme(UiTheme theme)
    {
        if (!Enum.IsDefined(theme)) throw new ArgumentOutOfRangeException(nameof(theme));
        var normalized = theme == UiTheme.Main ? UiTheme.Slate : theme;
        _settings?.Set(Configuration.SettingsKeys.UiTheme, normalized.ToString().ToLowerInvariant(), _clock());
        return normalized;
    }
}
