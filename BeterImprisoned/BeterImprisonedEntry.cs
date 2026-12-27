using Meitou.Modding;
using Meitou.Simulation;

namespace BeterImprisoned;

/// <summary>
/// Registers the backpack routing system after the engine's AI systems, so it can read every caging recorded during the current tick.
/// </summary>
public sealed class BeterImprisonedEntry : IMod
{
    /// <summary>
    /// The manifest id registered by this mod.
    /// </summary>
    public const string Id = "dylan.beter-imprisoned";

    public void Initialize(ModContext context)
    {
        context.Log("[BeterImprisoned][Initialize] Registering backpack-routing system.");

        context.AddSystem(
            "backpack-routing",
            _ =>
            {
                context.Log("[BeterImprisoned][SystemCreated] BackpackRoutingSystem instance created.");
                return new BackpackRoutingSystem(context.Log);
            },
            SystemAnchor.AfterPart(StandardParts.Ai));

        context.Log("[BeterImprisoned][Initialize] System registration completed.");
        context.Log("loaded");
    }
}
