namespace Navigator.Presentation.Items;

/// <summary>
/// Type-to-select with the semantics of the Windows Explorer / Win32 ListView incremental search:
/// <list type="bullet">
/// <item>Characters typed within <see cref="TimeoutMs"/> of each other accumulate into one search string; a pause starts a new one.</item>
/// <item>Repeated-letter mode: while every typed character is the same letter ("l", "ll", "lll"), each press moves to the
/// <i>next</i> item starting with that letter, wrapping around — even when an item literally starts with "lll".</item>
/// <item>Prefix mode: as soon as a different character is typed ("lla"), the whole string is a prefix and the search starts
/// at the focused item itself, so a still-matching item stays selected while the user keeps typing.</item>
/// <item>No match: the selection is left unchanged; the typed text is kept so the next character can still match.</item>
/// </list>
/// Pure state machine (time is passed in), so it is unit-testable and allocation-light: one string per keystroke.
/// </summary>
public sealed class TypeAheadSearch
{
    /// <summary>Reset delay: Explorer's file view resets after roughly a second without typing.</summary>
    public const int DefaultTimeoutMs = 1000;

    private string _text = string.Empty;
    private long _lastAt;
    private bool _repeated;

    public TypeAheadSearch(int timeoutMs = DefaultTimeoutMs)
        => TimeoutMs = Math.Max(1, timeoutMs);

    public int TimeoutMs { get; }

    /// <summary>The accumulated search string (may be stale; check <see cref="IsActive"/>).</summary>
    public string Text => _text;

    /// <summary>A search string is being typed at <paramref name="now"/> (milliseconds, e.g. <see cref="Environment.TickCount64"/>).</summary>
    public bool IsActive(long now) => _text.Length > 0 && now - _lastAt <= TimeoutMs;

    public void Reset()
    {
        _text = string.Empty;
        _repeated = false;
    }

    /// <summary>
    /// Adds <paramref name="input"/> to the search and moves the selection to the match.
    /// Returns the newly selected item, or <c>null</c> when nothing matches (selection untouched).
    /// </summary>
    public FileItemViewModel? Type(ItemSelection selection, string input, long now)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (string.IsNullOrEmpty(input))
            return null;

        if (!IsActive(now))
        {
            _text = input;
            _repeated = IsSingleRepeatedChar(input, input[0]);
        }
        else
        {
            _repeated = _repeated && IsSingleRepeatedChar(input, _text[0]);
            _text += input;
        }

        _lastAt = now;
        return _repeated
            ? selection.JumpToPrefix(_text.AsSpan(0, 1), includeFocused: false)
            : selection.JumpToPrefix(_text.AsSpan(), includeFocused: _text.Length > 1);
    }

    private static bool IsSingleRepeatedChar(string text, char letter)
    {
        foreach (var c in text)
        {
            if (char.ToUpperInvariant(c) != char.ToUpperInvariant(letter))
                return false;
        }

        return true;
    }
}
