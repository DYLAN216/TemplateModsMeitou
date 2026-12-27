using GutenStructure.WhatsNew;
using Meitou.Modding;

namespace ExampleMod;

public sealed class ExampleModEntry : IMod
{
    public const string Id = "example.mod";

    public void Initialize(ModContext context)
    {
        WhatsNewWindow.Add(context, context.AddSettings(new ExampleModSettings()));
        context.Log("loaded");
    }
}
