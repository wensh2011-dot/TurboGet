namespace TurboGet.Core.Engine;

/// <summary>Global token-bucket style speed limiter shared by all connections.</summary>
public sealed class SpeedLimiter
{
    private readonly object _lock = new();
    private long _bytesPerSecond; // 0 = unlimited
    private double _allowance;
    private long _lastTicks = Environment.TickCount64;

    public long BytesPerSecond
    {
        get => Interlocked.Read(ref _bytesPerSecond);
        set
        {
            lock (_lock) { _bytesPerSecond = Math.Max(0, value); _allowance = 0; _lastTicks = Environment.TickCount64; }
        }
    }

    public async ValueTask WaitAsync(int bytes, CancellationToken ct)
    {
        while (true)
        {
            TimeSpan delay;
            lock (_lock)
            {
                if (_bytesPerSecond <= 0) return;

                var now = Environment.TickCount64;
                _allowance += (now - _lastTicks) / 1000.0 * _bytesPerSecond;
                _lastTicks = now;
                // Burst of at most one second worth of data.
                if (_allowance > _bytesPerSecond) _allowance = _bytesPerSecond;

                if (_allowance >= 0)
                {
                    _allowance -= bytes;
                    return;
                }
                delay = TimeSpan.FromSeconds(Math.Min(1.0, -_allowance / _bytesPerSecond));
            }
            await Task.Delay(delay < TimeSpan.FromMilliseconds(5) ? TimeSpan.FromMilliseconds(5) : delay, ct).ConfigureAwait(false);
        }
    }
}
