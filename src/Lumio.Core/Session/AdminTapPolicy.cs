namespace Lumio.Core.Session;

/// <summary>Recognizes the secret four-tap gesture in the top-right corner.</summary>
public sealed class AdminTapPolicy
{
    public const int RequiredTaps = 4;
    public const int MaxGapMilliseconds = 1500;

    private readonly DateTime _started;
    private int _taps;
    private DateTime _lastTap = DateTime.MinValue;

    public AdminTapPolicy(DateTime started) => _started = started;

    public int Taps => _taps;

    /// <summary>Registers a tap at <paramref name="now"/>; returns true on the fourth tap in a row.</summary>
    public bool RegisterTap(DateTime now)
    {
        if (_taps > 0 && (now - _lastTap).TotalMilliseconds > MaxGapMilliseconds)
            _taps = 0;

        _lastTap = now;
        _taps++;
        if (_taps < RequiredTaps)
            return false;

        _taps = 0;
        return true;
    }
}
