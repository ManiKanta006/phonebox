namespace PhoneBox.Agent;

/// <summary>Finding the one widget a phone request comes from, for features that act on the computer per widget.</summary>
public static class PanelWidgets
{
    /// <summary>
    /// The widget of <paramref name="type"/> the phone names as "pageId/widgetId" ("pageId/stackId:cardId" for a Smart
    /// Stack card), if it is on an enabled page this phone shows and (in a stack) an enabled card. Null otherwise: there
    /// is no fallback to another widget, so each widget's own options decide.
    /// </summary>
    public static WidgetConfig? Find(AgentConfig c, string? deviceId, string? key, string type) =>
        FindOnPages(c.PagesFor(deviceId), key, type);

    internal static WidgetConfig? FindOnPages(IEnumerable<PageConfig> pages, string? key, string type) =>
        string.IsNullOrEmpty(key) ? null : Keyed(pages).FirstOrDefault(x => x.W.Type == type && x.Key == key).W;

    /// <summary>Every widget of <paramref name="type"/> on an enabled page of any phone (and, in a stack, an enabled card).</summary>
    public static IEnumerable<WidgetConfig> OnEnabledPages(AgentConfig c, string type) => Keyed(c.Pages).Select(x => x.W).Where(w => w.Type == type);

    /// <summary>Every widget of <paramref name="type"/> on an enabled page this phone shows.</summary>
    public static IEnumerable<WidgetConfig> OnPagesOf(AgentConfig c, string? deviceId, string type) =>
        Keyed(c.PagesFor(deviceId)).Select(x => x.W).Where(w => w.Type == type);

    // the widgets of the enabled pages among these, Smart Stack cards as widgets of their own, each with its key
    private static IEnumerable<(string Key, WidgetConfig W)> Keyed(IEnumerable<PageConfig> pages) =>
        pages.Where(p => p.Enabled).SelectMany(p => (p.Widgets ?? []).SelectMany(w =>
            new[] { (Key: p.Id + "/" + w.Id, W: w) }.Concat(StackWidgets.Children(w).Where(ch => ch.Enabled)
                .Select(ch => (Key: p.Id + "/" + w.Id + ":" + ch.Id, W: new WidgetConfig { Id = ch.Id, Type = ch.Type, Options = ch.Options })))));
}
