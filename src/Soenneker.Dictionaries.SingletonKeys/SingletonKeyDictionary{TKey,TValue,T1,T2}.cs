using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Asyncs.Locks;
using Soenneker.Atomics.ValueBools;
using Soenneker.Dictionaries.SingletonKeys.Abstract;
using Soenneker.Enums.InitializationModes;
using Soenneker.Extensions.ValueTask;

namespace Soenneker.Dictionaries.SingletonKeys;

public partial class SingletonKeyDictionary<TKey, TValue, T1, T2> : ISingletonKeyDictionary<TKey, TValue, T1, T2> where TKey : notnull
{
    private volatile ConcurrentDictionary<TKey, TValue>? _dictionary;
    private readonly StripedAsyncLocks<TKey> _locks;

    private Func<TKey, T1, T2, CancellationToken, ValueTask<TValue>>? _asyncKeyTokenFunc;
    private Func<TKey, T1, T2, CancellationToken, TValue>? _keyTokenFunc;

    private Func<TKey, T1, T2, ValueTask<TValue>>? _asyncKeyFunc;
    private Func<TKey, T1, T2, TValue>? _keyFunc;

    private Func<T1, T2, ValueTask<TValue>>? _asyncFunc;
    private Func<T1, T2, TValue>? _func;

    private ValueAtomicBool _disposed;
    private InitializationMode? _initializationMode;

    public SingletonKeyDictionary() : this(comparer: null)
    {
    }

    public SingletonKeyDictionary(IEqualityComparer<TKey>? comparer)
    {
        comparer ??= EqualityComparer<TKey>.Default;
        _locks = new StripedAsyncLocks<TKey>(comparer);
    }

    public SingletonKeyDictionary(Func<TKey, T1, T2, ValueTask<TValue>> func) : this(func, comparer: null)
    {
    }

    public SingletonKeyDictionary(Func<TKey, T1, T2, ValueTask<TValue>> func, IEqualityComparer<TKey>? comparer) : this(comparer)
    {
        _initializationMode = InitializationMode.AsyncKey;
        _asyncKeyFunc = func;
    }

    public SingletonKeyDictionary(Func<TKey, T1, T2, CancellationToken, ValueTask<TValue>> func) : this(func, comparer: null)
    {
    }

    public SingletonKeyDictionary(Func<TKey, T1, T2, CancellationToken, ValueTask<TValue>> func, IEqualityComparer<TKey>? comparer) : this(comparer)
    {
        _initializationMode = InitializationMode.AsyncKeyToken;
        _asyncKeyTokenFunc = func;
    }

    public SingletonKeyDictionary(Func<T1, T2, ValueTask<TValue>> func) : this(func, comparer: null)
    {
    }

    public SingletonKeyDictionary(Func<T1, T2, ValueTask<TValue>> func, IEqualityComparer<TKey>? comparer) : this(comparer)
    {
        _initializationMode = InitializationMode.Async;
        _asyncFunc = func;
    }

    public SingletonKeyDictionary(Func<TKey, T1, T2, TValue> func) : this(func, comparer: null)
    {
    }

    public SingletonKeyDictionary(Func<TKey, T1, T2, TValue> func, IEqualityComparer<TKey>? comparer) : this(comparer)
    {
        _initializationMode = InitializationMode.SyncKey;
        _keyFunc = func;
    }

    public SingletonKeyDictionary(Func<TKey, T1, T2, CancellationToken, TValue> func) : this(func, comparer: null)
    {
    }

    public SingletonKeyDictionary(Func<TKey, T1, T2, CancellationToken, TValue> func, IEqualityComparer<TKey>? comparer) : this(comparer)
    {
        _initializationMode = InitializationMode.SyncKeyToken;
        _keyTokenFunc = func;
    }

    public SingletonKeyDictionary(Func<T1, T2, TValue> func) : this(func, comparer: null)
    {
    }

    public SingletonKeyDictionary(Func<T1, T2, TValue> func, IEqualityComparer<TKey>? comparer) : this(comparer)
    {
        _initializationMode = InitializationMode.Sync;
        _func = func;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<TValue> Get(TKey key, T1 arg1, T2 arg2, CancellationToken cancellationToken = default) => GetCore(key, arg1, arg2, cancellationToken);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGet(TKey key, out TValue? value)
    {
        ConcurrentDictionary<TKey, TValue>? dict = _dictionary;
        ThrowIfDisposed();
        if (dict is not null)
            return dict.TryGetValue(key, out value);

        ArgumentNullException.ThrowIfNull(key);
        value = default;
        return false;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<TValue> Get(TKey key, Func<(T1, T2)> argFactory, CancellationToken cancellationToken = default) =>
        GetCore(key, argFactory, cancellationToken);
    public ValueTask<TValue> GetCore(TKey key, Func<(T1, T2)> argFactory, CancellationToken cancellationToken)
    {
        try
        {
            ConcurrentDictionary<TKey, TValue> dict = GetDictionaryOrThrow();
            return dict.TryGetValue(key, out TValue? instance)
                ? ValueTask.FromResult(instance)
                : GetCoreSlow(key, argFactory, cancellationToken);
        }
        catch (Exception ex)
        {
            return ValueTask.FromException<TValue>(ex);
        }
    }

    private async ValueTask<TValue> GetCoreSlow(TKey key, Func<(T1, T2)> argFactory, CancellationToken cancellationToken)
    {
        ConcurrentDictionary<TKey, TValue> dict;
        TValue? instance;
        using (await _locks.For(key).Lock(cancellationToken)
                          .NoSync())
        {
            dict = GetDictionaryOrThrow();

            if (dict.TryGetValue(key, out instance))
                return instance;

            (T1 arg1, T2 arg2) = argFactory();

            instance = await GetInternal(key, arg1, arg2, cancellationToken)
                .NoSync();
            return await TryAddOrGetExisting(key, instance, dict)
                .NoSync();
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TValue GetSync(TKey key, Func<(T1, T2)> argFactory, CancellationToken cancellationToken = default) =>
        GetCoreSync(key, argFactory, cancellationToken);
    public TValue GetCoreSync(TKey key, Func<(T1, T2)> argFactory, CancellationToken cancellationToken)
    {
        ConcurrentDictionary<TKey, TValue> dict = GetDictionaryOrThrow();

        if (dict.TryGetValue(key, out TValue? instance))
            return instance;

        using (_locks.For(key).LockSync(cancellationToken))
        {
            dict = GetDictionaryOrThrow();

            if (dict.TryGetValue(key, out instance))
                return instance;

            (T1 arg1, T2 arg2) = argFactory();

            instance = GetInternalSync(key, arg1, arg2, cancellationToken);
            return TryAddOrGetExistingSync(key, instance, dict);
        }
    }

    public ValueTask<TValue> GetCore(TKey key, T1 arg1, T2 arg2, CancellationToken cancellationToken)
    {
        try
        {
            ConcurrentDictionary<TKey, TValue> dict = GetDictionaryOrThrow();
            return dict.TryGetValue(key, out TValue? instance)
                ? ValueTask.FromResult(instance)
                : GetCoreSlow(key, arg1, arg2, cancellationToken);
        }
        catch (Exception ex)
        {
            return ValueTask.FromException<TValue>(ex);
        }
    }

    private async ValueTask<TValue> GetCoreSlow(TKey key, T1 arg1, T2 arg2, CancellationToken cancellationToken)
    {
        ConcurrentDictionary<TKey, TValue> dict;
        TValue? instance;
        using (await _locks.For(key).Lock(cancellationToken)
                          .NoSync())
        {
            dict = GetDictionaryOrThrow();

            if (dict.TryGetValue(key, out instance))
                return instance;

            instance = await GetInternal(key, arg1, arg2, cancellationToken)
                .NoSync();
            return await TryAddOrGetExisting(key, instance, dict)
                .NoSync();
        }
    }

    public TValue GetSync(TKey key, T1 arg1, T2 arg2, CancellationToken cancellationToken = default)
    {
        ConcurrentDictionary<TKey, TValue> dict = GetDictionaryOrThrow();

        if (dict.TryGetValue(key, out TValue? instance))
            return instance;

        using (_locks.For(key).LockSync(cancellationToken))
        {
            dict = GetDictionaryOrThrow();

            if (dict.TryGetValue(key, out instance))
                return instance;

            instance = GetInternalSync(key, arg1, arg2, cancellationToken);
            return TryAddOrGetExistingSync(key, instance, dict);
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<TValue> Get<TState>(TKey key, TState state, Func<TState, (T1, T2)> argFactory, CancellationToken cancellationToken = default)
        where TState : notnull => GetCore(key, state, argFactory, cancellationToken);

    private ValueTask<TValue> GetCore<TState>(TKey key, TState state, Func<TState, (T1, T2)> argFactory, CancellationToken cancellationToken)
        where TState : notnull
    {
        try
        {
            ConcurrentDictionary<TKey, TValue> dict = GetDictionaryOrThrow();
            return dict.TryGetValue(key, out TValue? instance)
                ? ValueTask.FromResult(instance)
                : GetCoreSlow(key, state, argFactory, cancellationToken);
        }
        catch (Exception ex)
        {
            return ValueTask.FromException<TValue>(ex);
        }
    }

    private async ValueTask<TValue> GetCoreSlow<TState>(TKey key, TState state, Func<TState, (T1, T2)> argFactory, CancellationToken cancellationToken)
        where TState : notnull
    {
        ConcurrentDictionary<TKey, TValue> dict;
        TValue? instance;

        using (await _locks.For(key).Lock(cancellationToken)
                          .NoSync())
        {
            dict = GetDictionaryOrThrow();

            if (dict.TryGetValue(key, out instance))
                return instance;

            (T1 arg1, T2 arg2) = argFactory(state);

            instance = await GetInternal(key, arg1, arg2, cancellationToken)
                .NoSync();
            return await TryAddOrGetExisting(key, instance, dict)
                .NoSync();
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TValue GetSync<TState>(TKey key, TState state, Func<TState, (T1, T2)> argFactory, CancellationToken cancellationToken = default)
        where TState : notnull => GetCoreSync(key, state, argFactory, cancellationToken);

    private TValue GetCoreSync<TState>(TKey key, TState state, Func<TState, (T1, T2)> argFactory, CancellationToken cancellationToken) where TState : notnull
    {
        ConcurrentDictionary<TKey, TValue> dict = GetDictionaryOrThrow();

        if (dict.TryGetValue(key, out TValue? instance))
            return instance;

        using (_locks.For(key).LockSync(cancellationToken))
        {
            dict = GetDictionaryOrThrow();

            if (dict.TryGetValue(key, out instance))
                return instance;

            (T1 arg1, T2 arg2) = argFactory(state);

            instance = GetInternalSync(key, arg1, arg2, cancellationToken);
            return TryAddOrGetExistingSync(key, instance, dict);
        }
    }

    private ValueTask<TValue> GetInternal(TKey key, T1 arg1, T2 arg2, CancellationToken cancellationToken)
    {
        if (_initializationMode is null)
            throw new InvalidOperationException("Initialization func for SingletonKeyDictionary cannot be null");

        switch (_initializationMode.Value)
        {
            case InitializationMode.AsyncKeyValue:
                if (_asyncKeyFunc is null)
                    throw new NullReferenceException("Initialization func for SingletonKeyDictionary cannot be null");

                return _asyncKeyFunc(key, arg1, arg2);

            case InitializationMode.AsyncKeyTokenValue:
                if (_asyncKeyTokenFunc is null)
                    throw new NullReferenceException("Initialization func for SingletonKeyDictionary cannot be null");

                return _asyncKeyTokenFunc(key, arg1, arg2, cancellationToken);

            case InitializationMode.AsyncValue:
                if (_asyncFunc is null)
                    throw new NullReferenceException("Initialization func for SingletonKeyDictionary cannot be null");

                return _asyncFunc(arg1, arg2);

            case InitializationMode.SyncValue:
                if (_func is null)
                    throw new NullReferenceException("Initialization func for SingletonKeyDictionary cannot be null");

                return new ValueTask<TValue>(_func(arg1, arg2));

            case InitializationMode.SyncKeyTokenValue:
                if (_keyTokenFunc is null)
                    throw new NullReferenceException("Initialization func for SingletonKeyDictionary cannot be null");

                return new ValueTask<TValue>(_keyTokenFunc(key, arg1, arg2, cancellationToken));

            case InitializationMode.SyncKeyValue:
                if (_keyFunc is null)
                    throw new NullReferenceException("Initialization func for SingletonKeyDictionary cannot be null");

                return new ValueTask<TValue>(_keyFunc(key, arg1, arg2));

            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    private TValue GetInternalSync(TKey key, T1 arg1, T2 arg2, CancellationToken cancellationToken)
    {
        if (_initializationMode is null)
            throw new InvalidOperationException("Initialization func for SingletonKeyDictionary cannot be null");

        switch (_initializationMode.Value)
        {
            case InitializationMode.AsyncKeyValue:
                if (_asyncKeyFunc is null)
                    throw new NullReferenceException("Initialization func for SingletonKeyDictionary cannot be null");

                return _asyncKeyFunc(key, arg1, arg2)
                    .AwaitSync();

            case InitializationMode.AsyncKeyTokenValue:
                if (_asyncKeyTokenFunc is null)
                    throw new NullReferenceException("Initialization func for SingletonKeyDictionary cannot be null");

                return _asyncKeyTokenFunc(key, arg1, arg2, cancellationToken)
                    .AwaitSync();

            case InitializationMode.AsyncValue:
                if (_asyncFunc is null)
                    throw new NullReferenceException("Initialization func for SingletonKeyDictionary cannot be null");

                return _asyncFunc(arg1, arg2)
                    .AwaitSync();

            case InitializationMode.SyncKeyValue:
                if (_keyFunc is null)
                    throw new NullReferenceException("Initialization func for SingletonKeyDictionary cannot be null");

                return _keyFunc(key, arg1, arg2);

            case InitializationMode.SyncKeyTokenValue:
                if (_keyTokenFunc is null)
                    throw new NullReferenceException("Initialization func for SingletonKeyDictionary cannot be null");

                return _keyTokenFunc(key, arg1, arg2, cancellationToken);

            case InitializationMode.SyncValue:
                if (_func is null)
                    throw new NullReferenceException("Initialization func for SingletonKeyDictionary cannot be null");

                return _func(arg1, arg2);

            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    public void SetInitialization(Func<TKey, T1, T2, ValueTask<TValue>> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        EnsureInitializationNotSet();

        _initializationMode = InitializationMode.AsyncKey;
        _asyncKeyFunc = func;
    }

    public void SetInitialization(Func<TKey, T1, T2, CancellationToken, ValueTask<TValue>> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        EnsureInitializationNotSet();

        _initializationMode = InitializationMode.AsyncKeyToken;
        _asyncKeyTokenFunc = func;
    }

    public void SetInitialization(Func<T1, T2, ValueTask<TValue>> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        EnsureInitializationNotSet();

        _initializationMode = InitializationMode.Async;
        _asyncFunc = func;
    }

    public void SetInitialization(Func<T1, T2, TValue> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        EnsureInitializationNotSet();

        _initializationMode = InitializationMode.Sync;
        _func = func;
    }

    public void SetInitialization(Func<TKey, T1, T2, TValue> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        EnsureInitializationNotSet();

        _initializationMode = InitializationMode.SyncKey;
        _keyFunc = func;
    }

    public void SetInitialization(Func<TKey, T1, T2, CancellationToken, TValue> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        EnsureInitializationNotSet();

        _initializationMode = InitializationMode.SyncKeyToken;
        _keyTokenFunc = func;
    }

    private void EnsureInitializationNotSet()
    {
        if (_initializationMode is not null)
            throw new InvalidOperationException("Setting the initialization of a SingletonKeyDictionary after it has already been set is not allowed");
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<bool> Remove(TKey key, CancellationToken cancellationToken = default) => TryRemoveAndDispose(key);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool RemoveSync(TKey key, CancellationToken cancellationToken = default) => TryRemoveAndDisposeSync(key);
    public async ValueTask<bool> Evict(TKey key, CancellationToken cancellationToken = default)
    {
        if (TryRemove(key, out TValue? instance))
        {
            await DisposeRemovedInstance(instance)
                .NoSync();
            return true;
        }

        // Without storage there cannot be a pending factory on this stripe.
        if (_dictionary is null)
        {
            if (cancellationToken.IsCancellationRequested)
                await ValueTask.FromCanceled(cancellationToken);
            ThrowIfDisposed();
            return false;
        }

        using (await _locks.For(key).Lock(cancellationToken)
                          .NoSync())
        {
            ConcurrentDictionary<TKey, TValue> dict = GetDictionaryOrThrow();

            if (!dict.TryRemove(key, out instance))
                return false;
        }

        await DisposeRemovedInstance(instance)
            .NoSync();

        return true;
    }

    public bool EvictSync(TKey key, CancellationToken cancellationToken = default)
    {
        if (TryRemove(key, out TValue? instance))
        {
            DisposeRemovedInstanceSync(instance);
            return true;
        }

        // Without storage there cannot be a pending factory on this stripe.
        if (_dictionary is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            return false;
        }

        using (_locks.For(key).LockSync(cancellationToken))
        {
            ConcurrentDictionary<TKey, TValue> dict = GetDictionaryOrThrow();

            if (!dict.TryRemove(key, out instance))
                return false;
        }

        DisposeRemovedInstanceSync(instance);
        return true;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryRemove(TKey key, out TValue? value)
    {
        ConcurrentDictionary<TKey, TValue>? dict = _dictionary;
        ThrowIfDisposed();
        if (dict is not null)
            return dict.TryRemove(key, out value);

        ArgumentNullException.ThrowIfNull(key);
        value = default;
        return false;
    }

    public async ValueTask<bool> TryRemoveAndDispose(TKey key)
    {
        if (TryRemove(key, out TValue? instance))
        {
            await DisposeRemovedInstance(instance)
                .NoSync();
            return true;
        }

        return false;
    }

    public bool TryRemoveAndDisposeSync(TKey key)
    {
        if (TryRemove(key, out TValue? instance))
        {
            DisposeRemovedInstanceSync(instance);
            return true;
        }

        return false;
    }

    public void Dispose()
    {
        if (!_disposed.TrySetTrue())
            return;

        _locks.WaitForWritersSync();
        ConcurrentDictionary<TKey, TValue>? dict = DetachDictionary();
        if (dict is null || dict.IsEmpty)
            return;

        foreach (KeyValuePair<TKey, TValue> pair in dict)
        {
            if (dict.TryRemove(pair.Key, out TValue? value))
                DisposeRemovedInstanceSync(value);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_disposed.TrySetTrue())
            return;

        await _locks.WaitForWriters().NoSync();
        ConcurrentDictionary<TKey, TValue>? dict = DetachDictionary();
        if (dict is null || dict.IsEmpty)
            return;

        foreach (KeyValuePair<TKey, TValue> pair in dict)
        {
            if (dict.TryRemove(pair.Key, out TValue? value))
                await DisposeRemovedInstance(value).NoSync();
        }
    }

    private static ValueTask<TValue> TryAddOrGetExisting(TKey key, TValue created, ConcurrentDictionary<TKey, TValue> dict)
    {
        return dict.TryAdd(key, created) ? new ValueTask<TValue>(created) : DisposeDuplicate(key, created, dict);
    }

    private static async ValueTask<TValue> DisposeDuplicate(TKey key, TValue created, ConcurrentDictionary<TKey, TValue> dict)
    {
        if (dict.TryGetValue(key, out TValue? existing))
        {
            await DisposeRemovedInstance(created)
                .NoSync();
            return existing;
        }

        await DisposeRemovedInstance(created)
            .NoSync();

        throw new InvalidOperationException("Unable to add or retrieve an existing singleton value.");
    }

    private TValue TryAddOrGetExistingSync(TKey key, TValue created, ConcurrentDictionary<TKey, TValue> dict)
    {
        if (dict.TryAdd(key, created))
            return created;

        if (dict.TryGetValue(key, out TValue? existing))
        {
            DisposeRemovedInstanceSync(created);
            return existing;
        }

        DisposeRemovedInstanceSync(created);
        throw new InvalidOperationException("Unable to add or retrieve an existing singleton value.");
    }

    private static void DisposeRemovedInstanceSync(TValue? instance)
    {
        switch (instance)
        {
            case IDisposable disposable:
                disposable.Dispose();
                break;
            case IAsyncDisposable asyncDisposable:
                asyncDisposable.DisposeAsync()
                               .AwaitSync();
                break;
        }
    }

    private static ValueTask DisposeRemovedInstance(TValue? instance)
    {
        if (instance is IAsyncDisposable asyncDisposable)
            return asyncDisposable.DisposeAsync();

        if (instance is IDisposable disposable)
            disposable.Dispose();

        return ValueTask.CompletedTask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ConcurrentDictionary<TKey, TValue> GetDictionaryOrThrow()
    {
        ConcurrentDictionary<TKey, TValue>? dict = _dictionary;
        if (dict is null || _disposed.Value)
            return InitializeDictionary();

        return dict;
    }

    private ConcurrentDictionary<TKey, TValue> InitializeDictionary()
    {
        // Coordinate the first allocation with disposal without locking populated reads.
        lock (_locks)
        {
            ThrowIfDisposed();
            return _dictionary ??= _locks.CreateDictionary<TValue>();
        }
    }

    private ConcurrentDictionary<TKey, TValue>? DetachDictionary()
    {
        lock (_locks)
        {
            ConcurrentDictionary<TKey, TValue>? dict = _dictionary;
            _dictionary = null;
            return dict;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfDisposed()
    {
        if (_disposed.Value)
            throw new ObjectDisposedException(nameof(SingletonKeyDictionary<TKey, TValue, T1, T2>));
    }
}
