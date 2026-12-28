using System.Collections.Concurrent;

namespace EffortlessMCP.Features.Security.Contracts;

public interface ICallLimiter
{
    /// <summary>Null when the call may continue, otherwise the number of seconds to wait.</summary>
    int? Count(string environment, string principal, bool anonymous, int perPrincipal, int perEnvironment);
    ValueTask<IDisposable?> EnterEnvironmentAsync(string environment, int inFlight, CancellationToken ct);
    ValueTask<IDisposable?> EnterBackendAsync(string origin, int inFlight, CancellationToken ct);
}

/// <summary>Limits kept in this process. The table has a fixed maximum size, and strangers can never push out signed-in callers.</summary>
public sealed class ProcessLimiter(TimeProvider time) : ICallLimiter
{
    public const int MaxEntries = 50_000;
    private sealed class Window { public long Minute; public int Current, Previous; public long LastSeen; public bool Anonymous; }
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1001", Justification = "The semaphore's wait handle is never created, so there is nothing to release.")]
    private sealed class Slots(int size) { public readonly SemaphoreSlim Free = new(size); public readonly int Size = size; public int Waiting; public long LastSeen; }
    private readonly ConcurrentDictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Slots> _slots = new(StringComparer.Ordinal);
    private long _nextSweep;
    public int Entries => _windows.Count;
    public int InFlight => _slots.Values.Sum(s => s.Size - s.Free.CurrentCount);

    public int? Count(string environment, string principal, bool anonymous, int perPrincipal, int perEnvironment)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds(); Sweep(now);
        var key = $"{environment}|{(anonymous ? "a" : "p")}|{principal}";
        if (!_windows.ContainsKey(key) && _windows.Count >= MaxEntries)
        {
            if (anonymous) return 60;
            foreach (var w in _windows.Where(w => w.Value.Anonymous).Take(100)) _windows.TryRemove(w);
        }
        return Take(_windows.GetOrAdd(key, _ => new() { Anonymous = anonymous }), perPrincipal, now) ?? Take(_windows.GetOrAdd($"{environment}|env", _ => new()), perEnvironment, now);
    }

    /// <summary>A sliding minute built from two fixed ones: the last minute counts for the part that is still inside the window.</summary>
    private static int? Take(Window w, int limit, long now)
    {
        var minute = now / 60_000; var into = now % 60_000;
        lock (w)
        {
            w.LastSeen = now;
            if (minute != w.Minute) { w.Previous = minute == w.Minute + 1 ? w.Current : 0; w.Current = 0; w.Minute = minute; }
            if (w.Current + w.Previous * (60_000 - into) / 60_000.0 >= limit) return Math.Max(1, (int)((60_000 - into) / 1000));
            w.Current++; return null;
        }
    }

    private void Sweep(long now)
    {
        var due = Interlocked.Read(ref _nextSweep);
        if (now < due || Interlocked.CompareExchange(ref _nextSweep, now + 60_000, due) != due) return;
        foreach (var w in _windows) if (now - w.Value.LastSeen > 600_000) _windows.TryRemove(w);
        foreach (var s in _slots) if (now - Interlocked.Read(ref s.Value.LastSeen) > 600_000 && s.Value.Free.CurrentCount == s.Value.Size && s.Value.Waiting == 0) _slots.TryRemove(s);
    }

    public ValueTask<IDisposable?> EnterEnvironmentAsync(string environment, int inFlight, CancellationToken ct) => EnterAsync("e|" + environment, inFlight, int.MaxValue, TimeSpan.FromSeconds(1), ct);
    public ValueTask<IDisposable?> EnterBackendAsync(string origin, int inFlight, CancellationToken ct) => EnterAsync("b|" + origin, inFlight, 20, TimeSpan.FromSeconds(2), ct);

    private async ValueTask<IDisposable?> EnterAsync(string key, int size, int maxWaiting, TimeSpan wait, CancellationToken ct)
    {
        var s = _slots.GetOrAdd($"{key}|{size}", _ => new(size)); Interlocked.Exchange(ref s.LastSeen, time.GetUtcNow().ToUnixTimeMilliseconds());
        if (s.Free.Wait(0, CancellationToken.None)) return new Release(s.Free);
        if (Interlocked.Increment(ref s.Waiting) > maxWaiting) { Interlocked.Decrement(ref s.Waiting); return null; }
        try { return await s.Free.WaitAsync(wait, ct) ? new Release(s.Free) : null; }
        finally { Interlocked.Decrement(ref s.Waiting); }
    }
    private sealed class Release(SemaphoreSlim s) : IDisposable { private int _done; public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) s.Release(); } }
}
