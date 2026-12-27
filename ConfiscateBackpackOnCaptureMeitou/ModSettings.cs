using Meitou.Modding;

namespace ConfiscateBackpackOnCaptureMeitou;

public sealed class ModSettings
{
    [Setting("What's new seen at", VisibleWhen = nameof(Hidden))]
    public string SeenVersion { get; set; } = "";

    public bool Hidden => false;

    [Setting("Confiscate in prison")] public bool ConfiscateInPrison { get; set; } = true;
    [Setting("Confiscate from enslaved characters")] public bool ConfiscateForSlaves { get; set; } = true;
    [Setting("Only player characters")] public bool OnlyPlayerCharacters { get; set; } = false;
    [Setting("Minimum item value to keep", Min = 0, Max = 1000000)] public int MinimumKeepValue { get; set; } = 1000;
    [Setting("Minimum item grade to keep", Min = 0, Max = 10)] public int MinimumKeepGrade { get; set; } = 0;
    [Setting("Transfer radius", Min = 0, Max = 10000)] public float TransferRadius { get; set; } = 1000f;
    [Setting("Wilderness slaves: give to owner")] public bool SlaverWildernessToOwner { get; set; } = true;
    [Setting("Town slaves: use local container")] public bool SlaverTownToContainer { get; set; } = true;
    [Setting("Fallback to owner")] public bool FallbackToOwner { get; set; } = true;
    [Setting("Give to guard if prison container is unavailable")] public bool GiveToGuardIfNoContainer { get; set; } = true;
    [Setting("Give backpack to captor first")] public bool GiveToCaptorFirst { get; set; } = true;
}
