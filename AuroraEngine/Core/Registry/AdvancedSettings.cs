using ArctisAurora.EngineWork;

namespace ArctisAurora.Core.Registry
{
    [A_XSDType("UltraAdvanced", "Settings")]
    public class UltraAdvancedSetting : Setting
    {
        [A_XSDElementProperty("On", "Settings", "Shows the settings meant for developing the app. Starts on in a Debug build.")]
        public bool on { get; set; } = Engine.isDebug;
    }

    [A_XSDType("Advanced", "Settings", AllowedChildren = typeof(Setting))]
    public class AdvancedSettings : SettingCategory
    {
        public readonly UltraAdvancedSetting ultra = new UltraAdvancedSetting();
    }
}
