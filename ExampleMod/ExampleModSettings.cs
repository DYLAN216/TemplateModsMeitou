using Meitou.Modding;

namespace ExampleMod;

public sealed class ExampleModSettings
{
    [Setting("What's new seen at", VisibleWhen = nameof(HideSeenVersion))]
    public string SeenVersion { get; set; } = "";

    public bool HideSeenVersion => false;
}
