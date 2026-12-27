using System.Reflection;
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
        var entryName = root.GetProperty("entry").GetString();

        Assert.False(string.IsNullOrWhiteSpace(entryName));
        var modAssembly = Assembly.Load("BeterImprisoned");
        var entry = modAssembly.GetType(entryName!);

        Assert.NotNull(entry);
        Assert.True(typeof(IMod).IsAssignableFrom(entry));
        Assert.Equal("dylan.beter-imprisoned", root.GetProperty("id").GetString());
    }
}
