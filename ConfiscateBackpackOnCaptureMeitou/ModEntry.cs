using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Population;
using System.Numerics;

namespace ConfiscateBackpackOnCaptureMeitou;

public sealed class ModEntry : IMod
{
    public const string Id = "confiscate.backpack.on.capture.meitou";
    public void Initialize(ModContext context)
    {
        context.Log("Confiscate Backpack on Capture initialized.");
        var settings = new ModSettings();
        context.AddSettings(settings);
        context.AddSystem("capture-backpack-transfer", build => new CaptureTransferSystem(context, build.Find<PopulationSystem>()!.Data, settings), SystemAnchor.End);
        context.AddSystem("post-capture-looting", build => new PostCaptureLootSystem(context, build.Find<PopulationSystem>()!.Data), SystemAnchor.End);
    }
}

internal sealed class CaptureTransferSystem : ITickSystem, IHeldStateObserver
{
    private readonly ModContext context;
    private readonly PopulationData population;
    private readonly ModSettings settings;
    private readonly List<CaptureRequest> pending = [];
    private readonly Dictionary<CharacterId, byte> lastSlaveState = [];
    private readonly Dictionary<CharacterId, CharacterId> lastSlaveOwner = [];
    private int slowWorldPasses;
    public CaptureTransferSystem(ModContext context, PopulationData population, ModSettings settings) { this.context=context; this.population=population; this.settings=settings; }

    public void HeldStateChanged(World world, in HeldStateChange change)
    {
        if (change.Before == HeldState.Imprisoned || change.After != HeldState.Imprisoned) return;
        pending.Add(new CaptureRequest(change.Character, CaptureKind.Prison, change.Fixture, change.By));
    }

    public void SlowWorld(World world)
    {
        var chars=world.Characters;
        for(var slot=0;slot<chars.HighWater;slot++)
        {
            if(!chars.Previous[slot].Alive) continue;
            var id=chars.IdOf(slot); var cold=chars.Cold(slot); if(cold is null) continue;
            var state=cold.SlaveState; var owner=cold.SlaveOwnerCharacter;
            if(!lastSlaveState.TryGetValue(id,out var old))
            {
                lastSlaveState[id]=state; lastSlaveOwner[id]=owner;
                if(cold.Faction==population.PlayerFaction && (state==1 || !owner.IsNone))
                    pending.Add(new CaptureRequest(id,CaptureKind.Slavery,null,owner.IsNone?FindCapturingCharacter(world,id):owner));
                continue;
            }
            lastSlaveOwner.TryGetValue(id,out var oldOwner);
            if((old!=1 && state==1)||(!owner.IsNone && owner!=oldOwner))
                pending.Add(new CaptureRequest(id,CaptureKind.Slavery,null,owner.IsNone?FindCapturingCharacter(world,id):owner));
            lastSlaveState[id]=state; lastSlaveOwner[id]=owner;
        }
        foreach(var stale in lastSlaveState.Keys.Where(id=>!chars.IsAlive(id)).ToArray()){lastSlaveState.Remove(stale);lastSlaveOwner.Remove(stale);}
        if(++slowWorldPasses%30==0)
            for(var slot=0;slot<chars.HighWater;slot++)
            {
                if(!chars.Previous[slot].Alive)continue;
                var cold=chars.Cold(slot);
                if(cold is not null && cold.Faction==population.PlayerFaction)
                    context.Log($"[CaptureDebug] Player poll: {cold.Name}, slaveState={cold.SlaveState}, owner={cold.SlaveOwnerCharacter}, inventory={cold.Inventory is not null}, backpack={cold.Inventory?.Backpack is not null}");
            }
    }

    public void Inputs(World world,IReadOnlyList<SimCommand> commands)
    {
        if(pending.Count==0)return;
        var requests=pending.GroupBy(x=>x.Character).Select(g=>g.OrderByDescending(x=>x.Kind==CaptureKind.Prison).ThenByDescending(x=>!x.FallbackCharacter.IsNone).First()).ToArray();
        pending.Clear();
        foreach(var request in requests)
        {
            if(!world.Characters.IsAlive(request.Character))continue;
            var captive=world.Characters.Cold(request.Character.Slot); if(captive is null)continue;
            if(request.Kind==CaptureKind.Prison && !settings.ConfiscateInPrison)continue;
            if(request.Kind==CaptureKind.Slavery && !settings.ConfiscateForSlaves)continue;
            if(settings.OnlyPlayerCharacters && captive.Faction!=population.PlayerFaction)continue;
            var inventory=captive.Inventory; if(inventory is null){context.Log($"No inventory on {captive.Name}");continue;}
            var pos=world.Characters.Previous[request.Character.Slot].Position;
            var destinations=FindDestinations(world,population,request,captive,pos,settings);
            foreach(var original in inventory.All().Where(IsConfiscatableInventoryItem).Distinct().ToArray())
            {
                var item=original; var backpack=IsBackpackItem(inventory,item); var limb=IsLimbItem(item);
                if(limb && !TryDetachLimb(world,request.Character,item,request.FallbackCharacter,out item)){context.LogError($"Could not detach prosthetic {original.Name}");continue;}
                if(IsPrisonerShackles(item))continue;
                var keep=GetItemValue(item)>=settings.MinimumKeepValue && GetItemGrade(item)>=settings.MinimumKeepGrade;
                var captor=keep?FindSameFactionCaptor(world,request.FallbackCharacter,captive.Faction,destinations):CharacterId.None;
                if(!captor.IsNone && TryTransferToCaptor(world,captor,item))continue;
                if(backpack && !TryDropBackpackContents(world,request.Character,item)){context.LogError("Could not drop backpack contents safely.");continue;}
                if(!TryDropItem(world,request.Character,item,pos))context.LogError($"Could not drop {item.Name}");
            }
        }
    }
    public void SlowWorldPost(World world) { }

    // Porting TODOs: implementation must use the exact operations supported by the pinned engine.
    private static CharacterId FindCapturingCharacter(World world,CharacterId captive)=>CharacterId.None;
    private static IReadOnlyList<CharacterId> FindDestinations(World world,PopulationData pop,CaptureRequest request,object captive,Vector3 position,ModSettings settings)=>Array.Empty<CharacterId>();
    private static bool IsConfiscatableInventoryItem(ItemInstance item)=>!IsPrisonerShackles(item);
    private static bool IsPrisonerShackles(ItemInstance item)=>item.Name.Contains("prisoner shackles",StringComparison.OrdinalIgnoreCase);
    private static bool IsBackpackItem(object inventory,ItemInstance item)=>false;
    private static bool IsLimbItem(ItemInstance item)=>item.Name.Contains("limb",StringComparison.OrdinalIgnoreCase)||item.Name.Contains("prosthetic",StringComparison.OrdinalIgnoreCase);
    private static bool TryDetachLimb(World world,CharacterId character,ItemInstance item,CharacterId captor,out ItemInstance detached){detached=item;return false;}
    private static int GetItemValue(ItemInstance item)=>0;
    private static int GetItemGrade(ItemInstance item)=>0;
    private static CharacterId FindSameFactionCaptor(World world,CharacterId preferred,object faction,IReadOnlyList<CharacterId> destinations)=>CharacterId.None;
    private static bool TryTransferToCaptor(World world,CharacterId captor,ItemInstance item)=>false;
    private static bool TryDropBackpackContents(World world,CharacterId character,ItemInstance backpack)=>false;
    private static bool TryDropItem(World world,CharacterId character,ItemInstance item,Vector3 position)=>false;
}
internal enum CaptureKind{Prison,Slavery}
internal readonly record struct CaptureRequest(CharacterId Character,CaptureKind Kind,object? Fixture,CharacterId FallbackCharacter);
