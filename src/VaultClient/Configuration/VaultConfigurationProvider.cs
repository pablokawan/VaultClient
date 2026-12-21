using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Vault.Configuration;

/// <summary>Publishes complete, immutable-by-convention KV snapshots to configuration readers.</summary>
public sealed class VaultConfigurationProvider : ConfigurationProvider, IDisposable
{
    public const long DefaultMaxSnapshotBytes = 16L * 1024 * 1024;
    private const int MaxDepth = 32;
    private const int MaxEntries = 10000;
    private static readonly TimeSpan DefaultRefreshTimeout = TimeSpan.FromMinutes(2);
    private readonly IVaultKvClient client;
    private readonly string path;
    private readonly ILogger? logger;
    private readonly SemaphoreSlim refreshLock = new(1, 1);
    private readonly TimeSpan? reloadInterval;
    private readonly long maxSnapshotBytes;
    private readonly TimeSpan refreshTimeout;
    private readonly object lifecycleLock = new();
    private CancellationTokenSource? watcherCancellation;
    private volatile bool disposed;
    private bool loaded;

    public VaultConfigurationProvider(IVaultKvClient client, string path, ILogger? logger = null,
        TimeSpan? reloadInterval = null, long maxSnapshotBytes = DefaultMaxSnapshotBytes,
        TimeSpan? refreshTimeout = null)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        this.logger = logger;
        this.path = ValidatePath(path);
        if (reloadInterval is { } interval && (interval < TimeSpan.FromMilliseconds(1) || interval > TimeSpan.FromDays(1)))
            throw new ArgumentOutOfRangeException(nameof(reloadInterval));
        this.reloadInterval = reloadInterval;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSnapshotBytes);
        this.maxSnapshotBytes = maxSnapshotBytes;
        this.refreshTimeout = refreshTimeout ?? DefaultRefreshTimeout;
        if (this.refreshTimeout < TimeSpan.FromMilliseconds(1)
            || this.refreshTimeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1L))
            throw new ArgumentOutOfRangeException(nameof(refreshTimeout));
    }

    public override void Load()
    {
        RefreshAsync().GetAwaiter().GetResult();
        lock (lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (reloadInterval is { } interval && watcherCancellation is null)
            {
                watcherCancellation = new CancellationTokenSource();
                _ = WatchAsync(interval, watcherCancellation);
            }
        }
    }

    public void Dispose()
    {
        lock (lifecycleLock)
        {
            if (disposed) return;
            disposed = true;
            watcherCancellation?.Cancel();
        }
    }

    private async Task WatchAsync(TimeSpan interval, CancellationTokenSource cancellation)
    {
        var ct = cancellation.Token;
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try { await RefreshAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (ObjectDisposedException) when (disposed) { break; }
                catch (Exception)
                {
                    // Retain the previous snapshot and exclude remote bodies from logs.
                    logger?.LogWarning("Vault configuration refresh failed; previous snapshot retained.");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            lock (lifecycleLock)
            {
                watcherCancellation = null;
                cancellation.Dispose();
            }
        }
    }

    public override void Set(string key, string? value) =>
        throw new NotSupportedException("Vault configuration is read only.");

    public async Task<bool> RefreshAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(refreshTimeout);
        try
        {
            return await RefreshSnapshotAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Vault configuration refresh exceeded its time limit.");
        }
    }

    private async Task<bool> RefreshSnapshotAsync(CancellationToken cancellationToken)
    {
        bool changed;
        await refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var snapshot = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var count = 0;
            long snapshotBytes = 0;
            var root = await client.ReadAsync(path, cancellationToken).ConfigureAwait(false);
            if (root is not null)
                Flatten(root.Values, "", 0, snapshot, ref count, ref snapshotBytes, cancellationToken);
            await ReadFolderAsync(path, "", 0).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed, this);
            changed = !loaded || Data.Count != snapshot.Count
                || snapshot.Any(pair => !Data.TryGetValue(pair.Key, out var old) || old != pair.Value);
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed, this);
            if (changed)
            {
                Data = snapshot;
                loaded = true;
            }

            async Task ReadFolderAsync(string folder, string prefix, int depth)
            {
                if (depth > MaxDepth || !visited.Add(folder))
                    throw new InvalidOperationException("Vault configuration tree exceeds its limits.");

                var children = await client.ListAsync(folder, cancellationToken).ConfigureAwait(false);
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in children)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (++count > MaxEntries)
                        throw new InvalidOperationException("Vault configuration tree exceeds its limits.");
                    bool branch = item.EndsWith("/", StringComparison.Ordinal);
                    string name = branch ? item[..^1] : item;
                    ValidateSegment(name);
                    // KV can contain both a secret "name" and a folder "name/".
                    if (!names.Add(name + (branch ? "/" : "")))
                        throw new InvalidOperationException("Vault configuration has duplicate paths.");
                    string child = folder + "/" + name;
                    string key = prefix + name;
                    if (branch)
                    {
                        await ReadFolderAsync(child, key + ":", depth + 1).ConfigureAwait(false);
                    }
                    else
                    {
                        var secret = await client.ReadAsync(child, cancellationToken).ConfigureAwait(false);
                        if (secret is null)
                            continue; // A deleted or destroyed current version has no configuration values.
                        Flatten(secret.Values, key, 0, snapshot, ref count, ref snapshotBytes, cancellationToken);
                    }
                }
            }
        }
        finally
        {
            refreshLock.Release();
        }

        if (changed)
        {
            try { OnReload(); }
            catch (Exception)
            {
                // A subscriber failed after publication. The new snapshot remains available.
                logger?.LogWarning("Vault configuration reload notification failed.");
            }
        }
        return changed;
    }

    private void Flatten(JsonElement value, string key, int depth,
        Dictionary<string, string?> snapshot, ref int count, ref long snapshotBytes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (depth > MaxDepth || ++count > MaxEntries)
            throw new InvalidOperationException("Vault configuration tree exceeds its limits.");
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var properties = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in value.EnumerateObject())
                {
                    ValidateSegment(property.Name);
                    if (!properties.Add(property.Name))
                        throw new InvalidOperationException("Vault configuration contains duplicate keys.");
                    Flatten(property.Value, key.Length == 0 ? property.Name : key + ":" + property.Name,
                        depth + 1, snapshot, ref count, ref snapshotBytes, cancellationToken);
                }
                break;
            case JsonValueKind.Array:
                int index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    var child = (index++).ToString(CultureInfo.InvariantCulture);
                    Flatten(item, key.Length == 0 ? child : key + ":" + child,
                        depth + 1, snapshot, ref count, ref snapshotBytes, cancellationToken);
                }
                break;
            case JsonValueKind.String:
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
                string? text = value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.Null => null,
                    _ => value.GetRawText()
                };
                long entryBytes = (long)Encoding.UTF8.GetByteCount(key)
                    + (text is null ? 0 : Encoding.UTF8.GetByteCount(text));
                if (entryBytes > maxSnapshotBytes - snapshotBytes)
                    throw new InvalidOperationException("Vault configuration snapshot exceeds its size limit.");
                if (!snapshot.TryAdd(key, text))
                    throw new InvalidOperationException("Vault configuration contains duplicate keys.");
                snapshotBytes += entryBytes;
                break;
            default:
                throw new InvalidOperationException("Vault configuration contains an invalid value.");
        }
    }

    private static string ValidatePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        path = path.Trim('/');
        foreach (var segment in path.Split('/'))
            ValidateSegment(segment);
        return path;
    }

    private static void ValidateSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment) || segment is "." or ".."
            || segment.Contains('/') || segment.Contains(':') || segment.Any(char.IsControl))
            throw new InvalidOperationException("Vault configuration contains an invalid path segment.");
    }
}
