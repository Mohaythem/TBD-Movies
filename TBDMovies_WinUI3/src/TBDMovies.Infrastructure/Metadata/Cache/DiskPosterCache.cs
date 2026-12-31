using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.External;
using TBDMovies.Domain.Core.Safety;

namespace TBDMovies.Infrastructure.Metadata.Cache;

public sealed class DiskPosterCache : IPosterService, IPosterCacheMaintenance, IDisposable
{
    public const long DefaultMaxPosterSizeBytes = 10 * 1024 * 1024; // 10 MB limit to prevent disk flooding
    public const long MaxPosterSizeBytes = DefaultMaxPosterSizeBytes;
    public const long DefaultMaxCacheSizeBytes = 256 * 1024 * 1024; // 256 MB LRU cache boundary
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(15);

    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();
    private readonly ConcurrentDictionary<string, InFlightDownload> _inFlight = new();
    private readonly ConcurrentDictionary<string, string> _pathIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _cacheDirectory;
    private readonly string _fullCacheRoot;
    private readonly string _fullCacheRootWithSep;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _imageBaseUrl;
    private readonly string _defaultPosterSize;
    private readonly long _maxPosterSizeBytes;
    private int _downloadsSincePrune;
    private long _indexGeneration;
    // Audit 2026-12-27 C-M3: downloads are generation-stamped; Clear/Dispose
    // bump the generation and cancel in-flight entries so a download that
    // lands afterwards cannot resurrect a cleared poster or race a fresh
    // download of the same reference. _cacheMutationLock serializes the
    // final move+index against Clear's file deletion.
    private readonly object _cacheMutationLock = new();
    private long _downloadGeneration;
    private int _disposed;

    public DiskPosterCache(
        string cacheDirectory,
        HttpClient? httpClient = null,
        string imageBaseUrl = "https://image.tmdb.org/t/p/",
        string defaultPosterSize = "w500",
        long maxPosterSizeBytes = DefaultMaxPosterSizeBytes)
    {
        if (string.IsNullOrWhiteSpace(cacheDirectory))
        {
            throw new ArgumentException("cacheDirectory must be provided", nameof(cacheDirectory));
        }

        if (maxPosterSizeBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPosterSizeBytes), "maxPosterSizeBytes must be greater than zero.");
        }

        // Audit 2026-12-30 L6: mirror SubDlClient — poster fetches must
        // never downgrade to cleartext or a userinfo-bearing base URL if a
        // future caller/settings knob supplies one. Null/blank keeps the
        // default, as before. Validated before any directory is created.
        var candidateImageBase = string.IsNullOrWhiteSpace(imageBaseUrl) ? "https://image.tmdb.org/t/p/" : imageBaseUrl.Trim();
        if (!Uri.TryCreate(candidateImageBase, UriKind.Absolute, out var imageBaseUri) ||
            !string.Equals(imageBaseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(imageBaseUri.UserInfo) ||
            // Review S7: reject hostless (https:foo) and query/fragment bases.
            string.IsNullOrEmpty(imageBaseUri.Host) ||
            !string.IsNullOrEmpty(imageBaseUri.Query) ||
            !string.IsNullOrEmpty(imageBaseUri.Fragment))
        {
            throw new ArgumentException("Poster image base URL must be a valid HTTPS URL.", nameof(imageBaseUrl));
        }

        _cacheDirectory = cacheDirectory;
        _fullCacheRoot = Path.GetFullPath(_cacheDirectory);
        _fullCacheRootWithSep = _fullCacheRoot.EndsWith(Path.DirectorySeparatorChar) || _fullCacheRoot.EndsWith(Path.AltDirectorySeparatorChar)
            ? _fullCacheRoot
            : _fullCacheRoot + Path.DirectorySeparatorChar;
        _imageBaseUrl = candidateImageBase;
        _defaultPosterSize = defaultPosterSize ?? "w500";
        _maxPosterSizeBytes = maxPosterSizeBytes;

        if (httpClient == null)
        {
            _httpClient = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }

        try
        {
            _httpClient.Timeout = TimeSpan.FromSeconds(15);
        }
        catch
        {
            // Ignore if timeout cannot be configured on shared client
        }

        Directory.CreateDirectory(_cacheDirectory);
    }

    /// <summary>
    /// Pure in-memory lookup against the already-populated poster path index.
    /// Never performs synchronous disk I/O (safe to call from UI data-binding getters).
    /// </summary>
    public string? TryGetCachedPosterPathInMemory(string provider, string reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        var path = GetTargetPath(provider, reference);
        if (path == null)
        {
            return null;
        }

        if (_pathIndex.TryGetValue(path, out var indexedPath))
        {
            return indexedPath;
        }

        // Legacy (pre-hash) file name, indexed by WarmPathIndex.
        var legacyPath = GetLegacyTargetPath(reference);
        return legacyPath is not null && _pathIndex.TryGetValue(legacyPath, out var legacyIndexed)
            ? legacyIndexed
            : null;
    }

    /// <summary>
    /// Scans the poster cache directory on a background thread and populates the in-memory path index
    /// so UI card bindings can resolve previously cached posters without synchronous disk I/O.
    /// </summary>
    public int WarmPathIndex(CancellationToken cancellationToken = default)
    {
        var generation = Interlocked.Read(ref _indexGeneration);
        try
        {
            if (!Directory.Exists(_cacheDirectory))
            {
                return 0;
            }

            var dir = new DirectoryInfo(_cacheDirectory);
            if (IsReparsePoint(dir))
            {
                return 0;
            }

            var added = 0;
            foreach (var file in dir.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Interlocked.Read(ref _indexGeneration) != generation)
                {
                    break;
                }

                if (!file.Name.StartsWith("tmdb_", StringComparison.OrdinalIgnoreCase)
                    || IsReparsePoint(file))
                {
                    continue;
                }

                try
                {
                    // Review 2026-12-31: skip oversized files too — the
                    // in-memory index is returned unchecked to UI cards,
                    // so warming an over-cap file bypassed the D-M2 size
                    // cap until GetCachedPosterPath happened to prune it.
                    if (file.Length <= 0 || file.Length > _maxPosterSizeBytes)
                    {
                        continue;
                    }

                    var fullPath = Path.GetFullPath(file.FullName);
                    if (Interlocked.Read(ref _indexGeneration) == generation
                        && fullPath.StartsWith(_fullCacheRootWithSep, StringComparison.OrdinalIgnoreCase)
                        && _pathIndex.TryAdd(fullPath, fullPath))
                    {
                        added++;
                    }
                }
                catch
                {
                    // Skip unreadable or concurrently deleted cache entries
                }
            }

            return added;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return 0;
        }
    }

    public string? GetCachedPosterPath(string provider, string reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        var path = GetTargetPath(provider, reference);
        if (path == null)
        {
            return null;
        }

        // Current hashed name first, then the legacy name so posters cached
        // before the C-L4 rename keep resolving instead of re-downloading.
        foreach (var candidate in new[] { path, GetLegacyTargetPath(reference) })
        {
            if (candidate is null)
            {
                continue;
            }

            if (_pathIndex.TryGetValue(candidate, out var indexedPath))
            {
                // The index can outlive the file (external delete, racing prune/clear
                // from another instance): returning a stale path here makes
                // EnsurePosterCachedAsync report "cached" forever and never
                // re-download. Verify and evict instead.
                try
                {
                    if (IsUsableCachedFile(indexedPath))
                    {
                        return indexedPath;
                    }
                }
                catch
                {
                    // Fall through to eviction + disk check below.
                }

                _pathIndex.TryRemove(candidate, out _);
            }

            if (IsUsableCachedFile(candidate))
            {
                _pathIndex[candidate] = candidate;
                return candidate;
            }
        }

        return null;
    }

    public Task<string?> EnsurePosterCachedAsync(string provider, string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference) || Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromResult<string?>(null);
        }

        var cached = GetCachedPosterPath(provider, reference);
        if (cached != null)
        {
            return Task.FromResult<string?>(cached);
        }

        var cacheKey = string.Concat(provider, ":", reference).ToLowerInvariant();
        InFlightDownload entry;
        lock (_inFlight)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return Task.FromResult<string?>(null);
            }

            if (_inFlight.TryGetValue(cacheKey, out var existing))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return Task.FromResult<string?>(null);
                }

                existing.ActiveWaiters++;
                entry = existing;
            }
            else
            {
                // Publish the operation before starting it. An already-cancelled token can
                // otherwise make the async method complete synchronously and remove the key
                // before it has been inserted, poisoning all subsequent retries.
                entry = new InFlightDownload
                {
                    Generation = Interlocked.Read(ref _downloadGeneration),
                };
                if (cancellationToken.IsCancellationRequested)
                {
                    entry.Cts.Cancel();
                }
                else
                {
                    entry.ActiveWaiters = 1;
                }

                _inFlight[cacheKey] = entry;
                _ = CompleteDownloadAsync(provider, reference, cacheKey, entry);
            }
        }

        return WaitForInFlightAsync(entry, cancellationToken);
    }

    private async Task<string?> WaitForInFlightAsync(InFlightDownload entry, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
        {
            return await entry.Completion.Task.ConfigureAwait(false);
        }

        try
        {
            return await entry.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            CancellationTokenSource? ctsToCancel = null;
            lock (_inFlight)
            {
                if (!entry.IsCompleted && entry.ActiveWaiters > 0 && --entry.ActiveWaiters == 0)
                {
                    ctsToCancel = entry.Cts;
                }
            }

            if (ctsToCancel is not null)
            {
                try
                {
                    ctsToCancel.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Download completed and disposed its internal CTS concurrently.
                }
            }

            return null;
        }
    }

    private async Task CompleteDownloadAsync(string provider, string reference, string cacheKey, InFlightDownload entry)
    {
        string? result = null;
        Exception? failure = null;
        try
        {
            result = await DownloadPosterInternalAsync(provider, reference, entry).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            // Never remove a newer request that reused this key.
            lock (_inFlight)
            {
                entry.IsCompleted = true;
                if (_inFlight.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, entry))
                {
                    _inFlight.TryRemove(cacheKey, out _);
                }

                entry.Cts.Dispose();
            }
        }
        // A caller may immediately retry after observing completion. Remove first.
        if (failure is null) entry.Completion.TrySetResult(result);
        else entry.Completion.TrySetException(failure);
    }

    private CancellationTokenSource CreateRequestTimeoutCts(CancellationToken cancellationToken)
    {
        var timeout = _httpClient.Timeout;
        if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
        {
            timeout = DefaultRequestTimeout;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        return cts;
    }

    private sealed class InFlightDownload
    {
        public TaskCompletionSource<string?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource Cts { get; } = new();
        public long Generation;
        public int ActiveWaiters;
        public bool IsCompleted;
    }

    // C-M3: bump the generation and cancel every in-flight download.
    // Entries are collected under _inFlight but cancelled outside it
    // (cancellation callbacks must not run under our locks).
    private void CancelInFlightDownloads()
    {
        Interlocked.Increment(ref _downloadGeneration);
        InFlightDownload[] entries;
        lock (_inFlight)
        {
            entries = _inFlight.Values.ToArray();
            _inFlight.Clear();
        }

        foreach (var entry in entries)
        {
            try { entry.Cts.Cancel(); }
            catch (ObjectDisposedException) { /* already completed */ }
        }
    }

    private async Task<string?> DownloadPosterInternalAsync(string provider, string reference, InFlightDownload entry)
    {
        var cancellationToken = entry.Cts.Token;
        var cached = GetCachedPosterPath(provider, reference);
            if (cached != null)
            {
                return cached;
            }

            var targetPath = GetTargetPath(provider, reference);
            if (targetPath == null)
            {
                return null;
            }

            var cleanRef = reference.Trim().TrimStart('/', '\\');
            var url = $"{_imageBaseUrl.TrimEnd('/')}/{_defaultPosterSize.Trim('/')}/{cleanRef}";
            string? tempPath = null;

            try
            {
                using var timeoutCts = CreateRequestTimeoutCts(cancellationToken);
                var requestToken = timeoutCts.Token;
                using (var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, requestToken).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        return null;
                    }

                    if (response.Content.Headers.ContentLength is { } length && length > _maxPosterSizeBytes)
                    {
                        return null;
                    }

                    tempPath = Path.Combine(_cacheDirectory, $".tmp_{Guid.NewGuid():N}.tmp");
                    var sizeExceeded = false;
                    using (var stream = await response.Content.ReadAsStreamAsync(requestToken).ConfigureAwait(false))
                    {
                        using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            var buffer = new byte[8192];
                            var totalBytes = 0L;
                            int read;
                            while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), requestToken).ConfigureAwait(false)) > 0)
                            {
                                totalBytes += read;
                                if (totalBytes > _maxPosterSizeBytes)
                                {
                                    sizeExceeded = true;
                                    break;
                                }

                                await fileStream.WriteAsync(buffer.AsMemory(0, read), requestToken).ConfigureAwait(false);
                            }
                        }
                    }

                    if (sizeExceeded)
                    {
                        TryDeleteFile(tempPath);
                        return null;
                    }
                }

                if (tempPath != null && IsValidImage(tempPath, out _))
                {
                    if (File.Exists(targetPath) && IsReparsePoint(new FileInfo(targetPath)))
                    {
                        TryDeleteFile(tempPath);
                        var dataFolder = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_cacheDirectory)));
                        TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record(
                            "DiskPosterCache",
                            $"Refusing to overwrite reparse-point target '{Path.GetFileName(targetPath)}'.",
                            dataFolder);
                        return null;
                    }

                    // C-M3: a Clear/Dispose since this download started
                    // bumped the generation (and cancelled the entry); the
                    // move must not resurrect the cleared poster. The lock
                    // serializes move+index against Clear's deletion sweep:
                    // either the file lands first and Clear deletes it, or
                    // Clear's generation bump is visible here and we skip.
                    lock (_cacheMutationLock)
                    {
                        if (entry.Generation != Interlocked.Read(ref _downloadGeneration)
                            || Volatile.Read(ref _disposed) != 0
                            || cancellationToken.IsCancellationRequested)
                        {
                            TryDeleteFile(tempPath);
                            return null;
                        }

                        File.Move(tempPath, targetPath, overwrite: true);
                        _pathIndex[targetPath] = targetPath;
                    }

                    if (Interlocked.Increment(ref _downloadsSincePrune) % 25 == 0)
                    {
                        PruneToSize();
                    }
                    return targetPath;
                }

                if (tempPath != null)
                {
                    TryDeleteFile(tempPath);
                }
                return null;
            }
            catch
            {
                if (tempPath != null)
                {
                    TryDeleteFile(tempPath);
                }
                return null;
            }
    }

    public async Task<PosterAsset?> LoadPosterAsync(PosterRequest request, CancellationToken cancellationToken = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Reference))
        {
            return null;
        }

        try
        {
            var localPath = await EnsurePosterCachedAsync(request.Provider, request.Reference, cancellationToken).ConfigureAwait(false);
            if (localPath != null && File.Exists(localPath) && IsValidImage(localPath, out var mimeType))
            {
                var bytes = await File.ReadAllBytesAsync(localPath, cancellationToken).ConfigureAwait(false);
                return new PosterAsset(mimeType, bytes);
            }
        }
        catch
        {
            // Safe fallback
        }

        return null;
    }

    public PosterAsset? LoadPoster(PosterRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Reference))
        {
            return null;
        }

        // Fast path: if already cached on disk, avoid entering async machinery entirely
        var cachedPath = GetCachedPosterPath(request.Provider, request.Reference);
        if (cachedPath != null && File.Exists(cachedPath) && IsValidImage(cachedPath, out var cachedMime))
        {
            try
            {
                var cachedBytes = File.ReadAllBytes(cachedPath);
                return new PosterAsset(cachedMime, cachedBytes);
            }
            catch
            {
                // Fall back to full cache check
            }
        }

        try
        {
            var localPath = Task.Run(() => EnsurePosterCachedAsync(request.Provider, request.Reference)).ConfigureAwait(false).GetAwaiter().GetResult();
            if (localPath != null && File.Exists(localPath) && IsValidImage(localPath, out var mimeType))
            {
                var bytes = File.ReadAllBytes(localPath);
                return new PosterAsset(mimeType, bytes);
            }
        }
        catch
        {
            // Safe fallback
        }

        return null;
    }

    public long GetCacheSizeBytes()
    {
        try
        {
            if (!Directory.Exists(_cacheDirectory))
            {
                return 0;
            }

            var dir = new DirectoryInfo(_cacheDirectory);
            if (IsReparsePoint(dir))
            {
                return 0;
            }

            // C-L6: only files this cache owns count toward its size.
            return dir.EnumerateFiles("*", SearchOption.TopDirectoryOnly)
                .Where(f => f.Name.StartsWith("tmdb_", StringComparison.OrdinalIgnoreCase)
                            && !IsReparsePoint(f))
                .Sum(f => f.Length);
        }
        catch
        {
            return 0;
        }
    }

    public int PruneToSize(long maxBytes = DefaultMaxCacheSizeBytes)
    {
        if (maxBytes <= 0) return 0;
        try
        {
            if (!Directory.Exists(_cacheDirectory)) return 0;
            var dir = new DirectoryInfo(_cacheDirectory);
            if (IsReparsePoint(dir)) return 0;

            // Sweep crash-orphaned download temps: they are dotfiles, so size
            // accounting and pruning below never see them and they would
            // accumulate outside the cache budget forever. Only stale temps
            // (an in-flight download's temp is seconds old, never an hour).
            var staleTempCutoffUtc = DateTime.UtcNow.AddHours(-1);
            var sweptTemps = 0;
            foreach (var temp in dir.EnumerateFiles(".tmp_*.tmp", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (!IsReparsePoint(temp) && temp.LastWriteTimeUtc < staleTempCutoffUtc)
                    {
                        temp.Delete();
                        sweptTemps++;
                    }
                }
                catch
                {
                    // Best effort; a locked temp is retried on the next prune.
                }
            }

            // C-L6: prune only files this cache owns, never anything else
            // the user may have placed in the folder.
            var files = dir.EnumerateFiles("*", SearchOption.TopDirectoryOnly)
                .Where(f => f.Name.StartsWith("tmdb_", StringComparison.OrdinalIgnoreCase)
                            && !IsReparsePoint(f))
                .ToList();

            var totalBytes = files.Sum(f => f.Length);
            if (totalBytes <= maxBytes) return sweptTemps;

            var targetBytes = (long)(maxBytes * 0.90);
            var sortedFiles = files
                .OrderBy(f => f.LastAccessTimeUtc > f.LastWriteTimeUtc ? f.LastAccessTimeUtc : f.LastWriteTimeUtc)
                .ToList();

            var prunedCount = sweptTemps;
            foreach (var file in sortedFiles)
            {
                if (totalBytes <= targetBytes) break;
                try
                {
                    var len = file.Length;
                    var fullPath = Path.GetFullPath(file.FullName);
                    file.Delete();
                    _pathIndex.TryRemove(fullPath, out _);
                    totalBytes -= len;
                    prunedCount++;
                }
                catch
                {
                    // Best effort pruning
                }
            }
            return prunedCount;
        }
        catch
        {
            return 0;
        }
    }

    public int Clear()
    {
        // Drop the in-memory in-flight and path index maps so a poster requested again after a library reset
        // re-downloads fresh, instead of resolving to a stale path or completed task pointing at a deleted file.
        // C-M3: also cancel in-flight downloads and bump their generation, so
        // one landing after the sweep cannot resurrect a cleared poster (or
        // race the fresh download a later request starts for the same ref).
        Interlocked.Increment(ref _indexGeneration);
        CancelInFlightDownloads();
        _pathIndex.Clear();

        var dataFolder = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_cacheDirectory)));
        var dir = new DirectoryInfo(_cacheDirectory);
        if (IsReparsePoint(dir))
        {
            TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record(
                "DiskPosterCache",
                "Refusing to clear poster cache because cache directory is a reparse point.",
                dataFolder);
            throw new IOException("Poster cache directory is a reparse point.");
        }

        if (!dir.Exists)
        {
            return 0;
        }

        int deleted = 0;
        int failed = 0;
        Exception? firstFailure = null;

        // Serialize the deletion sweep against a download's final
        // move+index (C-M3). Monitor (not lock {}) to avoid reindenting
        // the sweep; released in the finally below.
        System.Threading.Monitor.Enter(_cacheMutationLock);
        try
        {
            foreach (var subDir in dir.EnumerateDirectories("*", SearchOption.TopDirectoryOnly))
            {
                if (IsReparsePoint(subDir))
                {
                    failed++;
                    var reparseErr = new IOException($"Refusing to traverse or delete reparse-point subdirectory '{subDir.Name}' in poster cache.");
                    firstFailure ??= reparseErr;
                    TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record(
                        "DiskPosterCache",
                        reparseErr.Message,
                        dataFolder);
                }
            }

            foreach (var file in dir.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
            {
                // C-L6: delete only files this cache owns (posters + its
                // download temps), never unrelated files in the folder.
                if (!file.Name.StartsWith("tmdb_", StringComparison.OrdinalIgnoreCase)
                    && !(file.Name.StartsWith(".tmp_", StringComparison.OrdinalIgnoreCase)
                         && file.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (IsReparsePoint(file))
                {
                    failed++;
                    var reparseErr = new IOException($"Refusing to delete reparse-point file '{file.Name}' in poster cache.");
                    firstFailure ??= reparseErr;
                    TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record(
                        "DiskPosterCache",
                        reparseErr.Message,
                        dataFolder);
                    continue;
                }

                try
                {
                    var attrs = file.Attributes;
                    if (attrs != (FileAttributes)(-1) && (attrs & FileAttributes.ReadOnly) != 0)
                    {
                        try { file.Attributes = attrs & ~FileAttributes.ReadOnly; } catch { }
                    }

                    file.Delete();
                    deleted++;
                }
                catch (Exception ex)
                {
                    // A download temp may still be locked by the download
                    // Clear just cancelled (C-M3) while it unwinds; that is
                    // best-effort cleanup (prune sweeps stale temps), not a
                    // Clear failure.
                    if (file.Name.StartsWith(".tmp_", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    failed++;
                    firstFailure ??= ex;
                    TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record(
                        "DiskPosterCache",
                        $"Failed to delete cached poster '{file.Name}': {ex.GetType().Name}: {ex.Message}",
                        dataFolder);
                }
            }
        }
        catch (Exception enumEx) when (enumEx is IOException or UnauthorizedAccessException)
        {
            TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record(
                "DiskPosterCache",
                $"Failed to enumerate poster cache directory: {enumEx.GetType().Name}: {enumEx.Message}",
                dataFolder);
            throw;
        }
        finally
        {
            // A download that moved just before the sweep may have re-added
            // its index entry after the initial clear; drop it again now
            // that its file is deleted (C-M3).
            _pathIndex.Clear();
            System.Threading.Monitor.Exit(_cacheMutationLock);
        }

        if (failed > 0)
        {
            throw new IOException($"Failed to delete {failed} cached poster entry(ies).", firstFailure);
        }

        return deleted;
    }

    private static bool IsReparsePoint(FileSystemInfo info) => PathSafetyGuards.IsReparsePoint(info);

    // Audit 2026-12-27 C-L5: a corrupt/imported reference of unbounded
    // length must never reach Path.GetFullPath on the UI binding path
    // (TryGetCachedPosterPathInMemory) and throw PathTooLongException.
    private const int MaxReferenceLength = 2048;

    private string? GetTargetPath(string? provider, string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference) || reference.Length > MaxReferenceLength)
        {
            return null;
        }

        var cleanRef = reference.Trim().TrimStart('/', '\\');
        if (cleanRef.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Any(seg => seg is ".." or "."))
        {
            return null;
        }

        // Audit 2026-12-27 C-L4: sanitizing alone collapsed distinct
        // references (differing only in '/', '_', ':' etc., or the same
        // reference from two providers) onto one file. Hash provider +
        // reference into the name; keep a truncated sanitized tail for
        // human recognizability. Separators are always flattened (on
        // Linux they are not in InvalidFileNameChars).
        var sanitized = new string(cleanRef
            .Select(c => c is '/' or '\\' || InvalidFileNameChars.Contains(c) ? '_' : c)
            .ToArray());
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return null;
        }

        if (sanitized.Length > 80)
        {
            sanitized = sanitized[..80];
        }

        var hash = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{provider?.Trim().ToLowerInvariant()}\n{cleanRef}")))[..16]
            .ToLowerInvariant();

        var fullTarget = Path.GetFullPath(Path.Combine(_fullCacheRoot, $"tmdb_{hash}_{sanitized}"));
        if (!fullTarget.StartsWith(_fullCacheRootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return fullTarget;
    }

    // Pre-C-L4 file name, for resolving posters cached before the rename.
    private string? GetLegacyTargetPath(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference) || reference.Length > MaxReferenceLength)
        {
            return null;
        }

        var cleanRef = reference.Trim().TrimStart('/', '\\');
        if (cleanRef.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Any(seg => seg is ".." or "."))
        {
            return null;
        }

        var sanitized = new string(cleanRef.Select(c => InvalidFileNameChars.Contains(c) ? '_' : c).ToArray());
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return null;
        }

        var fullTarget = Path.GetFullPath(Path.Combine(_fullCacheRoot, $"tmdb_{sanitized}"));
        return fullTarget.StartsWith(_fullCacheRootWithSep, StringComparison.OrdinalIgnoreCase)
            ? fullTarget
            : null;
    }

    /// <summary>
    /// Audit 2026-12-31 D-M2: a cached file larger than the download cap can
    /// never be a poster this cache fetched (downloads stream to a temp file
    /// and move into place only when complete and within the cap), so it is
    /// pruned and reported unusable — GetCachedPosterPath then misses and
    /// EnsurePosterCachedAsync re-downloads instead of the oversized file
    /// being read whole into memory or blocking re-download forever.
    /// </summary>
    private bool IsUsableCachedFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0)
            {
                return false;
            }

            if (info.Length > _maxPosterSizeBytes)
            {
                _pathIndex.TryRemove(path, out _);
                TryDeleteFile(path);
                return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    // Audit 2026-12-31 D-M2: instance method so the size cap applies.
    // Downloads were capped while streaming, but a pre-existing cache file
    // (planted, corrupted-grown, older build) was read whole into a byte[]
    // by LoadPosterAsync/LoadPoster with no upper bound.
    private bool IsValidImage(string filePath, out string mimeType)
    {
        mimeType = "image/jpeg";
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length < 100 || info.Length > _maxPosterSizeBytes)
            {
                return false;
            }

            using var stream = File.OpenRead(filePath);
            Span<byte> header = stackalloc byte[12];
            int read = stream.Read(header);
            if (read < 12)
            {
                return false;
            }

            // JPEG: FF D8
            if (header[0] == 0xFF && header[1] == 0xD8)
            {
                mimeType = "image/jpeg";
                return true;
            }

            // PNG: 89 50 4E 47
            if (header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47)
            {
                mimeType = "image/png";
                return true;
            }

            // WebP: RIFF .... WEBP
            if (header[0] == 0x52 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x46 &&
                header[8] == 0x57 && header[9] == 0x45 && header[10] == 0x42 && header[11] == 0x50)
            {
                mimeType = "image/webp";
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore failure to delete temp file
        }
    }

    public void Dispose()
    {
        // C-M3: cancel in-flight downloads so none lands (and re-indexes a
        // poster) after disposal; later Ensure calls return null.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelInFlightDownloads();
        _pathIndex.Clear();
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
