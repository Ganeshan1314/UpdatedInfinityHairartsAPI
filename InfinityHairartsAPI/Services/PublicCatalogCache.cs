using System.Collections.Concurrent;

namespace InfinityHairartsAPI.Services;

/// <summary>
/// Keeps the public service catalog in memory so a slow or briefly unreachable
/// database does not make every customer wait. A saved copy is returned at once;
/// when it is older than <see cref="Fresh"/> one background refresh replaces it.
/// Only successful loads are stored, so an error is never served from the cache.
/// </summary>
public static class PublicCatalogCache
{
    private sealed record Entry(object Value, DateTime LoadedAtUtc);

    private static readonly ConcurrentDictionary<string, Entry> Entries = new();
    private static readonly ConcurrentDictionary<string, byte> Refreshing = new();
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(2);
    // Service list/category entries change when salon owners edit services, so they go stale sooner.
    private static readonly TimeSpan SyncFresh = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RefreshWait = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    public static async Task<T> GetOrLoadAsync<T>(string key, Func<Task<T>> load) where T : class
    {
        if (Entries.TryGetValue(key, out var entry) && DateTime.UtcNow - entry.LoadedAtUtc < MaxAge)
        {
            if (DateTime.UtcNow - entry.LoadedAtUtc >= Fresh && Refreshing.TryAdd(key, 0))
            {
                _ = Task.Run(async () =>
                {
                    try { Entries[key] = new Entry(await load(), DateTime.UtcNow); }
                    catch { /* Keep serving the saved copy; the next request tries again. */ }
                    finally { Refreshing.TryRemove(key, out _); }
                });
            }
            return (T)entry.Value;
        }

        var result = await load();
        Entries[key] = new Entry(result, DateTime.UtcNow);
        return result;
    }

    // isWorthKeeping: a successful answer that should not be saved (for example an empty list for
    // an unknown salon) is returned, and replaces any older saved copy by removing it.
    public static T GetOrLoad<T>(string key, Func<T> load, Func<T, bool> isSuccessful,
        Func<T, bool>? isWorthKeeping = null) where T : class
    {
        void Save(T value)
        {
            if (isWorthKeeping is null || isWorthKeeping(value)) Entries[key] = new Entry(value, DateTime.UtcNow);
            else Entries.TryRemove(key, out _);
        }

        if (Entries.TryGetValue(key, out var entry) && DateTime.UtcNow - entry.LoadedAtUtc < MaxAge)
        {
            if (DateTime.UtcNow - entry.LoadedAtUtc >= SyncFresh && Refreshing.TryAdd(key, 0))
            {
                var refresh = Task.Run(() =>
                {
                    try
                    {
                        var refreshed = load();
                        if (!isSuccessful(refreshed)) return null;
                        Save(refreshed);
                        return refreshed;
                    }
                    catch
                    {
                        // Keep serving the saved copy; the next request tries again.
                        return null;
                    }
                    finally
                    {
                        Refreshing.TryRemove(key, out _);
                    }
                });
                // An owner's edit (e.g. a renamed service) must reach customers on the very next
                // request, not the one after. Wait briefly for the refresh; if the database is slow
                // the saved copy is returned immediately and the refresh finishes in the background.
                if (refresh.Wait(RefreshWait) && refresh.Result is { } fresh) return fresh;
            }
            return (T)entry.Value;
        }

        // Nothing saved yet (first request after a restart): load it directly.
        var result = load();
        if (isSuccessful(result)) Save(result);
        return result;
    }
}
