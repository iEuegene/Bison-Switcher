namespace Kright.Services;

/// <summary>Shift pressed and released twice in a row, with nothing in between. A Shift held
/// for a capital letter, a selection or a click is not a tap. Times are in milliseconds.</summary>
public sealed class DoubleTap
{
    public const int MaxHold = 250, MaxGap = 400;

    private bool _isDown, _clean;
    private long _downAt, _tapAt = long.MinValue / 2;

    /// <summary>Another key, a click or the wheel: start over.</summary>
    public void Cancel()
    {
        _clean = false;
        _tapAt = long.MinValue / 2;
    }

    /// <summary>A Shift event. True on the release that completes the second tap.</summary>
    public bool OnShift(bool down, long now, bool otherModifier)
    {
        if (otherModifier) Cancel();
        if (down)
        {
            if (_isDown) return false; // auto-repeat, or the other Shift on top
            _isDown = true;
            _clean = !otherModifier;
            _downAt = now;
            return false;
        }
        _isDown = false;
        if (!_clean || now - _downAt > MaxHold) { Cancel(); return false; }
        _clean = false;
        if (_downAt - _tapAt <= MaxGap) { _tapAt = long.MinValue / 2; return true; }
        _tapAt = now;
        return false;
    }
}
