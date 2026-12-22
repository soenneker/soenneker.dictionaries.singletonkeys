using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Asyncs.Locks;
using Soenneker.Extensions.ValueTask;

namespace Soenneker.Dictionaries.SingletonKeys;

internal sealed class StripedAsyncLocks<TKey> where TKey : notnull
{
    private const int _stripeCount = 64;
    private AsyncLock?[] _locks = [];
    private readonly IEqualityComparer<TKey> _comparer;

    internal StripedAsyncLocks(IEqualityComparer<TKey>? comparer = null)
    {
        _comparer = comparer ?? EqualityComparer<TKey>.Default;
    }

    // Writers already serialize through at most one active writer per stripe.
    internal ConcurrentDictionary<TKey, TValue> CreateDictionary<TValue>()
    {
        // The owner serializes initialization and publishes the dictionary after its stripes.
        Volatile.Write(ref _locks, new AsyncLock?[_stripeCount]);
        return Environment.ProcessorCount <= _stripeCount
            ? new ConcurrentDictionary<TKey, TValue>(_comparer)
            : new ConcurrentDictionary<TKey, TValue>(_stripeCount, Environment.ProcessorCount, _comparer);
    }

    internal AsyncLock For(TKey key)
    {
        int hash = _comparer.GetHashCode(key) & int.MaxValue;
        return GetStripe(hash & (_stripeCount - 1));
    }

    internal async ValueTask<AllReleaser> LockAll(CancellationToken cancellationToken = default)
    {
        Releaser[] releasers = ArrayPool<Releaser>.Shared.Rent(_locks.Length);
        var acquired = 0;

        try
        {
            for (; acquired < _locks.Length; acquired++)
            {
                AsyncLock stripe = GetStripe(acquired);
                if (cancellationToken.IsCancellationRequested || !stripe.TryLock(out Releaser lease))
                    lease = await stripe.Lock(cancellationToken).NoSync();

                releasers[acquired] = lease;
            }

            return new AllReleaser(releasers, acquired);
        }
        catch
        {
            DisposeReverse(releasers, acquired);
            throw;
        }
    }

    internal AllReleaser LockAllSync(CancellationToken cancellationToken = default)
    {
        Releaser[] releasers = ArrayPool<Releaser>.Shared.Rent(_locks.Length);
        var acquired = 0;

        try
        {
            for (; acquired < _locks.Length; acquired++)
                releasers[acquired] = GetStripe(acquired).LockSync(cancellationToken);

            return new AllReleaser(releasers, acquired);
        }
        catch
        {
            DisposeReverse(releasers, acquired);
            throw;
        }
    }

    // Called only after publishing the disposed flag. Writers recheck that flag under
    // their stripe, so only already-published stripes can have an active writer.
    internal async ValueTask WaitForWriters()
    {
        AsyncLock?[] locks = Volatile.Read(ref _locks);
        for (int i = 0; i < locks.Length; i++)
        {
            if (Volatile.Read(ref locks[i]) is not { } stripe)
                continue;

            using var held = await stripe.Lock().NoSync();
        }
    }

    internal void WaitForWritersSync()
    {
        AsyncLock?[] locks = Volatile.Read(ref _locks);
        for (int i = 0; i < locks.Length; i++)
        {
            if (Volatile.Read(ref locks[i]) is not { } stripe)
                continue;

            using var held = stripe.LockSync();
        }
    }

    // Snapshots and clears must also exclude first-time writers on unused stripes.
    private AsyncLock GetStripe(int index) => LazyInitializer.EnsureInitialized(ref _locks[index], static () => new AsyncLock());

    private static void DisposeReverse(Releaser[] releasers, int count)
    {
        try
        {
            for (int i = count - 1; i >= 0; i--)
                releasers[i].Dispose();
        }
        finally
        {
            ArrayPool<Releaser>.Shared.Return(releasers, clearArray: true);
        }
    }

    // Each lock-all result is consumed directly by one using statement.
    internal struct AllReleaser : IDisposable
    {
        private Releaser[]? _releasers;
        private readonly int _count;

        internal AllReleaser(Releaser[] releasers, int count)
        {
            _releasers = releasers;
            _count = count;
        }

        public void Dispose()
        {
            Releaser[]? releasers = Interlocked.Exchange(ref _releasers, null);
            if (releasers is not null)
                DisposeReverse(releasers, _count);
        }
    }
}
