using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.ValueTask;

namespace Soenneker.Dictionaries.SingletonKeys;

public partial class SingletonKeyDictionary<TKey, TValue, T1, T2> where TKey : notnull
{
    /// <summary>
    /// Executes the clear sync operation.
    /// </summary>
    public void ClearSync()
    {
        if (_dictionary is null)
        {
            ThrowIfDisposed();
            return;
        }

        using (_locks.LockAllSync())
        {
            ConcurrentDictionary<TKey, TValue> dict = GetDictionaryOrThrow();

            if (dict.IsEmpty)
                return;

            foreach (KeyValuePair<TKey, TValue> kvp in dict)
            {
                if (dict.TryRemove(kvp.Key, out TValue? instance))
                    DisposeRemovedInstanceSync(instance);
            }
        }
    }

    /// <summary>
    /// Executes the clear operation.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async ValueTask Clear(CancellationToken cancellationToken = default)
    {
        if (_dictionary is null)
        {
            if (cancellationToken.IsCancellationRequested)
                await ValueTask.FromCanceled(cancellationToken);
            ThrowIfDisposed();
            return;
        }

        using (await _locks.LockAll(cancellationToken)
                          .NoSync())
        {
            ConcurrentDictionary<TKey, TValue> dict = GetDictionaryOrThrow();

            if (dict.IsEmpty)
                return;

            foreach (KeyValuePair<TKey, TValue> kvp in dict)
            {
                if (dict.TryRemove(kvp.Key, out TValue? instance))
                    await DisposeRemovedInstance(instance)
                        .NoSync();
            }
        }
    }
}
