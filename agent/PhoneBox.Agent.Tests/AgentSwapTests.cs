using PhoneBox.Agent;
using Xunit;

/// <summary>An agent update puts every file in place or none: never a folder half new, half old.</summary>
public sealed class AgentSwapTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("agent-swap").FullName;
    private string Install => Path.Combine(_root, "install");
    private string Staging => Path.Combine(_root, "staging");

    public AgentSwapTests()
    {
        Write(Install, "PhoneBoxAgent.exe", "old exe");
        Write(Install, "a.dll", "old a");
        Write(Install, "b.dll", "old b");
        Write(Install, "keep.json", "user file");
        Stage();
    }

    private void Stage()
    {
        if (Directory.Exists(Staging)) Directory.Delete(Staging, true);
        Write(Staging, "PhoneBoxAgent.exe", "new exe");
        Write(Staging, "a.dll", "new a");
        Write(Staging, "b.dll", "new b");
        Write(Staging, "sub/c.dll", "new c");
    }

    private static void Write(string dir, string rel, string text)
    {
        var path = Path.Combine(dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private string Read(string rel) => File.ReadAllText(Path.Combine(Install, rel));

    [Fact]
    public void EveryFileIsSwappedAndTheOldOnesPutAside()
    {
        AgentSwap.Apply(Staging, Install);
        Assert.Equal("new exe", Read("PhoneBoxAgent.exe"));
        Assert.Equal("new c", Read("sub/c.dll"));
        Assert.Equal("old a", Read("a.dll.old"));
        Assert.Equal("user file", Read("keep.json"));
    }

    // The order is a.dll (moves 1 aside, 2 in), b.dll (3, 4), sub/c.dll (5 in, nothing to put aside), then the executable
    // last (6 aside, 7 in).
    private int _moves;
    private int _pauses;
    private readonly List<string> _moved = [];

    private Exception Swap(Func<int, string, string, bool> fails, Func<string, string, bool>? copyFails = null) =>
        Assert.Throws<IOException>(() => AgentSwap.Apply(Staging, Install, (from, to) =>
        {
            _moves++;
            _moved.Add(Path.GetFileName(from) + ">" + Path.GetFileName(to));
            if (fails(_moves, from, to)) throw new IOException(_moves == FailAt ? "in use" : "held by a scan");
            File.Move(from, to);
        }, _ => _pauses++, (from, to) =>
        {
            if (copyFails?.Invoke(from, to) == true) throw new IOException("held by a scan");
            File.Copy(from, to);
        }));

    private int FailAt { get; set; }
    private bool Fails(int move) => move == FailAt;
    private static bool Is(string path, string name) => Path.GetFileName(path) == name;

    [Fact]
    public void AFileThatCannotBeMovedInTheMiddleLeavesTheOldInstallWhole_AndTheExecutableUntouched()
    {
        FailAt = 3; // b.dll put aside: a scan holds it
        var ex = Swap((n, _, _) => Fails(n));
        Assert.Equal("in use", ex.Message);
        Assert.Equal("old exe", Read("PhoneBoxAgent.exe"));
        Assert.DoesNotContain(_moved, m => m.Contains("PhoneBoxAgent.exe")); // last in the order: never touched
        Assert.Equal("old a", Read("a.dll"));
        Assert.Equal("old b", Read("b.dll"));
        Assert.False(File.Exists(Path.Combine(Install, "sub", "c.dll")));
        Assert.Empty(Directory.EnumerateFiles(Install, "*.old", SearchOption.AllDirectories));
    }

    [Fact]
    public void AMoveBackThatFailsTwiceThenWorksPutsTheOldOneBack()
    {
        FailAt = 5; // c.dll in
        var refused = 0;
        var ex = Swap((n, from, to) => Fails(n) || (Is(from, "a.dll.old") && Is(to, "a.dll") && ++refused <= 2));
        Assert.Equal("in use", ex.Message); // whole again: nothing to report
        Assert.Equal("old a", Read("a.dll"));
        Assert.Equal(2, _pauses);
    }

    [Fact]
    public void AnExecutableWhoseOldCopyNeverMovesBackIsStillThere_ACopyOfIt()
    {
        FailAt = 7; // the executable in
        var ex = Swap((n, from, to) => Fails(n) || (Is(from, "PhoneBoxAgent.exe.old") && Is(to, "PhoneBoxAgent.exe")));
        Assert.Equal("in use", ex.Message);
        Assert.Equal("old exe", Read("PhoneBoxAgent.exe")); // never missing
        Assert.Equal("old a", Read("a.dll"));
        Assert.False(File.Exists(Path.Combine(Install, "sub", "c.dll")));
        Assert.Equal(AgentSwap.Tries - 1, _pauses);
    }

    [Fact]
    public void AnOldFileThatCannotComeBackLeavesTheNewOneInPlace_NeverAMissingFile()
    {
        FailAt = 5;
        var ex = Swap((n, from, to) => Fails(n) || (Is(from, "a.dll.old") && Is(to, "a.dll")), copyFails: (from, _) => Is(from, "a.dll.old"));
        Assert.StartsWith("in use; could not put back: a.dll", ex.Message);
        Assert.Equal("new a", Read("a.dll")); // the new one went back
        Assert.Equal("old a", Read("a.dll.old"));
        Assert.Equal("old b", Read("b.dll")); // the rest is put back
        Assert.Equal("old exe", Read("PhoneBoxAgent.exe"));
    }

    [Fact]
    public void WhenNeitherCopyCanGoBackTheMessageNamesTheMissingFileAndItsCopies()
    {
        FailAt = 5;
        var ex = Swap((n, _, to) => Fails(n) || (n > FailAt && Is(to, "a.dll")), copyFails: (_, _) => true);
        Assert.Contains("could not put back: a.dll (missing; copies in a.dll.old and a.dll.new.old)", ex.Message);
        Assert.Equal("old a", Read("a.dll.old"));
        Assert.Equal("new a", Read("a.dll.new.old"));
    }

    [Fact]
    public void ACopyCutShortNeverTakesThePlaceOfTheParkedNewOne()
    {
        FailAt = 5;
        // the old a.dll cannot be moved back, and the copy of it stops halfway (a full disk): the new one goes back whole
        var ex = Swap((n, from, to) => Fails(n) || (Is(from, "a.dll.old") && Is(to, "a.dll")), copyFails: (from, to) =>
        {
            if (!Is(from, "a.dll.old")) return false;
            File.WriteAllText(to, "ol"); // what a copy cut short leaves
            return true;
        });
        Assert.StartsWith("in use; could not put back: a.dll", ex.Message);
        Assert.Equal("new a", Read("a.dll"));
        Assert.Empty(Directory.EnumerateFiles(Install, "a.dll.copy*")); // the part copy is removed
    }

    [Fact]
    public void ARollbackThatFindsNoFreeNameForOneFileStillPutsTheOthersBack()
    {
        FailAt = 5;
        // every parking name for b.dll is taken and held
        var held = new List<FileStream>();
        try
        {
            for (var n = 0; n < 100; n++)
            {
                var name = Path.Combine(Install, n == 0 ? "b.dll.new.old" : $"b.dll.new.{n}.old");
                File.WriteAllText(name, "x");
                if (OperatingSystem.IsWindows()) held.Add(File.Open(name, FileMode.Open, FileAccess.Read, FileShare.Read));
            }
            if (!OperatingSystem.IsWindows()) return; // an open file can be deleted elsewhere: every name is free there
            var ex = Swap((n, _, _) => Fails(n));
            Assert.StartsWith("in use; could not put back: b.dll", ex.Message);
            Assert.Equal("old a", Read("a.dll")); // the one before it is still put back
        }
        finally { held.ForEach(h => h.Dispose()); }
    }

    [Fact]
    public void AMoveInCutShortLeavesNoPartFileInThePlaceOfTheOldOne()
    {
        // b.dll in (move 4) fails halfway, as a move across volumes can: part of it is already there
        var moves = 0;
        var ex = Assert.Throws<IOException>(() => AgentSwap.Apply(Staging, Install, (from, to) =>
        {
            if (++moves == 4) { File.WriteAllText(to, "ne"); throw new IOException("disk full"); }
            File.Move(from, to);
        }));
        Assert.Equal("disk full", ex.Message); // whole again
        Assert.Equal("old b", Read("b.dll"));
        Assert.Equal("old a", Read("a.dll"));
    }

    [Fact]
    public void ANewFileThatCannotBeMovedAwayKeepsTheOldOneAsideAndSaysSo()
    {
        FailAt = 5;
        var ex = Swap((n, from, to) => Fails(n) || (Is(from, "a.dll") && to.EndsWith(".new.old")));
        Assert.StartsWith("in use; could not put back: a.dll", ex.Message);
        Assert.Equal("new a", Read("a.dll"));
        Assert.Equal("old a", Read("a.dll.old")); // kept, not lost
        Assert.Equal("old b", Read("b.dll"));
    }

    [Fact]
    public void ASecondTryAfterAFailedOneWorks_EvenWithTheFirstTrysRunningImageStillAside()
    {
        // the first try put the running exe aside and then failed: on Windows that .old is the running image, in use
        File.Move(Path.Combine(Install, "PhoneBoxAgent.exe"), Path.Combine(Install, "PhoneBoxAgent.exe.old"));
        File.WriteAllText(Path.Combine(Install, "PhoneBoxAgent.exe"), "old exe, put back");
        using (File.Open(Path.Combine(Install, "PhoneBoxAgent.exe.old"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            AgentSwap.Apply(Staging, Install);
        }
        Assert.Equal("new exe", Read("PhoneBoxAgent.exe"));
        Assert.Equal("new b", Read("b.dll"));
        // on Windows the one in use stayed, and the new one aside took the next free name; both end in .old
        Assert.All(Directory.EnumerateFiles(Install, "PhoneBoxAgent.exe*old"), f => Assert.EndsWith(".old", f));
        Assert.Contains(Directory.EnumerateFiles(Install, "PhoneBoxAgent.exe*old"), f => File.ReadAllText(f) == "old exe, put back");
    }

    [Fact]
    public void AFreeNameAsideIsFoundPastOnesInUse()
    {
        var dst = Path.Combine(Install, "a.dll");
        Assert.Equal(dst + ".old", AgentSwap.FreeAsideName(dst));
        File.WriteAllText(dst + ".old", "x");
        using (File.Open(dst + ".old", FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var name = AgentSwap.FreeAsideName(dst);
            if (OperatingSystem.IsWindows()) Assert.Equal(dst + ".1.old", name); // an open file can't be deleted there
            else Assert.Equal(dst + ".old", name);
        }
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }
}
