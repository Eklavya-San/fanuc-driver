namespace FanucStudio.Desktop.Services;

public sealed class CrashBackoffPolicy
{
    public static readonly TimeSpan[] DefaultSchedule =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10)
    ];

    private readonly object _gate = new();
    private readonly Queue<DateTimeOffset> _crashTimes = new();
    private readonly TimeSpan[] _schedule;
    private readonly int _maxCrashesInWindow;
    private readonly TimeSpan _window;
    private readonly Func<DateTimeOffset> _clock;

    public bool IsPaused
    {
        get
        {
            lock (_gate)
                return _isPaused;
        }
    }

    public int RecentCrashCount
    {
        get
        {
            lock (_gate)
            {
                Prune(_clock());
                return _crashTimes.Count;
            }
        }
    }

    private bool _isPaused;

    public CrashBackoffPolicy(
        int maxCrashesInWindow = 3,
        TimeSpan? window = null,
        TimeSpan[]? schedule = null,
        Func<DateTimeOffset>? clock = null)
    {
        if (maxCrashesInWindow < 1)
            throw new ArgumentOutOfRangeException(nameof(maxCrashesInWindow), "Must be at least 1.");

        _maxCrashesInWindow = maxCrashesInWindow;
        _window = window ?? TimeSpan.FromSeconds(60);
        _schedule = schedule is { Length: > 0 } ? [.. schedule] : DefaultSchedule;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public TimeSpan? RecordCrash()
    {
        lock (_gate)
        {
            var now = _clock();
            Prune(now);
            _crashTimes.Enqueue(now);

            if (_crashTimes.Count >= _maxCrashesInWindow)
            {
                _isPaused = true;
                return null;
            }

            _isPaused = false;
            var index = Math.Min(_crashTimes.Count - 1, _schedule.Length - 1);
            return _schedule[index];
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _crashTimes.Clear();
            _isPaused = false;
        }
    }

    private void Prune(DateTimeOffset now)
    {
        while (_crashTimes.Count > 0 && now - _crashTimes.Peek() >= _window)
        {
            _crashTimes.Dequeue();
        }

        if (_crashTimes.Count < _maxCrashesInWindow)
            _isPaused = false;
    }
}
