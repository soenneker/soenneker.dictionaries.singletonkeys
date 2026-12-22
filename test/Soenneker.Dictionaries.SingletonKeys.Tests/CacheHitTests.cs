using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Dictionaries.SingletonKeys;

namespace Audit;

public class CacheHitTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    [Test]
    public async Task Missing_removals_and_evictions_preserve_first_use(CancellationToken cancellationToken)
    {
        using var cache = new SingletonKeyDictionary<string, int>(static key => key.Length);
        Check(!cache.TryRemove("key", out int missing) && missing == 0, "Unexpected removed value.");
        Check(!cache.RemoveSync("key") && !await cache.Remove("key"), "Removed an absent entry.");
        Check(!cache.EvictSync("key", cancellationToken) && !await cache.Evict("key", cancellationToken), "Evicted an absent entry.");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        try
        {
            await cache.Evict("missing", stop.Token);
            throw new InvalidOperationException("An empty eviction ignored cancellation.");
        }
        catch (TaskCanceledException exception) when (exception.CancellationToken == stop.Token)
        {
        }

        Check(await cache.Get("key", cancellationToken) == 3, "First insertion failed.");
        Check(cache.TryRemove("key", out int value) && value == 3, "Removal lost the value.");
    }

    [Test]
    public async Task Concurrent_first_use_preserves_key_comparison_and_disposal(CancellationToken cancellationToken)
    {
        int calls = 0;
        var dictionary = new SingletonKeyDictionary<string, int>(_ => Interlocked.Increment(ref calls), StringComparer.OrdinalIgnoreCase);
        Check(!dictionary.TryGet("missing", out _), "An empty dictionary returned an entry.");
        dictionary.ClearSync();
        await dictionary.Clear(cancellationToken);
        Check(dictionary.GetAllSync().Count == 0 && (await dictionary.GetValues(cancellationToken)).Count == 0, "Unexpected snapshot contents.");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        try
        {
            await dictionary.GetKeys(stop.Token);
            throw new InvalidOperationException("An empty snapshot ignored cancellation.");
        }
        catch (TaskCanceledException exception) when (exception.CancellationToken == stop.Token)
        {
        }

        try
        {
            await Parallel.ForAsync(0, 128, cancellationToken, async (i, token) =>
            {
                int value = await dictionary.Get(i % 2 == 0 ? "first" : "FIRST", token);
                Check(value == 1, "Duplicate first initialization.");
            });
        }
        finally
        {
            await dictionary.DisposeAsync();
        }

        try
        {
            dictionary.GetSync("second");
            throw new InvalidOperationException("A disposed dictionary was reinitialized.");
        }
        catch (ObjectDisposedException)
        {
            Check(calls == 1, "The factory ran after disposal.");
        }
    }

    [Test]
    public async Task Canceled_snapshot_releases_acquired_stripes(CancellationToken cancellationToken)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var dictionary = new SingletonKeyDictionary<int, string>(key =>
        {
            started.SetResult();
            return new ValueTask<string>(finish.Task);
        });

        Task<string> writer = dictionary.Get(42, cancellationToken).AsTask();
        await started.Task.WaitAsync(cancellationToken);
        try
        {
            using var stop = new CancellationTokenSource();
            var snapshot = dictionary.GetAll(stop.Token);
            stop.Cancel();
            try
            {
                await snapshot;
                throw new InvalidOperationException("The snapshot did not wait for the writer.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        finally
        {
            finish.TrySetResult("ready");
        }

        await writer;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Check((await dictionary.GetAll(timeout.Token))[42] == "ready", "A canceled snapshot retained a stripe.");
    }

    [Test]
    public async ValueTask SingletonCacheInitializesOnceAndHitsDoNotInvokeFactories(CancellationToken cancellationToken)
    {
        int calls = 0;
        await using var cache = new SingletonKeyDictionary<string, object>(async (_, _) => { Interlocked.Increment(ref calls); await Task.Delay(10, cancellationToken: cancellationToken); return new object(); });
        var values = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => cache.Get("key", cancellationToken: cancellationToken).AsTask()));
        Check(calls == 1 && values.All(v => ReferenceEquals(v, values[0])), "Concurrent initialization was duplicated");
        Check(cache.Get("key", cancellationToken: cancellationToken).IsCompletedSuccessfully, "Cache hit not synchronous");
        await using var args = new SingletonKeyDictionary<string, string, int>(static (_, n) => n.ToString());
        Check(await args.Get("x", 42, cancellationToken: cancellationToken) == "42", "Argument was not passed to factory");
        Check(await args.Get("x", () => throw new Exception("must not evaluate"), cancellationToken: cancellationToken) == "42", "Hit evaluated arguments");
    }

    [Test]
    public async Task ConcurrentGrowthPreservesComparersAndSingleInitialization(CancellationToken cancellationToken)
    {
        const int count = 1024;
        int calls = 0;
        await using var plain = new SingletonKeyDictionary<string, int>(_ => Interlocked.Increment(ref calls), StringComparer.OrdinalIgnoreCase);
        await using var one = new SingletonKeyDictionary<string, int, int>(static (_, value) => value, StringComparer.OrdinalIgnoreCase);
        await using var two = new SingletonKeyDictionary<string, int, int, int>(static (_, a, b) => a + b, StringComparer.OrdinalIgnoreCase);

        await Parallel.ForAsync(0, count * 4, cancellationToken, async (index, token) =>
        {
            int n = index % count;
            string key = (index / count % 2 == 0 ? "key" : "KEY") + n;
            await plain.Get(key, token);
            Check(await one.Get(key, n, token) == n, "Unexpected one-argument value");
            Check(two.GetSync(key, n, 1, token) == n + 1, "Unexpected two-argument value");
        });

        Check(calls == count, "Duplicate factory invocation during growth");
        Check(one.GetAllSync().Count == count && two.GetAllSync().Count == count, "Comparer lost during growth");
        await plain.Clear(cancellationToken);
        Check(!plain.TryGet("key0", out _), "Clear left an existing entry");
    }
}
