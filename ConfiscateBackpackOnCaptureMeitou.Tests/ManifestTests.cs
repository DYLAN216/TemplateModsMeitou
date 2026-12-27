using System.Text.Json;
using Meitou.Modding;

namespace ConfiscateBackpackOnCaptureMeitou.Tests;

public sealed class ManifestTests
{
    [Fact]
    public void Manifest_declares_a_loadable_mod_entry()
    {
        var manifestPath = Path.Combine(AppContext.BaseDirectory, "meitou.json");
        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var root = manifest.RootElement;

        Assert.Equal("confiscate.backpack.on.capture.meitou", root.GetProperty("id").GetString());
        var entryName = root.GetProperty("entry").GetString();
        Assert.False(string.IsNullOrWhiteSpace(entryName));

        var entry = typeof(ModEntry).Assembly.GetType(entryName!);
        Assert.NotNull(entry);
        Assert.True(typeof(IMod).IsAssignableFrom(entry));
    }
}