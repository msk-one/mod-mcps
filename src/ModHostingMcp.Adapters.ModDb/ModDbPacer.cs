namespace ModHostingMcp.Adapters.ModDb;

/// <summary>
/// Paces requests to ModDB's web host: at most one per <see cref="ModDbOptions.MinRequestInterval"/> and
/// <see cref="ModDbOptions.WindowRequestLimit"/> per <see cref="ModDbOptions.Window"/>. One pacer is shared by
/// every session an adapter opens, so separate tool calls, and calls running at the same time, share the limits.
/// </summary>
public sealed class ModDbPacer(ModDbOptions options, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<DateTimeOffset> _window = new();
    private DateTimeOffset? _lastRequest;

    public async Task WaitForTurnAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_lastRequest is { } last)
            {
                await DelayUntilAsync(last + options.MinRequestInterval, ct);
            }

            var now = _time.GetUtcNow();
            while (_window.Count > 0 && now - _window.Peek() >= options.Window)
            {
                _window.Dequeue();
            }

            if (_window.Count >= options.WindowRequestLimit)
            {
                await DelayUntilAsync(_window.Peek() + options.Window, ct);
                _window.Dequeue();
            }

            var stamp = _time.GetUtcNow();
            _lastRequest = stamp;
            _window.Enqueue(stamp);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task DelayUntilAsync(DateTimeOffset target, CancellationToken ct)
    {
        var wait = target - _time.GetUtcNow();
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, _time, ct);
        }
    }
}
