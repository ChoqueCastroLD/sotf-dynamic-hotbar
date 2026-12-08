using SonsSdk;

namespace DynamicHotbar;

public class DynamicHotbarMod : SonsMod
{
    protected override void OnSdkInitialized() => Hotbar.Boot();
}
