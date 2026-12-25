#if WINDOWS
using System.Runtime.InteropServices;

namespace PhoneBox.Agent;

/// <summary>
/// The address in the address bar of the browser in front (Windows), read through UI Automation, the interface screen
/// readers use: no browser extension. Asked only while a "website in front" rule is on. The address stays in memory for
/// the comparison; it is never logged, kept or sent.
/// </summary>
internal sealed class FrontBrowser
{
    private const int AutomationId = 30011, ClassName = 30012, HasKeyboardFocus = 30008, Value = 30045, Descendants = 4;
    private const int WakeMs = 30_000;

    // each browser family's address bar: the property that finds it, and whether the browser shows it only once asked
    private static readonly Dictionary<string, (int Property, string Name, bool Wake)> Bars = Families();

    private readonly AddressWatch _watch = new();
    private nint _wokenWindow;
    private long _wokenAt;

    private static Dictionary<string, (int, string, bool)> Families()
    {
        var bars = new Dictionary<string, (int, string, bool)>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in new[] { "chrome", "msedge", "brave", "chromium" }) bars[p] = (ClassName, "OmniboxViewViews", false);
        foreach (var p in new[] { "firefox", "librewolf", "waterfox" }) bars[p] = (AutomationId, "urlbar-input", true);
        bars["vivaldi"] = (AutomationId, "urlFieldInput", true); // its whole window is a web page of its own
        return bars;
    }

    /// <summary>The address in this window in front, or null when it is no known browser or it cannot be told.</summary>
    public string? Address(FrontWindow.Owner? front, string title)
    {
        if (front is null || !Bars.TryGetValue(front.Process, out var bar)) { Forget(); return null; }
        var address = _watch.Look(front.Window, title, () => Read(front.Window, bar));
        // another window may have come to the front during the look
        return FrontWindow.Current()?.Window == front.Window ? address : null;
    }

    /// <summary>Drops what is known about the last page: another app is in front, or no rule asks any more.</summary>
    public void Forget() => _watch.Forget();

    private AddressBar? Read(nint window, (int Property, string Name, bool Wake) bar)
    {
        var automation = (IUIAutomation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("e22ad333-b25f-460c-83d0-0581107395c9"))!)!;
        var found = automation.ElementFromHandle(window)?.FindFirst(Descendants, automation.CreatePropertyCondition(bar.Property, bar.Name));
        if (found is null)
        {
            if (bar.Wake) Wake(window);
            return null;
        }
        return new((found.GetCurrentPropertyValue(Value) as string ?? "").Trim(), found.GetCurrentPropertyValue(HasKeyboardFocus) is true);
    }

    /// <summary>
    /// Asks the browser for its accessibility tree the way a screen reader does: Firefox and Vivaldi build it only then.
    /// The next look finds the bar.
    /// </summary>
    private void Wake(nint window)
    {
        if (_wokenWindow == window && Environment.TickCount64 - _wokenAt < WakeMs) return;
        _wokenWindow = window;
        _wokenAt = Environment.TickCount64;
        const uint getObject = 0x003D, abortIfHung = 2;
        SendMessageTimeout(window, getObject, 0, -4, abortIfHung, 500, out _); // OBJID_CLIENT
        SendMessageTimeout(window, getObject, 0, 1, abortIfHung, 500, out _);  // the id Chromium answers to a screen reader
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeout(nint window, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nint result);

    // The few UI Automation methods used here; the ones before them only keep their place in the table.
    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        void CompareElements(); void CompareRuntimeIds(); void GetRootElement();
        IUIAutomationElement? ElementFromHandle(nint window);
        void ElementFromPoint(); void GetFocusedElement(); void GetRootElementBuildCache(); void ElementFromHandleBuildCache();
        void ElementFromPointBuildCache(); void GetFocusedElementBuildCache(); void CreateTreeWalker(); void ControlViewWalker();
        void ContentViewWalker(); void RawViewWalker(); void RawViewCondition(); void ControlViewCondition();
        void ContentViewCondition(); void CreateCacheRequest(); void CreateTrueCondition(); void CreateFalseCondition();
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object CreatePropertyCondition(int property, [MarshalAs(UnmanagedType.Struct)] object value);
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        void SetFocus(); void GetRuntimeId();
        IUIAutomationElement? FindFirst(int scope, [MarshalAs(UnmanagedType.IUnknown)] object condition);
        void FindAll(); void FindFirstBuildCache(); void FindAllBuildCache(); void BuildUpdatedCache();
        [return: MarshalAs(UnmanagedType.Struct)]
        object? GetCurrentPropertyValue(int property);
    }
}
#endif
