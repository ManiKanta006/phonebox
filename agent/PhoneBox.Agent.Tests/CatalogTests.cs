using System.Text.Json;
using PhoneBox.Agent;
using Xunit;

/// <summary>The widget catalog put together from widgets.json and the widget folders' widget.json (#2261).</summary>
public class CatalogTests
{
    private static List<JsonElement> Entries(string json) => [.. JsonDocument.Parse(json).RootElement.EnumerateArray()];
    private static string? Type(JsonElement entry) => entry.GetProperty("type").GetString();

    [Fact]
    public void AFoldersEntriesTakeTheirPlacesInTheIndexAsWritten()
    {
        // one folder holds a family: its entries need not be next to each other, nor in the folder's order
        const string index = """
            [
              {"type": "a", "name": "\ud83d\uddb1 A"},
              {"type": "two", "folder": "family"},
              {"type": "b", "name": "é"},
              {"type": "one", "folder": "family"}
            ]
            """;
        const string family = """[ {"type": "one", "w": 1}, {"type": "two",  "w": 2} ]""";
        var json = Catalog.Assemble(index, folder => folder == "family" ? family : throw new InvalidOperationException(folder));
        Assert.Equal("[\n  {\"type\": \"a\", \"name\": \"\\ud83d\\uddb1 A\"},\n  {\"type\": \"two\",  \"w\": 2},\n"
            + "  {\"type\": \"b\", \"name\": \"é\"},\n  {\"type\": \"one\", \"w\": 1}\n]\n", json);
    }

    [Fact]
    public void AnEntryItsFolderDoesNotHaveIsAnError() =>
        Assert.Throws<InvalidOperationException>(() =>
            Catalog.Assemble("""[{"type": "a", "folder": "f"}]""", _ => """[{"type": "b"}]"""));

    [Fact]
    public void TheShippedCatalogHasNumpadWholeAndInItsPlace()
    {
        var entries = Entries(Catalog.WidgetsJson);
        Assert.DoesNotContain(entries, e => e.TryGetProperty("folder", out _));
        Assert.All(entries, e => Assert.True(e.TryGetProperty("name", out _) && e.TryGetProperty("w", out _), Type(e)));
        var at = entries.FindIndex(e => Type(e) == "numpad");
        Assert.Equal(["trackpad", "numpad", "docker"], entries.GetRange(at - 1, 3).Select(Type));
        Assert.Equal("Numpad", entries[at].GetProperty("name").GetString());
        Assert.Equal("control", entries[at].GetProperty("options")[0].GetProperty("key").GetString());
        Assert.Equal((2, 3), Catalog.MinSize("numpad"));
    }

    [Fact]
    public void AiQuotasCanShrinkToTwoByTwoAndCodexBarKeepsItsMinimum()
    {
        Assert.Equal((2, 2), Catalog.MinSize("quotas"));
        Assert.Equal((4, 3), Catalog.MinSize("codexbar"));
    }

    [Theory]
    [InlineData("www/widgets/numpad/widget.js")]
    [InlineData("www/widgets/numpad/widget.css")]
    [InlineData("www/widgets/basic.js")]
    public void ThePanelsWidgetFilesAreEmbeddedUnderTheirPaths(string name)
    {
        using var file = AppPaths.Resource(name);
        Assert.NotNull(file);
    }
}
