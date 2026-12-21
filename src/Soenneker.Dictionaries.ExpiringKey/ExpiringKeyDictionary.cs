using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Dictionaries.ExpiringKey.Abstract;

namespace Soenneker.Dictionaries.ExpiringKey;

/// <inheritdoc cref="IExpiringKeyDictionary" />
public sealed class ExpiringKeyDictionary : IExpiringKeyDictionary
{
    private readonly Dictionary<string, Timer> _keyDict = new(StringComparer.Ordinal);
    private readonly Lock _lifecycleLock = new();
    private bool _disposed;

    public bool ContainsKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        lock (_lifecycleLock)
        {
            ThrowIfDisposed();
            return _keyDict.ContainsKey(key);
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

            ref Timer? slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_keyDict, key, out _);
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

            ref Timer? slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_keyDict, key, out bool exists);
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

            ref Timer? slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_keyDict, key, out _);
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
            _keyDict.Remove(key, out Timer? timer);
            return timer;
        }
    }

    private Timer InitializeSlot(ref Timer? slot, string key, int expirationTimeMilliseconds)
    {
        try
        {
            return slot = CreateTimer(key, expirationTimeMilliseconds);
        }
        catch
        {
            _keyDict.Remove(key);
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
            if (_keyDict.TryGetValue(key, out Timer? current) && ReferenceEquals(current, timer))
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

    public async ValueTask Clear()
    {
        Timer[] timers = Drain(markDisposed: false);

        for (var i = 0; i < timers.Length; i++)
            await timers[i].DisposeAsync().ConfigureAwait(false);
    }

    public void Dispose() => DrainSync(markDisposed: true);

    public async ValueTask DisposeAsync()
    {
        Timer[] timers = Drain(markDisposed: true);

        for (var i = 0; i < timers.Length; i++)
            await timers[i].DisposeAsync().ConfigureAwait(false);
    }

    private void DrainSync(bool markDisposed)
    {
        lock (_lifecycleLock)
        {
            if (_disposed && markDisposed)
                return;

            ThrowIfDisposed();
            _disposed = markDisposed;

            // Dispose does not wait for callbacks. Async disposal must still await outside the lock.
            if (_keyDict.Count == 0)
                return;

            foreach (Timer timer in _keyDict.Values)
                timer.Dispose();

            _keyDict.Clear();
        }
    }

    private Timer[] Drain(bool markDisposed)
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                if (!markDisposed)
                    ThrowIfDisposed();

                return Array.Empty<Timer>();
            }

            if (markDisposed)
                _disposed = true;

            if (_keyDict.Count == 0)
                return [];

            Timer[] timers = _keyDict.Values.ToArray();
            _keyDict.Clear();
            return timers;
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
