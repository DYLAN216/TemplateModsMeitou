using Meitou.Modding;
namespace ConfiscateBackpackOnCaptureMeitou;
public sealed class ModSettings
{
    [Setting("Confiscate in prison")] public bool ConfiscateInPrison {get;set;}=true;
    [Setting("Confiscate from enslaved characters")] public bool ConfiscateForSlaves {get;set;}=true;
    [Setting("Only player characters")] public bool OnlyPlayerCharacters {get;set;}=true;
    [Setting("Minimum item value to keep")] public int MinimumKeepValue {get;set;}=1000;
    [Setting("Minimum item grade to keep")] public int MinimumKeepGrade {get;set;}=0;
    [Setting("Transfer radius")] public float TransferRadius {get;set;}=1000f;
}