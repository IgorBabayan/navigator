namespace Navigator.Core.Interaction;

/// <summary>
/// "Spring-loaded" folders: while something is dragged, resting on a folder for <see cref="Delay"/> opens it. This class
/// only decides when; the view runs one timer and asks <see cref="Due"/> when it fires. Each hover fires at most once:
/// the pointer must leave the folder (or the drag must end) before the same folder can fire again.
/// </summary>
public sealed class HoverActivation(TimeSpan delay)
{
    /// <summary>The usual spring-loading delay of desktop file managers.</summary>
    public static readonly TimeSpan DefaultDelay = TimeSpan.FromMilliseconds(900);

    private string? _target;
    private long _since;
    private bool _fired;

    public TimeSpan Delay { get; } = delay;

    public string? Target => _target;

    /// <summary>
    /// Reports the folder under the pointer (null when there is none). Returns true when the target changed, i.e. when
    /// the caller should restart its timer.
    /// </summary>
    public bool Hover(string? target, long nowMilliseconds)
    {
        if (string.Equals(target, _target, StringComparison.Ordinal))
            return false;
        _target = target;
        _since = nowMilliseconds;
        _fired = false;
        return true;
    }

    /// <summary>The folder to open now, or null (nothing hovered, not long enough, or already opened).</summary>
    public string? Due(long nowMilliseconds)
    {
        if (_target is null || _fired || nowMilliseconds - _since < (long)Delay.TotalMilliseconds)
            return null;
        _fired = true;
        return _target;
    }

    /// <summary>The drag left the view or ended.</summary>
    public void Reset()
    {
        _target = null;
        _fired = false;
    }
}
