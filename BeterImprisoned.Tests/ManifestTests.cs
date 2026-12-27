using System.Text.Json;
using Meitou.Modding;

namespace BeterImprisoned.Tests;

public sealed class ManifestTests
{
    [Fact]
    public void Manifest_names_the_entry_and_its_id()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "meitou.json")));
        var root = manifest.RootElement;
        var entry = typeof(BeterImprisonedEntry).Assembly.GetType(root.GetProperty("entry").GetString()!);

        Assert.NotNull(entry);
        Assert.True(typeof(IMod).IsAssignableFrom(entry));
        Assert.Equal(BeterImprisonedEntry.Id, root.GetProperty("id").GetString());
    }
}
