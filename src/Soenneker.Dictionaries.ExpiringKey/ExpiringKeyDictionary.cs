using System;
using System.Collections.Generic;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Dictionaries.ExpiringKey.Abstract;

namespace Soenneker.Dictionaries.ExpiringKey;

/// <inheritdoc cref="IExpiringKeyDictionary" />
public sealed class ExpiringKeyDictionary : IExpiringKeyDictionary
{
    private Dictionary<string, Timer>? _keyDict;
    private readonly Lock _lifecycleLock = new();
    private bool _disposed;

    public bool ContainsKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        lock (_lifecycleLock)
        {
            ThrowIfDisposed();
            return _keyDict?.ContainsKey(key) == true;
        }
    }

    public void AddOrUpdate(string key, int expirationTimeMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(key);
        ValidateExpiration(expirationTimeMilliseconds);

        lock (_lifecycleLock)
        {
            ThrowIfDisposed();

            Timer replacement = CreateTimer(key, expirationTimeMilliseconds);

            ref Timer? slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_keyDict ?? CreateDictionary(), key, out _);
            Timer? current = slot;
            slot = replacement;
            current?.Dispose();
        }
    }

    public bool TryAdd(string key, int expirationTimeMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(key);
        ValidateExpiration(expirationTimeMilliseconds);

        lock (_lifecycleLock)
        {
            ThrowIfDisposed();

            ref Timer? slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_keyDict ?? CreateDictionary(), key, out bool exists);
            if (exists)
                return false;

            InitializeSlot(ref slot, key, expirationTimeMilliseconds);
            return true;
        }
    }

    public Timer GetOrAdd(string key, int expirationTimeMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(key);
        ValidateExpiration(expirationTimeMilliseconds);

        lock (_lifecycleLock)
        {
            ThrowIfDisposed();

            ref Timer? slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_keyDict ?? CreateDictionary(), key, out _);
            return slot ?? InitializeSlot(ref slot, key, expirationTimeMilliseconds);
        }
    }

    public async ValueTask TryRemove(string key)
    {
        Timer? timer = Take(key);

        if (timer is not null)
            await timer.DisposeAsync().ConfigureAwait(false);
    }

    public void TryRemoveSync(string key) => Take(key)?.Dispose();

    public async ValueTask<bool> Remove(string key)
    {
        Timer? timer = Take(key);

        if (timer is null)
            return false;

        await timer.DisposeAsync().ConfigureAwait(false);
        return true;
    }

    public bool RemoveSync(string key)
    {
        Timer? timer = Take(key);

        if (timer is null)
            return false;

        timer.Dispose();
        return true;
    }

    private Timer? Take(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        lock (_lifecycleLock)
        {
            ThrowIfDisposed();
            return _keyDict is not null && _keyDict.Remove(key, out Timer? timer) ? timer : null;
        }
    }

    private Dictionary<string, Timer> CreateDictionary() => _keyDict = new(StringComparer.Ordinal);

    private Timer InitializeSlot(ref Timer? slot, string key, int expirationTimeMilliseconds)
    {
        try
        {
            return slot = CreateTimer(key, expirationTimeMilliseconds);
        }
        catch
        {
            _keyDict!.Remove(key);
            throw;
        }
    }

    private Timer CreateTimer(string key, int expirationTimeMilliseconds)
    {
        var state = new ExpirationState(this, key);
        var timer = new Timer(static value => ((ExpirationState)value!).Expire(), state, expirationTimeMilliseconds, Timeout.Infinite);
        state.Timer = timer;
        return timer;
    }

    private void Expire(string key, ExpirationState state)
    {
        Timer timer;
        lock (_lifecycleLock)
        {
            // A zero-delay callback may start before CreateTimer publishes the timer under this lock.
            timer = state.Timer;
            if (_keyDict is not null && _keyDict.TryGetValue(key, out Timer? current) && ReferenceEquals(current, timer))
                _keyDict.Remove(key);
        }

        timer.Dispose();
    }

    private sealed class ExpirationState
    {
        private readonly ExpiringKeyDictionary _owner;
        private readonly string _key;

        internal Timer Timer { get; set; } = null!;

        internal ExpirationState(ExpiringKeyDictionary owner, string key)
        {
            _owner = owner;
            _key = key;
        }

        internal void Expire() => _owner.Expire(_key, this);
    }

    public void ClearSync() => DrainSync(markDisposed: false);

    public ValueTask Clear() => DrainAsync(markDisposed: false);

    public void Dispose() => DrainSync(markDisposed: true);

    public ValueTask DisposeAsync() => DrainAsync(markDisposed: true);

    private void DrainSync(bool markDisposed)
    {
        lock (_lifecycleLock)
        {
            if (_disposed && markDisposed)
                return;

            ThrowIfDisposed();
            _disposed = markDisposed;

            // Dispose does not wait for callbacks. Async disposal must still await outside the lock.
            if (_keyDict is null || _keyDict.Count == 0)
                return;

            foreach (KeyValuePair<string, Timer> entry in _keyDict)
                entry.Value.Dispose();

            _keyDict.Clear();
        }
    }

    private ValueTask DrainAsync(bool markDisposed)
    {
        Timer[]? timers = null;
        Timer? single = null;
        int count;
        lock (_lifecycleLock)
        {
            if (_disposed)
                return markDisposed ? ValueTask.CompletedTask : ValueTask.FromException(new ObjectDisposedException(nameof(ExpiringKeyDictionary)));

            _disposed = markDisposed;

            if (_keyDict is null || _keyDict.Count == 0)
                return ValueTask.CompletedTask;

            count = _keyDict.Count;
            if (count == 1)
            {
                var entries = _keyDict.GetEnumerator();
                entries.MoveNext();
                single = entries.Current.Value;
            }
            else
            {
                timers = ArrayPool<Timer>.Shared.Rent(count);
                _keyDict.Values.CopyTo(timers, 0);
            }
            _keyDict.Clear();
        }

        return timers is null ? single!.DisposeAsync() : DisposeTimers(timers, count);
    }

    private static async ValueTask DisposeTimers(Timer[] timers, int count)
    {
        // Callbacks can take the lifecycle lock. Keep the detached snapshot until
        // every disposal has completed and clear references before returning it.
        try
        {
            for (int i = 0; i < count; i++)
                await timers[i].DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<Timer>.Shared.Return(timers, clearArray: true);
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(ExpiringKeyDictionary));
    }

    private static void ValidateExpiration(int expirationTimeMilliseconds)
    {
        if (expirationTimeMilliseconds < Timeout.Infinite)
            throw new ArgumentOutOfRangeException(nameof(expirationTimeMilliseconds));
    }
}
