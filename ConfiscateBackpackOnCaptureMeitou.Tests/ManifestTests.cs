using System.Text.Json;
using Meitou.Modding;
namespace ConfiscateBackpackOnCaptureMeitou.Tests;
public sealed class ManifestTests
{
 [Fact] public void Manifest_declares_entry_and_id()
 {
  using var manifest=JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"meitou.json")));
  var root=manifest.RootElement; var entry=typeof(ModEntry).Assembly.GetType(root.GetProperty("entry").GetString()!);
  Assert.NotNull(entry); Assert.True(typeof(IMod).IsAssignableFrom(entry)); Assert.Equal(ModEntry.Id,root.GetProperty("id").GetString());
 }
}