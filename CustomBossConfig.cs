using System.Collections.Generic;

namespace BossNotifier
{
    public class CustomBossConfig
    {
        public List<CustomBossGroup> customBossGroups { get; set; }
    }

    public class CustomBossGroup
    {
        public string groupName { get; set; }
        public string pluginGUID { get; set; }
        public bool isPlural { get; set; } = true;
        public List<CustomBossMember> members { get; set; }
    }

    public class CustomBossMember
    {
        public int id { get; set; }
        public string displayName { get; set; }
    }

    /// <summary>
    /// Every text the player sees. Loaded from lang.json next to the DLL, so users can
    /// translate the mod without rebuilding it. Missing keys keep these English defaults.
    /// Placeholders: {name}, {verb}, {location}, {state}.
    /// </summary>
    public class LangStrings
    {
        public string noBosses { get; set; } = "No Bosses Located";
        public string expected { get; set; } = "{name} might be in this raid.";
        public string expectedNear { get; set; } = "{name} might be in this raid, near {location}.";
        public string located { get; set; } = "{name} {verb} been located.";
        public string locatedNear { get; set; } = "{name} {verb} been located near {location}.";
        public string eliminated { get; set; } = "{name} {verb} been eliminated. ☠";
        public string detected { get; set; } = "{name} {verb} been detected in your vicinity.";
        public string verbSingular { get; set; } = "has";
        public string verbPlural { get; set; } = "have";
        public string markersToggled { get; set; } = "Boss Markers: {state}";
        public string on { get; set; } = "ON";
        public string off { get; set; } = "OFF";
        public string guard { get; set; } = "Guard";
    }
}
