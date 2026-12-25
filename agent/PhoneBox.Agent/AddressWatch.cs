namespace PhoneBox.Agent;

/// <summary>
/// When to look at the address bar of the window in front, and what is known between two looks. A look that finds no bar
/// has walked the browser's whole tree, the page included, so a window without one (full screen, a pop-up, an app window)
/// is soon asked only now and then; and a browser that answers late never holds up the other rules a second time.
/// </summary>
internal sealed class AddressWatch
{
    /// <summary>Looks without a bar before they are spaced out: a browser that was just woken needs a few.</summary>
    internal const int QuickLooks = 5;
    /// <summary>Between two looks at a window that has shown no bar, while its title stays the same.</summary>
    internal const int IdleMs = 15_000;
    /// <summary>The same after its title changed: another tab may have the bar back, but a title can also change every second.</summary>
    internal const int TitleMs = 5_000;

    /// <summary>How long the pass that starts a look waits for it.</summary>
    internal int WaitMs = 1000;
    internal Func<long> Ticks = () => Environment.TickCount64;

    private Task<AddressBar?>? _read;
    private (nint Window, string Title) _readOf, _keptOf;
    private (nint Window, int Title) _missOf; // the title only as a hash: this outlives the page
    private string? _kept;
    private bool _forgotten; // the read under way was started before Forget
    private int _misses;
    private long _missAt;

    /// <summary>The address in this window, or null when it cannot be told; <paramref name="read"/> looks at its bar.</summary>
    public string? Look(nint window, string title, Func<AddressBar?> read)
    {
        var of = (window, title);
        if (_read is not null)
        {
            // started on an earlier pass, which has waited for it already
            if (!_read.IsCompleted) return Kept(of);
            Take();
            if (_readOf == of) return Kept(of);
        }
        if (!Due(of)) return Kept(of);
        _readOf = of;
        _read = Task.Run(read);
        try { if (!_read.Wait(WaitMs)) return Kept(of); }
        catch (AggregateException) { } // the window closed, or the browser refused: nothing found
        Take();
        return Kept(of);
    }

    /// <summary>
    /// Drops the address and title that are known, and the answer of a read still under way. How often a window without
    /// a bar is asked is not started over.
    /// </summary>
    public void Forget()
    {
        (_kept, _keptOf) = (null, default);
        _forgotten = _read is not null;
        if (_read is null) _readOf = default;
        else if (_read.IsCompleted) Take();
    }

    private string? Kept((nint, string) of) => _keptOf == of ? _kept : null;

    private bool Due((nint Window, string Title) of) =>
        _misses < QuickLooks || _missOf.Window != of.Window
        || Ticks() - _missAt >= (_missOf.Title == of.Title.GetHashCode() ? IdleMs : TitleMs);

    private void Take()
    {
        var seen = _read!.IsCompletedSuccessfully ? _read.Result : null;
        _ = _read.Exception; // seen, so it is not reported as unobserved
        _read = null;
        if (seen is not null) _misses = 0;
        else
        {
            _misses = _missOf.Window == _readOf.Window ? _misses + 1 : 1;
            _missOf = (_readOf.Window, _readOf.Title.GetHashCode());
            _missAt = Ticks();
        }
        if (_forgotten) { (_forgotten, _readOf) = (false, default); return; }
        _kept = AddressBar.Next(Kept(_readOf), seen);
        _keptOf = _readOf;
    }
}
