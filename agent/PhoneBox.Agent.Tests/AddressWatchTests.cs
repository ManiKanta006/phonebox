using System.Diagnostics;
using PhoneBox.Agent;
using Xunit;

/// <summary>How often a "website in front" rule looks at the browser's address bar, and that a late answer holds nothing up.</summary>
public sealed class AddressWatchTests
{
    private long _now = 1_000_000;
    private int _looks;
    private AddressBar? _bar;

    private AddressWatch Watch() => new() { Ticks = () => _now, WaitMs = 10_000 };

    private string? Pass(AddressWatch w, nint window = 1, string title = "Video")
    {
        _now += 1500;
        return w.Look(window, title, () => { Interlocked.Increment(ref _looks); return _bar; });
    }

    private void Passes(AddressWatch w, int count, nint window = 1, string title = "Video") { for (var i = 0; i < count; i++) Pass(w, window, title); }

    [Fact]
    public void AWindowWithoutABarIsAskedAFewTimesThenRarely()
    {
        var w = Watch();
        Passes(w, AddressWatch.QuickLooks);
        Assert.Equal(AddressWatch.QuickLooks, _looks);
        Passes(w, 40); // a minute
        Assert.Equal(AddressWatch.QuickLooks + 4, _looks);
    }

    [Fact]
    public void ABrowserThatWasJustWokenIsFoundOnAQuickLook()
    {
        var w = Watch();
        Passes(w, 3);
        _bar = new("a.example", false);
        Assert.Equal("a.example", Pass(w));
        Passes(w, 10);
        Assert.Equal(14, _looks); // a bar that is there is read on every pass
    }

    [Fact]
    public void AnotherWindowIsAskedAtOnceAndANewTitleSoon()
    {
        var w = Watch();
        Passes(w, 10);
        _bar = new("b.example", false);
        Assert.Equal("b.example", Pass(w, window: 2));

        _bar = null;
        Passes(w, 10);
        _bar = new("c.example", false);
        string? seen = null;
        for (var i = 0; i < 4 && seen is null; i++) seen = Pass(w, title: "Another tab");
        Assert.Equal("c.example", seen);
    }

    [Fact]
    public void ATitleThatChangesAllTheTimeDoesNotBringTheQuickLooksBack()
    {
        var w = Watch();
        Passes(w, AddressWatch.QuickLooks);
        _looks = 0;
        for (var i = 0; i < 40; i++) Pass(w, title: $"00:{i}");
        Assert.InRange(_looks, 1, 60_000 / AddressWatch.TitleMs);
    }

    [Fact]
    public void FullScreenKeepsThePageItKnew()
    {
        var w = Watch();
        _bar = new("a.example", false);
        Pass(w);
        _bar = null;
        for (var i = 0; i < 30; i++) Assert.Equal("a.example", Pass(w));
    }

    [Fact]
    public void ALateAnswerIsWaitedForOnceAndUsedWhenItComes()
    {
        var w = Watch();
        w.WaitMs = 50;
        using var answer = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        AddressBar? Slow() { _looks++; started.Set(); answer.Wait(TimeSpan.FromSeconds(30)); done.Set(); return new("a.example", false); }
        Assert.Null(w.Look(1, "Page", Slow));
        Assert.True(started.Wait(TimeSpan.FromSeconds(30))); // a busy machine may start it late
        w.WaitMs = 20_000; // a pass that waited again would take this long
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 5; i++) Assert.Null(w.Look(1, "Page", Slow));
        Assert.True(clock.ElapsedMilliseconds < 10_000);
        Assert.Equal(1, _looks);
        answer.Set();
        Assert.True(done.Wait(TimeSpan.FromSeconds(30)));
        Assert.True(SpinWait.SpinUntil(() => w.Look(1, "Page", Slow) == "a.example", TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void ALateAnswerAboutAnotherTabIsNotThisTabsAddress()
    {
        var w = Watch();
        w.WaitMs = 0;
        using var answer = new ManualResetEventSlim();
        Assert.Null(w.Look(1, "Bank", () => { answer.Wait(TimeSpan.FromSeconds(30)); return new("bank.example", false); }));
        Assert.Null(w.Look(1, "News", () => new("news.example", false)));
        answer.Set();
        string? seen = null;
        Assert.True(SpinWait.SpinUntil(() => (seen = w.Look(1, "News", () => new("news.example", false))) is not null, TimeSpan.FromSeconds(30)));
        Assert.Equal("news.example", seen);
    }

    [Fact]
    public void ForgettingDropsTheAddressButNotTheRestBetweenLooks()
    {
        var w = Watch();
        _bar = new("a.example", false);
        Assert.Equal("a.example", Pass(w));
        w.Forget();
        _bar = null;
        Assert.Null(Pass(w));
        Passes(w, AddressWatch.QuickLooks - 1);
        _looks = 0;
        for (var i = 0; i < 5; i++) { w.Forget(); Pass(w); } // back and forth with another app
        Assert.Equal(0, _looks);
    }

    [Fact]
    public void AnAnswerThatComesAfterForgettingIsDropped()
    {
        var w = Watch();
        w.WaitMs = 0;
        using var answer = new ManualResetEventSlim();
        Assert.Null(w.Look(1, "Page", () => { answer.Wait(TimeSpan.FromSeconds(30)); return new("old.example", false); }));
        w.Forget();
        answer.Set();
        string? seen = null;
        Assert.True(SpinWait.SpinUntil(() => (seen = w.Look(1, "Page", () => new("new.example", false))) is not null, TimeSpan.FromSeconds(30)));
        Assert.Equal("new.example", seen);
    }

    [Fact]
    public void AReadThatFailsCountsAsNothingFound()
    {
        var w = Watch();
        for (var i = 0; i < 20; i++)
        {
            _now += 1500;
            Assert.Null(w.Look(1, "Gone", () => { _looks++; throw new InvalidOperationException(); }));
        }
        Assert.InRange(_looks, AddressWatch.QuickLooks, AddressWatch.QuickLooks + 2);
    }
}
