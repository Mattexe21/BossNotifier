using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using BepInEx.Unity.IL2CPP.Configuration;
using Comfort.Common;
using EFT;
using EFT.Communications;
using HarmonyLib;
using Il2CppInterop.Runtime.Attributes;
using SPTushonka.Reflection.Patching;
using SPTushonka.Reflection.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using UnityEngine;
using UnityEngine.Rendering;

#pragma warning disable IDE0051 // Remove unused private members

namespace BossNotifier
{
    // SPT 5.0 port (EFT 1.3.5 / IL2CPP / BepInEx 6). Changes vs 1.2.1:
    //  - BasePlugin/Load, IntPtr constructors on MonoBehaviours, System.Text.Json
    //  - markers keyed by ProfileId (interop wrappers are not stable dictionary keys)
    //  - FIX cultists "eliminated" too early: every sectant role now counts toward the group
    //  - new 1.3.5 bosses (Wedge, Scourge, Killa/Tagilla agro variants)
    //  - new options: hide marker within distance, guard markers, BTR, detection range,
    //    name drawn above the symbol, translatable texts (lang.json)
    [BepInPlugin("Mattexe.BossNotifier", "BossNotifier", "2.1.0")]
    [BepInDependency("com.sptushonka.core")]
    [BepInDependency("com.fika.core", BepInDependency.DependencyFlags.SoftDependency)]
    public class BossNotifierPlugin : BasePlugin
    {
        public const string GuardsGroup = "__guards";

        public static PropertyInfo FikaClientTypeProperty;

        // Configuration entries - General
        public static ConfigEntry<KeyboardShortcut> showBossesKeyCode;
        public static ConfigEntry<bool> showNotificationsOnRaidStart;
        public static ConfigEntry<int> detectionRange;
        public static ConfigEntry<bool> trackBtr;

        // Configuration entries - Intel Center
        public static ConfigEntry<int> intelCenterUnlockLevel;
        public static ConfigEntry<int> intelCenterLocationUnlockLevel;
        public static ConfigEntry<int> intelCenterDetectedUnlockLevel;

        // Configuration entries - Markers
        public static ConfigEntry<bool> enableMarkers;
        public static ConfigEntry<KeyboardShortcut> toggleMarkersKey;
        public static ConfigEntry<bool> showThroughWalls;
        public static ConfigEntry<string> markerCharacter;
        public static ConfigEntry<bool> showBossName;
        public static ConfigEntry<bool> showDistance;
        public static ConfigEntry<int> fontSize;
        public static ConfigEntry<int> visibilityDistance;
        public static ConfigEntry<int> hideWithinDistance;
        public static ConfigEntry<Color> markerColor;
        public static ConfigEntry<bool> showGuardMarkers;
        public static ConfigEntry<Color> guardMarkerColor;

        private static ManualLogSource logger;
        public static LangStrings Lang = new LangStrings();

        public static event Action OnPluginAwake;
        public static event Action OnRaidStarted;
        public static event Action<string> OnBossDied;
        public static event Action OnRaidEnded;

        public static void InvokeOnRaidStarted() => OnRaidStarted?.Invoke();
        public static void InvokeOnBossDied(string bossName) => OnBossDied?.Invoke(bossName);
        public static void InvokeOnRaidEnded() => OnRaidEnded?.Invoke();

        public static void LogAt(LogLevel level, string msg)
        {
            logger?.Log(level, msg);
        }

        // Boss types -> names (group name used in notifications)
        public static readonly Dictionary<WildSpawnType, string> bossNames = new Dictionary<WildSpawnType, string>() {
            { WildSpawnType.bossBully, "Reshala" },
            { WildSpawnType.bossKnight, "Knight" },
            { WildSpawnType.followerBigPipe, "Big Pipe" },
            { WildSpawnType.followerBirdEye, "Birdeye" },
            // FIX: only the priest used to be tracked, so killing him reported the whole group as
            // eliminated while warriors were still alive. Every sectant role now counts.
            { WildSpawnType.sectantPriest, "Cultists" },
            { WildSpawnType.sectantWarrior, "Cultists" },
            { WildSpawnType.sectantPredvestnik, "Cultists" },
            { WildSpawnType.sectantPrizrak, "Cultists" },
            { WildSpawnType.sectantOni, "Cultists" },
            { WildSpawnType.bossTagilla, "Tagilla" },
            { WildSpawnType.bossTagillaAgro, "Tagilla" },
            { WildSpawnType.bossKilla, "Killa" },
            { WildSpawnType.bossKillaAgro, "Killa" },
            { WildSpawnType.bossZryachiy, "Zryachiy" },
            { WildSpawnType.bossGluhar, "Glukhar" },
            { WildSpawnType.bossSanitar, "Sanitar" },
            { WildSpawnType.bossKojaniy, "Shturman" },
            { WildSpawnType.bossBoar, "Kaban" },
            { WildSpawnType.gifter, "Santa Claus" },
            { WildSpawnType.arenaFighterEvent, "Blood Hounds" },
            { WildSpawnType.crazyAssaultEvent, "Crazy Scavs" },
            { WildSpawnType.exUsec, "Rogues" },
            { WildSpawnType.bossKolontay, "Kollontay" },
            { WildSpawnType.bossPartisan, "Partisan" },
            // New in EFT 1.3.5
            { WildSpawnType.bossWedge, "Wedge" },
            { WildSpawnType.bossWedgeLab, "Wedge" },
            { WildSpawnType.bossScourgeEventLab, "Scourge" },
            { WildSpawnType.followerScourgeEventLab, "Scourge" },
            { (WildSpawnType)4206927, "Punisher" },
            { (WildSpawnType)199, "Legion" },
        };

        // Custom boss configuration
        public static CustomBossConfig customBossConfig;
        public static Dictionary<int, string> customBossLookup = new Dictionary<int, string>();       // ID -> groupName
        public static Dictionary<int, string> customBossDisplayNames = new Dictionary<int, string>(); // ID -> displayName
        public static HashSet<string> customBossGroups = new HashSet<string>();

        public static Dictionary<string, ConfigEntry<string>> customGroupMarkerCharacters = new Dictionary<string, ConfigEntry<string>>();
        public static Dictionary<string, ConfigEntry<Color>> customGroupMarkerColors = new Dictionary<string, ConfigEntry<Color>>();
        public static HashSet<string> loadedCustomMods = new HashSet<string>();

        // Per-group counters for the "all members eliminated" check. Reset between raids.
        public static Dictionary<string, int> groupSeenCount = new Dictionary<string, int>();
        public static Dictionary<string, int> groupDeadCount = new Dictionary<string, int>();

        public static bool IsGroupFullyEliminated(string groupName)
        {
            if (!groupSeenCount.TryGetValue(groupName, out int seen) || seen == 0) return false;
            groupDeadCount.TryGetValue(groupName, out int dead);
            return dead >= seen;
        }

        public static HashSet<string> pluralBosses = new HashSet<string>() {
            "Goons",
            "Cultists",
            "Blood Hounds",
            "Crazy Scavs",
            "Rogues",
            "Scourge",
        };

        public static readonly HashSet<string> goonMembers = new HashSet<string>() {
            "Knight",
            "Big Pipe",
            "Birdeye",
        };

        public static readonly Dictionary<string, string> zoneNames = new Dictionary<string, string>() {
            // === CUSTOMS ===
            {"ZoneBrige", "Bridge" },
            {"ZoneCrossRoad", "Crossroads" },
            {"ZoneDormitory", "Dormitory" },
            {"ZoneGasStation", "Gas Station" },
            {"ZoneFactoryCenter", "Factory Center" },
            {"ZoneFactorySide", "Factory Side" },
            {"ZoneOldAZS", "Old Gas Station" },
            {"ZoneBlockPost", "Checkpoint" },
            {"ZoneTankSquare", "Old Construction" },
            {"ZoneWade", "RUAF Roadblock" },
            {"ZoneCustoms", "Customs" },
            {"ZoneScavBase", "Scav Base" },

            // === FACTORY ===
            {"BotZone", "" },

            // === INTERCHANGE ===
            {"ZoneCenterBot", "Center Floor 2" },
            {"ZoneCenter", "Center Floor 1" },
            {"ZoneOLI", "OLI" },
            {"ZoneIDEA", "IDEA" },
            {"ZoneGoshan", "Goshan" },
            {"ZoneIDEAPark", "IDEA Parking" },
            {"ZoneOLIPark", "OLI Parking" },
            {"ZoneTrucks", "Trucks" },
            {"ZoneRoad", "Road" },
            {"ZonePowerStation", "Power Station" },

            // === LABS ===
            {"BotZoneFloor1", "Floor 1" },
            {"BotZoneFloor2", "Floor 2" },
            {"BotZoneBasement", "Basement" },
            {"BotZoneGate1", "Gate 1" },
            {"BotZoneGate2", "Gate 2" },

            // === LIGHTHOUSE ===
            {"Zone_Containers", "Containers" },
            {"Zone_Rocks", "Rocks" },
            {"Zone_Chalet", "Chalet" },
            {"Zone_Village", "Village" },
            {"Zone_Bridge", "Bridge" },
            {"Zone_OldHouse", "Old House" },
            {"Zone_LongRoad", "Long Road" },
            {"Zone_RoofBeach", "Roof Beach" },
            {"Zone_DestroyedHouse", "Destroyed House" },
            {"Zone_RoofContainers", "Roof Containers" },
            {"Zone_Blockpost", "Checkpoint" },
            {"Zone_RoofRocks", "Roof Rocks" },
            {"Zone_TreatmentRocks", "Treatment Rocks" },
            {"Zone_TreatmentContainers", "Treatment Containers" },
            {"Zone_TreatmentBeach", "Treatment Beach" },
            {"Zone_Hellicopter", "Helicopter" },
            {"Zone_SniperPeak", "Sniper Peak" },
            {"Zone_Island", "Island" },

            // === RESERVE ===
            {"ZoneRailStrorage", "Rail Storage" },
            {"ZonePTOR1", "Black Pawn" },
            {"ZonePTOR2", "White Knight" },
            {"ZoneBarrack", "Barracks" },
            {"ZoneBunkerStorage", "Bunker Storage" },
            {"ZoneSubStorage", "Sub Storage" },
            {"ZoneSubCommand", "Sub Command" },

            // === GROUND ZERO ===
            {"ZoneSandbox", "" },

            // === SHORELINE ===
            {"ZoneGreenHouses", "Green Houses" },
            {"ZoneIsland", "Island" },
            {"ZoneForestGasStation", "Forest Gas Station" },
            {"ZoneBunker", "Bunker" },
            {"ZoneBusStation", "Bus Station" },
            {"ZonePort", "Pier" },
            {"ZoneForestTruck", "Forest Truck" },
            {"ZoneForestSpawn", "Forest" },
            {"ZoneSanatorium1", "Sanatorium West" },
            {"ZoneSanatorium2", "Sanatorium East" },
            {"ZoneStartVillage", "Village" },
            {"ZoneMeteoStation", "Weather Station" },
            {"ZoneRailWays", "Railways" },
            {"ZoneSmuglers", "Smugglers" },
            {"ZonePassClose", "Pass" },
            {"ZoneTunnel", "Tunnel" },

            // === STREETS ===
            {"ZoneSW01", "SW01" },
            {"ZoneConstruction", "Construction" },
            {"ZoneCarShowroom", "Car Showroom" },
            {"ZoneCinema", "Cinema" },
            {"ZoneFactory", "Factory" },
            {"ZoneHotel_1", "Hotel 1" },
            {"ZoneHotel_2", "Hotel 2" },
            {"ZoneConcordia_1", "Concordia" },
            {"ZoneConcordiaParking", "Concordia Parking" },
            {"ZoneColumn", "Column" },
            {"ZoneSW00", "SW00" },
            {"ZoneStilo", "Stilo" },
            {"ZoneCard1", "Cardinal" },
            {"ZoneMvd", "MVD" },
            {"ZoneClimova", "Klimova" },

            // === WOODS ===
            {"ZoneWoodCutter", "Wood Cutter" },
            {"ZoneHouse", "House" },
            {"ZoneBigRocks", "Big Rocks" },
            {"ZoneHighRocks", "High Rocks" },
            {"ZoneMiniHouse", "Mini House" },
            {"ZoneRedHouse", "Red House" },
            {"ZoneScavBase2", "Scav Base" },
            {"ZoneClearVill", "Village" },
            {"ZoneBrokenVill", "Broken Village" },
            {"ZoneUsecBase", "USEC Base" },
            {"ZoneStoneBunker", "Stone Bunker" },
            {"ZoneDepo", "Depot" },
        };

        public static string PluginFolder;

        public override void Load()
        {
            logger = Log;
            PluginFolder = ResolvePluginFolder();

            // Fika soft dependency: unchanged from 1.2.1 (not tested on SPT 5.0).
            Type FikaUtilExternalType = Type.GetType("Fika.Core.Main.Utils.FikaBackendUtils, Fika.Core", false);
            if (FikaUtilExternalType != null)
            {
                FikaClientTypeProperty = AccessTools.Property(FikaUtilExternalType, "ClientType");
            }

            // General
            showBossesKeyCode = Config.Bind("1. General", "Keyboard Shortcut", new KeyboardShortcut(KeyCode.O),
                "Key to show boss notifications. Set it to None to disable the hotkey.");
            showNotificationsOnRaidStart = Config.Bind("1. General", "Show Bosses on Raid Start", true, "Show boss notifications on raid start.");
            detectionRange = Config.Bind("1. General", "Detection Range", 0,
                new ConfigDescription("Send the 'detected in your vicinity' notification only once a boss is within this many meters of you. 0 = as soon as it spawns, anywhere on the map.",
                new AcceptableValueRange<int>(0, 500)));
            trackBtr = Config.Bind("1. General", "Track BTR", false, "Also report the BTR (located/eliminated) and give it a marker.");

            // Intel Center
            intelCenterUnlockLevel = Config.Bind("2. Intel Center Unlocks (4 means Disabled)", "1. Intel Center Level Requirement", 0,
                new ConfigDescription("Level to unlock plain notifications at.",
                new AcceptableValueRange<int>(0, 4)));
            intelCenterLocationUnlockLevel = Config.Bind("2. Intel Center Unlocks (4 means Disabled)", "2. Intel Center Location Level Requirement", 0,
                new ConfigDescription("Unlocks showing boss spawn location in notification.",
                new AcceptableValueRange<int>(0, 4)));
            intelCenterDetectedUnlockLevel = Config.Bind("2. Intel Center Unlocks (4 means Disabled)", "3. Intel Center Detection Requirement", 0,
                new ConfigDescription("Unlocks showing boss detected notification. (When you get near a boss)",
                new AcceptableValueRange<int>(0, 4)));

            // Markers
            enableMarkers = Config.Bind("3. Boss Markers", "1. Enable Markers", true, "Show 3D markers above boss heads.");
            toggleMarkersKey = Config.Bind("3. Boss Markers", "2. Toggle Markers Key", new KeyboardShortcut(KeyCode.P),
                "Key to toggle marker visibility. Set it to None to disable the hotkey.");
            showThroughWalls = Config.Bind("3. Boss Markers", "3. Show Through Walls", true, "If enabled, markers are visible through walls. If disabled, markers only show when you have line of sight to the boss.");
            markerCharacter = Config.Bind("3. Boss Markers", "4. Marker Character", "▼",
                new ConfigDescription("Character to display as marker.",
                new AcceptableValueList<string>("▼", "▽", "↓", "●", "◆", "★", "☠", "◉", "▲")));
            showBossName = Config.Bind("3. Boss Markers", "5. Show Boss Name", true, "Show boss name on marker.");
            showDistance = Config.Bind("3. Boss Markers", "6. Show Distance", true, "Show distance to boss on marker.");
            fontSize = Config.Bind("3. Boss Markers", "7. Marker Size", 64,
                new ConfigDescription("Font size of the marker.",
                new AcceptableValueRange<int>(32, 128)));
            visibilityDistance = Config.Bind("3. Boss Markers", "10. Visibility Distance", 200,
                new ConfigDescription("Maximum distance (meters) to show markers.",
                new AcceptableValueRange<int>(50, 500)));
            markerColor = Config.Bind("3. Boss Markers", "11. Marker Color", new Color(1f, 0f, 0f, 1f), "Color of boss markers (red by default).");
            hideWithinDistance = Config.Bind("3. Boss Markers", "12. Hide Within Distance", 0,
                new ConfigDescription("Hide a marker once its boss is closer than this many meters, so you know roughly where bosses are without seeing every move up close. 0 = never hide.",
                new AcceptableValueRange<int>(0, 150)));
            showGuardMarkers = Config.Bind("3. Boss Markers", "13. Show Guard Markers", false, "Also put a marker on boss guards (followers). Guards never appear in notifications.");
            guardMarkerColor = Config.Bind("3. Boss Markers", "14. Guard Marker Color", new Color(1f, 0.55f, 0f, 1f), "Color of guard markers.");

            LoadLang();
            LoadCustomBossConfig();

            new BossLocationSpawnPatch().Enable();
            new NewGamePatch().Enable();
            new BotBossPatch().Enable();

            // Only adds locations to custom groups: if it can't be applied the rest must still work.
            try { new CustomBossZonePatch().Enable(); }
            catch (Exception ex) { Log.LogError($"Custom boss locations disabled: {ex.Message}"); }

            Config.SettingChanged += Config_SettingChanged;

            Log.LogInfo("Plugin BossNotifier v2.1.0 is loaded!");
            OnPluginAwake?.Invoke();
        }

        private static string ResolvePluginFolder()
        {
            string location = Assembly.GetExecutingAssembly().Location;
            if (!string.IsNullOrEmpty(location)) return Path.GetDirectoryName(location);
            return Path.Combine(BepInEx.Paths.PluginPath, "BossNotifier");
        }

        private void Config_SettingChanged(object sender, SettingChangedEventArgs e)
        {
            if (BossNotifierMono.Instance != null) BossNotifierMono.Instance.GenerateBossNotifications();
        }

        // Group name for notifications; null when the role is not tracked.
        public static string GetBossName(WildSpawnType type)
        {
            if (type == WildSpawnType.shooterBTR) return trackBtr.Value ? "BTR" : null;
            if (bossNames.TryGetValue(type, out var name)) return name;
            if (customBossLookup.TryGetValue((int)type, out var group)) return group;
            return null;
        }

        // Individual name for markers.
        public static string GetBossDisplayName(WildSpawnType type)
        {
            if (type == WildSpawnType.shooterBTR) return trackBtr.Value ? "BTR" : null;
            if (bossNames.TryGetValue(type, out var name)) return name;
            if (customBossDisplayNames.TryGetValue((int)type, out var display)) return display;
            return null;
        }

        public static bool IsBoss(WildSpawnType type) => GetBossName(type) != null;

        // Boss guards: every follower role that is not itself tracked as a boss
        // (Big Pipe / Birdeye / Scourge follower are bosses here).
        public static bool IsGuard(WildSpawnType type)
        {
            if (IsBoss(type)) return false;
            return type.ToString().StartsWith("follower", StringComparison.Ordinal);
        }

        public static string GetMarkerCharacter(string groupName)
        {
            if (customGroupMarkerCharacters.TryGetValue(groupName, out var entry)) return entry.Value;
            return markerCharacter.Value;
        }

        public static Color GetMarkerColor(string groupName)
        {
            if (groupName == GuardsGroup) return guardMarkerColor.Value;
            if (customGroupMarkerColors.TryGetValue(groupName, out var entry)) return entry.Value;
            return markerColor.Value;
        }

        public static string Verb(string bossName) => pluralBosses.Contains(bossName) ? Lang.verbPlural : Lang.verbSingular;

        public static string Format(string template, string name = "", string location = "", string state = "")
        {
            return template
                .Replace("{name}", name)
                .Replace("{verb}", Verb(name))
                .Replace("{location}", location)
                .Replace("{state}", state);
        }

        public static string GetZoneName(string zoneId)
        {
            if (zoneNames.TryGetValue(zoneId, out var known)) return known;

            string location = zoneId.Replace("Bot", "").Replace("Zone", "");
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < location.Length; i++)
            {
                char c = location[i];
                if (char.IsUpper(c) && i != 0 && i < location.Length - 1 && !char.IsUpper(location[i + 1]) && !char.IsDigit(location[i + 1]))
                {
                    sb.Append(' ');
                }
                sb.Append(c);
            }
            return sb.ToString().Replace("_", " ").Trim();
        }

        private static bool IsPluginLoaded(string pluginGUID)
        {
            if (string.IsNullOrEmpty(pluginGUID)) return true;
            return IL2CPPChainloader.Instance.Plugins.ContainsKey(pluginGUID);
        }

        private static readonly Dictionary<string, Color> defaultGroupColors = new Dictionary<string, Color>()
        {
            { "RUAF", new Color(0.2f, 0.6f, 0.2f, 1f) },
            { "UNTAR", new Color(0.3f, 0.5f, 1f, 1f) },
            { "Black Division", new Color(0.1f, 0.1f, 0.1f, 1f) }
        };

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        private void LoadLang()
        {
            string path = Path.Combine(PluginFolder, "lang.json");
            try
            {
                if (File.Exists(path))
                {
                    Lang = JsonSerializer.Deserialize<LangStrings>(File.ReadAllText(path), JsonOptions) ?? new LangStrings();
                    Log.LogInfo("Loaded texts from lang.json");
                }
            }
            catch (Exception ex)
            {
                Log.LogError($"Failed to read lang.json, using English: {ex.Message}");
                Lang = new LangStrings();
            }
        }

        private void LoadCustomBossConfig()
        {
            string configPath = Path.Combine(PluginFolder, "custom_bosses.json");

            try
            {
                if (!File.Exists(configPath))
                {
                    Log.LogWarning($"Custom boss config not found at: {configPath}");
                    return;
                }

                customBossConfig = JsonSerializer.Deserialize<CustomBossConfig>(File.ReadAllText(configPath), JsonOptions);
                if (customBossConfig?.customBossGroups == null) return;

                int loadedGroups = 0;
                int sectionIndex = 4; // after "3. Boss Markers"

                foreach (var group in customBossConfig.customBossGroups)
                {
                    if (!IsPluginLoaded(group.pluginGUID))
                    {
                        Log.LogInfo($"Skipping {group.groupName} - mod not installed (GUID: {group.pluginGUID})");
                        continue;
                    }

                    Log.LogInfo($"Mod detected: {group.groupName} (GUID: {group.pluginGUID})");
                    loadedCustomMods.Add(group.groupName);

                    foreach (var member in group.members ?? new List<CustomBossMember>())
                    {
                        customBossLookup[member.id] = group.groupName;
                        customBossDisplayNames[member.id] = member.displayName;
                    }

                    customBossGroups.Add(group.groupName);
                    if (group.isPlural) pluralBosses.Add(group.groupName);

                    string sectionName = $"{sectionIndex}. {group.groupName} Markers";
                    Color defaultColor = defaultGroupColors.TryGetValue(group.groupName, out var c) ? c : new Color(1f, 0.5f, 0f, 1f);

                    customGroupMarkerCharacters[group.groupName] = Config.Bind(
                        sectionName,
                        "Marker Character",
                        "▼",
                        new ConfigDescription($"Character to display as marker for {group.groupName}.",
                        new AcceptableValueList<string>("▼", "▽", "↓", "●", "◆", "★", "☠", "◉", "▲")));

                    customGroupMarkerColors[group.groupName] = Config.Bind(
                        sectionName,
                        "Marker Color",
                        defaultColor,
                        $"Color of {group.groupName} markers.");

                    loadedGroups++;
                    sectionIndex++;
                }

                Log.LogInfo($"Loaded {loadedGroups} custom boss groups with {customBossLookup.Count} total IDs");
            }
            catch (Exception ex)
            {
                Log.LogError($"Failed to load custom boss config: {ex.Message}");
            }
        }
    }

    #region Patches
    // Tracks bosses the location schedules at raid start
    public class BossLocationSpawnPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() => AccessTools.Method(typeof(BossLocationSpawn), nameof(BossLocationSpawn.Init));

        public static Dictionary<string, string> bossesInRaid = new Dictionary<string, string>();

        internal static void TryAddBoss(string boss, string location)
        {
            if (location == null)
            {
                BossNotifierPlugin.LogAt(LogLevel.Error, "Tried to add boss with null location.");
                return;
            }
            if (bossesInRaid.TryGetValue(boss, out var existing))
            {
                // Compare whole names: "Broken Village" must not hide "Village"
                if (!location.Equals("") && !existing.Split(", ").Contains(location))
                {
                    bossesInRaid[boss] = existing.Equals("") ? location : existing + ", " + location;
                }
            }
            else
            {
                bossesInRaid.Add(boss, location);
            }
        }

        [PatchPostfix]
        private static void PatchPostfix(BossLocationSpawn __instance)
        {
            if (!__instance.ShallSpawn) return;

            // Custom mods inject BossLocationSpawn entries with delays, random timing or triggers.
            // Skip them here; OnPersonAdd / BotBossPatch register them once they really spawn.
            if (BossNotifierPlugin.customBossLookup.ContainsKey((int)__instance.BossType)) return;

            string name = BossNotifierPlugin.GetBossName(__instance.BossType);
            if (name == null) return;

            string bornZone = __instance.BornZone ?? "";
            string location = BossNotifierPlugin.GetZoneName(bornZone);

            BossNotifierPlugin.LogAt(LogLevel.Info, $"Boss {name} @ zone {bornZone} translated to {location}");
            TryAddBoss(name, location ?? bornZone.Replace("Bot", "").Replace("Zone", ""));
        }
    }

    // Tracks live boss spawns
    public class BotBossPatch : ModulePatch
    {
        // IL2CPP: interop classes also have an (IntPtr) wrapper constructor, which the game never
        // calls. Pick the real game constructor instead of GetConstructors()[0].
        protected override MethodBase GetTargetMethod() => typeof(BotBoss).GetConstructors()
            .First(c => c.GetParameters().Length > 0 && !(c.GetParameters().Length == 1 && c.GetParameters()[0].ParameterType == typeof(IntPtr)));

        public static HashSet<string> spawnedBosses = new HashSet<string>();
        public static HashSet<string> deadBosses = new HashSet<string>();
        public static HashSet<string> vicinityNotificationsSent = new HashSet<string>();
        public static Queue<string> vicinityNotifications = new Queue<string>();

        // Detections waiting for the boss to come within the configured range.
        public static List<(string notifName, Player player)> pendingDetections = new List<(string, Player)>();

        [PatchPostfix]
        private static void PatchPostfix(BotBoss __instance)
        {
            var owner = __instance.Owner;
            if (owner == null) return;

            WildSpawnType role = owner.Profile.Info.Settings.Role;
            string name = BossNotifierPlugin.GetBossName(role);
            if (name == null) return;

            Player bossPlayer = owner.GetPlayer;
            if (bossPlayer != null)
            {
                Vector3 p = bossPlayer.Position;
                BossNotifierPlugin.LogAt(LogLevel.Info, $"{name} has spawned at {(int)p.x}, {(int)p.y}, {(int)p.z} on {Singleton<GameWorld>.Instance.LocationId}");
            }

            spawnedBosses.Add(name);

            // Fallback: register the boss if BossLocationSpawn.Init didn't (custom mod bosses spawned
            // dynamically, or bosses that spawn later in the raid).
            if (!BossLocationSpawnPatch.bossesInRaid.ContainsKey(name))
            {
                BossLocationSpawnPatch.bossesInRaid[name] = "";
                BossNotifierPlugin.LogAt(LogLevel.Info, $"Registered {name} in bossesInRaid via spawn fallback");
                if (BossNotifierMono.Instance != null) BossNotifierMono.Instance.GenerateBossNotifications();
            }

            string notifName = BossNotifierPlugin.goonMembers.Contains(name) ? "Goons" : name;
            if (vicinityNotificationsSent.Contains(notifName)) return;

            if (BossNotifierPlugin.detectionRange.Value > 0 && bossPlayer != null)
            {
                // Wait until the boss is within range (checked every frame in BossNotifierMono).
                if (!pendingDetections.Any(d => d.notifName == notifName)) pendingDetections.Add((notifName, bossPlayer));
                return;
            }

            vicinityNotificationsSent.Add(notifName);
            vicinityNotifications.Enqueue(BossNotifierPlugin.Format(BossNotifierPlugin.Lang.detected, notifName));
        }
    }

    // Custom groups are skipped by BossLocationSpawnPatch, so they used to have no location. This
    // records the zone the game assigned to each member when it activates. Nothing is re-sent: the
    // location shows up in the next notification. Based on PR #6 by fernandolirola.
    public class CustomBossZonePatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() => AccessTools.Method(typeof(BotOwner), nameof(BotOwner.PreActivate));

        [PatchPostfix]
        private static void PatchPostfix(BotOwner __instance, BotZone zone)
        {
            try
            {
                if (zone == null) return;
                var settings = __instance?.Profile?.Info?.Settings;
                if (settings == null) return;
                if (!BossNotifierPlugin.customBossLookup.TryGetValue((int)settings.Role, out string groupName)) return;

                string zoneName = BossNotifierPlugin.GetZoneName(zone.name);
                BossNotifierPlugin.LogAt(LogLevel.Info, $"Custom boss {groupName} @ zone {zone.name} translated to {zoneName}");
                if (string.IsNullOrEmpty(zoneName)) return;

                BossLocationSpawnPatch.TryAddBoss(groupName, zoneName);
                if (BossNotifierMono.Instance != null) BossNotifierMono.Instance.GenerateBossNotifications();
            }
            catch (Exception ex)
            {
                BossNotifierPlugin.LogAt(LogLevel.Warning, $"Could not read custom boss zone: {ex.Message}");
            }
        }
    }

    // Raid start
    internal class NewGamePatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() => AccessTools.Method(typeof(GameWorld), nameof(GameWorld.OnGameStarted));

        [PatchPrefix]
        public static void PatchPrefix()
        {
            BossNotifierMono.Init();
        }
    }
    #endregion

    #region BossMarkerInfo
    public class BossMarkerInfo
    {
        public Player Player { get; set; }
        public string BossName { get; set; }      // shown on the marker
        public string GroupName { get; set; }     // death tracking / notifications
        public GameObject MarkerObject { get; set; }
        public float Distance { get; set; }       // last measured distance, drawn by OnGUI

        public BossMarkerInfo(Player player, string bossName, string groupName, GameObject markerObject)
        {
            Player = player;
            BossName = bossName;
            GroupName = groupName;
            MarkerObject = markerObject;
        }

        // Farther markers get a bit smaller, never below 60% of the configured size.
        public float Shrink =>
            Mathf.Lerp(1f, 0.6f, Mathf.Clamp01(Distance / Mathf.Max(1f, BossNotifierPlugin.visibilityDistance.Value)));

        // The name and distance lines, as enabled in the settings.
        public string InfoText
        {
            get
            {
                bool showName = BossNotifierPlugin.showBossName.Value;
                bool showDist = BossNotifierPlugin.showDistance.Value;
                if (showName && showDist) return $"{BossName}\n{Distance:F0}m";
                if (showName) return BossName;
                return showDist ? $"{Distance:F0}m" : "";
            }
        }
    }
    #endregion

    #region Scope Markers
    // A magnified scope shows its own camera's picture on the lens. Markers are drawn into that
    // picture, so they follow the lens and its zoom exactly as the picture does. Drawing after
    // everything else keeps walls and the scope camera's own effects from changing them.
    public class ScopeMarkerOverlay : MonoBehaviour
    {
        public ScopeMarkerOverlay(IntPtr pointer) : base(pointer) { }

        // Typical share of the screen height that the scope picture fills when aiming. Makes
        // markers in the scope about as large as those outside it.
        private const float PictureScreenShare = 0.6f;

        private Camera _camera;
        private CommandBuffer _commands;
        private Mesh _mesh;
        private Font _font;
        private TextGenerator _text;
        private Il2CppSystem.Collections.Generic.List<UIVertex> _glyphs;

        private readonly List<Vector3> _vertices = new List<Vector3>();
        private readonly List<Vector2> _uvs = new List<Vector2>();
        private readonly List<Color32> _colors = new List<Color32>();
        private readonly List<int> _triangles = new List<int>();

        // Runs once the scope camera is in its final position for the frame.
        public void OnPreRender()
        {
            if (_commands == null) Setup();
            _commands.Clear();

            RenderTexture picture = _camera.targetTexture;
            var owner = BossNotifierMono.Instance;
            if (picture == null || owner == null || _font == null) return;

            BuildMesh(owner.VisibleMarkers(), picture.width, picture.height);
            if (_vertices.Count == 0) return;

            _commands.SetRenderTarget(new RenderTargetIdentifier(picture));
            _commands.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.Ortho(0f, picture.width, 0f, picture.height, -1f, 1f));
            // The font's own shader ignores depth.
            _commands.DrawMesh(_mesh, Matrix4x4.identity, _font.material, 0, 0);
        }

        public void OnDestroy()
        {
            if (_commands != null)
            {
                if (_camera != null) _camera.RemoveCommandBuffer(CameraEvent.AfterEverything, _commands);
                _commands.Release();
            }
            if (_mesh != null) Destroy(_mesh);
        }

        private void Setup()
        {
            _camera = GetComponent<Camera>();
            _mesh = new Mesh();
            _mesh.MarkDynamic();
            _commands = new CommandBuffer();
            _camera.AddCommandBuffer(CameraEvent.AfterEverything, _commands);

            _text = new TextGenerator();
            _glyphs = new Il2CppSystem.Collections.Generic.List<UIVertex>();
            _font = Font.GetDefault();
            if (_font == null)
                BossNotifierPlugin.LogAt(LogLevel.Warning, "No font available: markers will not be shown in scopes.");
            else
                BossNotifierPlugin.LogAt(LogLevel.Info, $"Scope markers ready (shader: {_font.material.shader.name})");
        }

        [HideFromIl2Cpp]
        private void BuildMesh(List<BossMarkerInfo> markers, int width, int height)
        {
            _vertices.Clear();
            _uvs.Clear();
            _colors.Clear();
            _triangles.Clear();

            float scale = height / (1080f * PictureScreenShare);
            var labels = new List<(string text, int size, float x, float y, Color color)>();

            foreach (var marker in markers)
            {
                Vector3 view = _camera.WorldToViewportPoint(marker.MarkerObject.transform.position);
                if (view.z <= 0f || view.x < 0f || view.x > 1f || view.y < 0f || view.y > 1f) continue;

                int symbolSize = Mathf.Max(8, Mathf.RoundToInt(BossNotifierPlugin.fontSize.Value * 0.5f * scale * marker.Shrink));
                int infoSize = Mathf.Max(8, Mathf.RoundToInt(16f * scale * marker.Shrink));
                Color color = BossNotifierPlugin.GetMarkerColor(marker.GroupName);

                float x = view.x * width;
                float y = view.y * height;
                labels.Add((BossNotifierPlugin.GetMarkerCharacter(marker.GroupName), symbolSize, x, y, color));
                labels.Add((marker.InfoText, infoSize, x, y + LineHeight(symbolSize), color));
            }

            // Laying out text can rebuild the font texture and move every other character in it, so
            // all text is laid out once before any of it is used.
            foreach (var label in labels) Layout(label.text, label.size);

            float outline = 2f * scale;
            foreach (var label in labels)
            {
                if (!Layout(label.text, label.size)) continue;
                _text.GetVertices(_glyphs);

                var black = new Color(0f, 0f, 0f, label.color.a * 0.85f);
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                        if (dx != 0 || dy != 0)
                            AddGlyphs(label.x + dx * outline, label.y + dy * outline, black);
                AddGlyphs(label.x, label.y, label.color);
            }

            _mesh.Clear();
            if (_vertices.Count == 0) return;
            _mesh.vertices = _vertices.ToArray();
            _mesh.uv = _uvs.ToArray();
            _mesh.colors32 = _colors.ToArray();
            _mesh.triangles = _triangles.ToArray();
        }

        private static float LineHeight(int size) => size * 1.15f;

        // Centred horizontally on the origin, with the last line sitting on it.
        [HideFromIl2Cpp]
        private bool Layout(string text, int size)
        {
            if (string.IsNullOrEmpty(text)) return false;

            var settings = new TextGenerationSettings();
            settings.font = _font;
            settings.fontSize = size;
            settings.fontStyle = FontStyle.Bold;
            settings.color = Color.white;
            settings.lineSpacing = 1f;
            settings.scaleFactor = 1f;
            settings.textAnchor = TextAnchor.LowerCenter;
            settings.pivot = new Vector2(0.5f, 0f);
            settings.generationExtents = new Vector2(1000f, 1000f);
            settings.horizontalOverflow = HorizontalWrapMode.Overflow;
            settings.verticalOverflow = VerticalWrapMode.Overflow;
            settings.generateOutOfBounds = true;

            // Not Populate: it skips the work when the text has not changed, even if the font texture has.
            return _text.PopulateAlways(text, settings) == TextGenerationError.None;
        }

        [HideFromIl2Cpp]
        private void AddGlyphs(float x, float y, Color color)
        {
            // The font shader does not convert vertex colours for linear rendering.
            Color32 vertexColor = QualitySettings.activeColorSpace == ColorSpace.Linear ? color.linear : color;
            int first = _vertices.Count;
            int count = _glyphs.Count;
            for (int i = 0; i < count; i++)
            {
                UIVertex glyph = _glyphs[i];
                _vertices.Add(new Vector3(glyph.position.x + x, glyph.position.y + y, 0f));
                _uvs.Add(new Vector2(glyph.uv0.x, glyph.uv0.y));
                _colors.Add(vertexColor);
            }
            for (int i = first; i + 3 < first + count; i += 4)
                _triangles.AddRange(new[] { i, i + 1, i + 2, i, i + 2, i + 3 });
        }
    }
    #endregion

    #region BossNotifierMono
    public class BossNotifierMono : MonoBehaviour
    {
        public BossNotifierMono(IntPtr pointer) : base(pointer) { }

        public static BossNotifierMono Instance;
        private List<string> bossNotificationMessages = new List<string>();
        public int intelCenterLevel;

        private GameWorld _gameWorld;
        // Keyed by ProfileId: interop wrappers for the same Player are not guaranteed to be the
        // same .NET object, so they are not safe dictionary keys.
        private readonly Dictionary<string, BossMarkerInfo> _bossMarkers = new Dictionary<string, BossMarkerInfo>();
        // Bosses the game removed while still alive. They are not dead: they may come back.
        private readonly Dictionary<string, BossMarkerInfo> _removedAlive = new Dictionary<string, BossMarkerInfo>();
        // Each bot counts toward its group only once, even if it is removed and comes back.
        private readonly HashSet<string> _countedProfiles = new HashSet<string>();
        private const float ResyncInterval = 2f;
        private float _nextResync;
        private Camera _mainCamera;
        private ScopeMarkerOverlay _scopeOverlay;
        private float _raidStartNotifyAt = -1f;

        // Event handlers kept in fields so the exact same delegate is used for += and -=.
        private Action<IPlayer> _onPersonAdd;
        private Action<Player> _onDeadOrUnspawn;

        #region Initialization
        public static void Init()
        {
            if (!Singleton<GameWorld>.Instantiated) return;

            var gameWorld = Singleton<GameWorld>.Instance;
            // The hideout is a GameWorld too, but it has no location, raid clock or bosses.
            if (string.IsNullOrEmpty(gameWorld.LocationId)) return;

            Instance = gameWorld.gameObject.GetComponent<BossNotifierMono>() ?? gameWorld.gameObject.AddComponent<BossNotifierMono>();
            BossNotifierPlugin.LogAt(LogLevel.Info, $"Game started on map {gameWorld.LocationId}");

            try
            {
                var session = ClientAppUtils.GetMainApp().GetClientBackEndSession();
                var areas = session.Profile.Hideout.Areas;
                var intelCenter = areas?.FirstOrDefault(a => a.AreaType == EAreaType.IntelligenceCenter);
                Instance.intelCenterLevel = intelCenter?.Level ?? 0;
            }
            catch (Exception ex)
            {
                BossNotifierPlugin.LogAt(LogLevel.Warning, $"Could not get Intel Center level: {ex.Message}");
                Instance.intelCenterLevel = 0;
            }

            BossNotifierPlugin.LogAt(LogLevel.Info, $"Intel Center level: {Instance.intelCenterLevel}");
        }

        public void Start()
        {
            _gameWorld = Singleton<GameWorld>.Instance;
            _mainCamera = Camera.main;

            _onPersonAdd = new Action<IPlayer>(OnPersonAdd);
            _onDeadOrUnspawn = new Action<Player>(OnBossDeadOrUnspawn);

            if (_gameWorld != null)
            {
                _gameWorld.OnPersonAdd += _onPersonAdd;
                BossNotifierPlugin.LogAt(LogLevel.Info, "Registered OnPersonAdd event");
            }

            InitializeExistingBossMarkers();
            GenerateBossNotifications();
            BossNotifierPlugin.InvokeOnRaidStarted();

            // Was Invoke("SendBossNotifications", 2f): name-based Invoke can't find methods of an
            // injected IL2CPP class, so use a timer checked in Update instead.
            if (BossNotifierPlugin.showNotificationsOnRaidStart.Value) _raidStartNotifyAt = Time.time + 2f;
        }

        private void InitializeExistingBossMarkers()
        {
            if (_gameWorld == null || _gameWorld.AllAlivePlayersList == null) return;

            foreach (var player in _gameWorld.AllAlivePlayersList.ToList())
            {
                TrackPlayer(player);
            }
        }

        private void OnPersonAdd(IPlayer iPlayer)
        {
            TrackPlayer(iPlayer as Player);
        }

        private void TrackPlayer(Player player)
        {
            if (player == null || player.IsYourPlayer) return;
            if (_bossMarkers.ContainsKey(player.ProfileId)) return;
            if (IsDead(player)) return;

            WildSpawnType role = player.Profile.Info.Settings.Role;

            if (BossNotifierPlugin.IsBoss(role))
            {
                string groupName = BossNotifierPlugin.GetBossName(role);
                string displayName = BossNotifierPlugin.GetBossDisplayName(role);
                BossNotifierPlugin.LogAt(LogLevel.Info, $"Boss detected: {displayName ?? groupName} ({groupName})");
                CreateBossMarker(player, displayName ?? groupName, groupName);
                player.OnPlayerDeadOrUnspawn += _onDeadOrUnspawn;
                RegisterCustomBossInRaid(role, groupName);
            }
            else if (BossNotifierPlugin.showGuardMarkers.Value && BossNotifierPlugin.IsGuard(role))
            {
                CreateBossMarker(player, BossNotifierPlugin.Lang.guard, BossNotifierPlugin.GuardsGroup);
                player.OnPlayerDeadOrUnspawn += _onDeadOrUnspawn;
            }
        }

        // Custom bosses are skipped by BossLocationSpawnPatch (delayed/triggered spawns). Once the
        // bot is actually in the world we add it so the player only sees "located" when it's real.
        private void RegisterCustomBossInRaid(WildSpawnType role, string groupName)
        {
            if (!BossNotifierPlugin.customBossLookup.ContainsKey((int)role)) return;
            if (BossLocationSpawnPatch.bossesInRaid.ContainsKey(groupName)) return;

            BossLocationSpawnPatch.bossesInRaid[groupName] = "";
            BossNotifierPlugin.LogAt(LogLevel.Info, $"Registered custom boss {groupName} in bossesInRaid via OnPersonAdd");
            GenerateBossNotifications();
        }
        #endregion

        #region Marker Creation
        private void CreateBossMarker(Player player, string bossName, string groupName)
        {
            try
            {
                string markerChar = BossNotifierPlugin.GetMarkerCharacter(groupName);
                Color markerCol = BossNotifierPlugin.GetMarkerColor(groupName);

                // SPT 5.0: UnityEngine.TextMesh was stripped from the IL2CPP game build, and a
                // world-space TMP canvas is not rendered by the game's Unity 6 pipeline either.
                // The marker GameObject is now just an anchor (position + visible state); the
                // symbol and text are drawn in screen space by OnGUI (IMGUI, like the F12 menu).
                GameObject markerObj = new GameObject($"BossMarker_{bossName}");
                UpdateMarkerPosition(markerObj, player);

                var markerInfo = new BossMarkerInfo(player, bossName, groupName, markerObj);
                markerObj.SetActive(BossNotifierPlugin.enableMarkers.Value);

                _bossMarkers[player.ProfileId] = markerInfo;
                _removedAlive.Remove(player.ProfileId);

                if (groupName != BossNotifierPlugin.GuardsGroup &&
                    (BossNotifierPlugin.pluralBosses.Contains(groupName) || BossNotifierPlugin.customBossGroups.Contains(groupName)) &&
                    _countedProfiles.Add(player.ProfileId))
                {
                    BossNotifierPlugin.groupSeenCount.TryGetValue(groupName, out int seen);
                    BossNotifierPlugin.groupSeenCount[groupName] = seen + 1;
                }

                BossNotifierPlugin.LogAt(LogLevel.Info, $"Created marker for: {bossName} (group: {groupName})");
            }
            catch (Exception ex)
            {
                BossNotifierPlugin.LogAt(LogLevel.Error, $"Failed to create marker for {bossName}: {ex.Message}");
            }
        }

        private void OnBossDeadOrUnspawn(Player player)
        {
            if (player == null) return;

            player.OnPlayerDeadOrUnspawn -= _onDeadOrUnspawn;

            if (!_bossMarkers.TryGetValue(player.ProfileId, out var markerInfo)) return;

            bool alive = !IsDead(player);
            float dist = _mainCamera != null ? Vector3.Distance(_mainCamera.transform.position, player.Position) : -1f;
            BossNotifierPlugin.LogAt(LogLevel.Info, $"Died/unspawned: {markerInfo.BossName} (group: {markerInfo.GroupName}, alive={alive}, distance={dist:F0}m)");

            if (markerInfo.MarkerObject != null) Destroy(markerInfo.MarkerObject);
            _bossMarkers.Remove(player.ProfileId);

            // This event also fires when the game removes a living bot: that is not a kill.
            if (alive)
            {
                _removedAlive[player.ProfileId] = markerInfo;
                return;
            }

            RegisterDeath(markerInfo);
        }

        private static bool IsDead(Player player) => player.HealthController != null && !player.HealthController.IsAlive;

        private void RegisterDeath(BossMarkerInfo markerInfo)
        {
            if (markerInfo.GroupName != BossNotifierPlugin.GuardsGroup)
            {
                bool isPluralOrCustom = BossNotifierPlugin.pluralBosses.Contains(markerInfo.GroupName)
                                        || BossNotifierPlugin.customBossGroups.Contains(markerInfo.GroupName);
                if (isPluralOrCustom)
                {
                    BossNotifierPlugin.groupDeadCount.TryGetValue(markerInfo.GroupName, out int dead);
                    BossNotifierPlugin.groupDeadCount[markerInfo.GroupName] = dead + 1;
                }
                else
                {
                    BotBossPatch.deadBosses.Add(markerInfo.GroupName);
                }

                BossNotifierPlugin.InvokeOnBossDied(markerInfo.GroupName);
            }

            GenerateBossNotifications();
        }

        // Puts markers back on bosses that were removed alive and returned, and catches the ones
        // that turned out to be dead after all.
        private void ResyncMarkers()
        {
            foreach (var kvp in _removedAlive.ToList())
            {
                Player player = kvp.Value.Player;
                if (player == null || !IsDead(player)) continue;
                _removedAlive.Remove(kvp.Key);
                RegisterDeath(kvp.Value);
            }

            if (_gameWorld == null || _gameWorld.AllAlivePlayersList == null) return;
            foreach (var player in _gameWorld.AllAlivePlayersList.ToList())
            {
                if (player != null && player.gameObject.activeInHierarchy) TrackPlayer(player);
            }
        }
        #endregion

        #region Update Loop
        public void Update()
        {
            if (_raidStartNotifyAt > 0f && Time.time >= _raidStartNotifyAt)
            {
                _raidStartNotifyAt = -1f;
                SendBossNotifications();
            }

            CheckPendingDetections();

            if (BotBossPatch.vicinityNotifications.Count > 0)
            {
                string notif = BotBossPatch.vicinityNotifications.Dequeue();
                if (intelCenterLevel >= BossNotifierPlugin.intelCenterDetectedUnlockLevel.Value)
                {
                    NotificationManager.DisplayMessageNotification(notif, ENotificationDurationType.Long);
                    GenerateBossNotifications();
                }
            }

            if (IsKeyPressed(BossNotifierPlugin.showBossesKeyCode.Value))
            {
                SendBossNotifications();
            }

            if (IsKeyPressed(BossNotifierPlugin.toggleMarkersKey.Value))
            {
                // Flips the setting itself, so the key and the F12 menu always agree.
                BossNotifierPlugin.enableMarkers.Value = !BossNotifierPlugin.enableMarkers.Value;
                string state = BossNotifierPlugin.enableMarkers.Value ? BossNotifierPlugin.Lang.on : BossNotifierPlugin.Lang.off;
                NotificationManager.DisplayMessageNotification(BossNotifierPlugin.Format(BossNotifierPlugin.Lang.markersToggled, state: state), ENotificationDurationType.Default);
            }

            if (Time.time >= _nextResync)
            {
                _nextResync = Time.time + ResyncInterval;
                ResyncMarkers();
            }
        }

        // Bots move during Update: placing markers afterwards keeps them from trailing a frame behind.
        public void LateUpdate()
        {
            if (BossNotifierPlugin.enableMarkers.Value)
            {
                UpdateAllMarkers();
                AttachScopeOverlay();
            }
        }

        // "Detected in your vicinity" with a range: fire once the boss is close enough.
        private void CheckPendingDetections()
        {
            if (BotBossPatch.pendingDetections.Count == 0) return;
            var me = _gameWorld?.MainPlayer;
            if (me == null) return;

            int range = BossNotifierPlugin.detectionRange.Value;
            for (int i = BotBossPatch.pendingDetections.Count - 1; i >= 0; i--)
            {
                var (notifName, boss) = BotBossPatch.pendingDetections[i];
                bool gone = boss == null || boss.HealthController == null || !boss.HealthController.IsAlive;
                if (gone || BotBossPatch.vicinityNotificationsSent.Contains(notifName))
                {
                    BotBossPatch.pendingDetections.RemoveAt(i);
                    continue;
                }

                if (range <= 0 || Vector3.Distance(me.Position, boss.Position) <= range)
                {
                    BotBossPatch.pendingDetections.RemoveAt(i);
                    BotBossPatch.vicinityNotificationsSent.Add(notifName);
                    BotBossPatch.vicinityNotifications.Enqueue(BossNotifierPlugin.Format(BossNotifierPlugin.Lang.detected, notifName));
                }
            }
        }

        private void UpdateAllMarkers()
        {
            // The active camera can change mid-raid (spectator, free camera mods)
            if (_mainCamera == null || !_mainCamera.isActiveAndEnabled)
            {
                _mainCamera = Camera.main;
                if (_mainCamera == null) return;
            }

            Vector3 cameraPos = _mainCamera.transform.position;
            List<string> toRemove = new List<string>();

            foreach (var kvp in _bossMarkers)
            {
                var markerInfo = kvp.Value;
                var player = markerInfo.Player;

                if (player == null || markerInfo.MarkerObject == null)
                {
                    toRemove.Add(kvp.Key);
                    continue;
                }

                if (IsDead(player))
                {
                    toRemove.Add(kvp.Key);
                    continue;
                }

                if (markerInfo.GroupName == BossNotifierPlugin.GuardsGroup && !BossNotifierPlugin.showGuardMarkers.Value)
                {
                    markerInfo.MarkerObject.SetActive(false);
                    continue;
                }

                float distance = Vector3.Distance(cameraPos, player.Position);

                // Too far, or (new option) too close
                int hideWithin = BossNotifierPlugin.hideWithinDistance.Value;
                if (distance > BossNotifierPlugin.visibilityDistance.Value || (hideWithin > 0 && distance < hideWithin))
                {
                    markerInfo.MarkerObject.SetActive(false);
                    continue;
                }

                if (!BossNotifierPlugin.showThroughWalls.Value)
                {
                    Vector3 bossHeadPos = player.Position + Vector3.up * 1.5f;
                    Vector3 direction = bossHeadPos - cameraPos;
                    int layerMask = (1 << 12) | (1 << 11) | (1 << 16);

                    if (Physics.Raycast(cameraPos, direction.normalized, out RaycastHit hit, distance, layerMask) && hit.distance < distance - 1f)
                    {
                        markerInfo.MarkerObject.SetActive(false);
                        continue;
                    }
                }

                markerInfo.MarkerObject.SetActive(true);
                UpdateMarkerPosition(markerInfo.MarkerObject, player);
                UpdateMarkerText(markerInfo, distance);
            }

            foreach (var key in toRemove)
            {
                if (_bossMarkers.TryGetValue(key, out var markerInfo))
                {
                    // Dead but the death event hasn't arrived: go through the same path so it is counted.
                    if (markerInfo.Player != null && IsDead(markerInfo.Player))
                    {
                        OnBossDeadOrUnspawn(markerInfo.Player);
                        continue;
                    }
                    if (markerInfo.MarkerObject != null) Destroy(markerInfo.MarkerObject);
                    _bossMarkers.Remove(key);
                }
            }
        }

        private void UpdateMarkerPosition(GameObject marker, Player player)
        {
            if (player == null || marker == null) return;
            marker.transform.position = player.Position + Vector3.up * 2.2f;
        }

        private void UpdateMarkerText(BossMarkerInfo markerInfo, float distance)
        {
            markerInfo.Distance = distance;
        }

        #region Marker Drawing (IMGUI)
        private GUIStyle _symbolStyle;
        private GUIStyle _infoStyle;

        private static GUIStyle MakeStyle()
        {
            var style = new GUIStyle(GUI.skin.label);
            style.alignment = TextAnchor.LowerCenter;
            style.fontStyle = FontStyle.Bold;
            style.wordWrap = false;
            style.clipping = TextClipping.Overflow;
            return style;
        }

        // Draws a label centred horizontally on x, with its bottom edge at y. Returns the label height.
        private static float DrawLabel(float x, float bottomY, string text, GUIStyle style, Color color)
        {
            if (string.IsNullOrEmpty(text)) return 0f;
            Vector2 size = style.CalcSize(new GUIContent(text));
            var rect = new Rect(x - size.x / 2f, bottomY - size.y, size.x, size.y);

            // 1px black outline for readability on bright backgrounds
            style.normal.textColor = new Color(0f, 0f, 0f, color.a * 0.85f);
            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                    if (dx != 0 || dy != 0)
                        GUI.Label(new Rect(rect.x + dx * 2, rect.y + dy * 2, rect.width, rect.height), text, style);

            style.normal.textColor = color;
            GUI.Label(rect, text, style);
            return size.y;
        }

        [HideFromIl2Cpp]
        internal List<BossMarkerInfo> VisibleMarkers()
        {
            var visible = new List<BossMarkerInfo>();
            if (!BossNotifierPlugin.enableMarkers.Value) return visible;
            foreach (var markerInfo in _bossMarkers.Values)
                if (markerInfo.MarkerObject != null && markerInfo.MarkerObject.activeSelf) visible.Add(markerInfo);
            return visible;
        }

        private void AttachScopeOverlay()
        {
            if (_scopeOverlay != null || !EFT.CameraControl.CameraManager.Exist) return;
            Camera scopeCamera = EFT.CameraControl.CameraManager.Instance.OpticCameraManager?.Camera;
            if (scopeCamera != null) _scopeOverlay = scopeCamera.gameObject.AddComponent<ScopeMarkerOverlay>();
        }

        // The scope lens as a circle in main camera pixels. False when no magnified scope is in use.
        [HideFromIl2Cpp]
        private bool TryGetLensCircle(out Vector2 center, out float radius)
        {
            center = default;
            radius = 0f;
            if (!EFT.CameraControl.CameraManager.Exist) return false;

            var optics = EFT.CameraControl.CameraManager.Instance.OpticCameraManager;
            if (optics == null || optics.Camera == null || !optics.Camera.isActiveAndEnabled) return false;

            var sight = optics.CurrentOpticSight;
            if (sight == null || sight._isLensHidden || sight.LensRenderer == null || sight.Mesh == null) return false;

            Bounds bounds = sight.Mesh.bounds;
            Transform lens = sight.LensRenderer.transform;
            Vector3 size = Vector3.Scale(bounds.size, lens.lossyScale);
            // The lens is a thin disc whose facing axis differs per scope model.
            float worldRadius = Mathf.Max(Mathf.Abs(size.x), Mathf.Abs(size.y), Mathf.Abs(size.z)) / 2f;

            Vector3 worldCenter = lens.TransformPoint(bounds.center);
            center = _mainCamera.WorldToScreenPoint(worldCenter);
            Vector2 edge = _mainCamera.WorldToScreenPoint(worldCenter + _mainCamera.transform.up * worldRadius);
            radius = Vector2.Distance(center, edge);
            return true;
        }

        public void OnGUI()
        {
            if (Event.current == null || Event.current.type != EventType.Repaint) return;
            if (_bossMarkers.Count == 0 || !BossNotifierPlugin.enableMarkers.Value) return;
            if (_mainCamera == null) return;

            if (_symbolStyle == null) { _symbolStyle = MakeStyle(); _infoStyle = MakeStyle(); }

            // Sizes are tuned for 1080p and scaled with the screen height.
            float uiScale = Screen.height / 1080f;
            // The camera may render below screen resolution (upscalers), so map its pixels to the screen.
            float sx = (float)Screen.width / Mathf.Max(1, _mainCamera.pixelWidth);
            float sy = (float)Screen.height / Mathf.Max(1, _mainCamera.pixelHeight);

            bool scoped = TryGetLensCircle(out Vector2 lensCenter, out float lensRadius);

            foreach (var markerInfo in VisibleMarkers())
            {
                Vector3 sp = _mainCamera.WorldToScreenPoint(markerInfo.MarkerObject.transform.position);
                if (sp.z <= 0f) continue; // behind the camera
                // ScopeMarkerOverlay draws the markers seen through the lens.
                if (scoped && Vector2.Distance(sp, lensCenter) <= lensRadius) continue;

                float x = sp.x * sx;
                float y = Screen.height - sp.y * sy;

                _symbolStyle.fontSize = Mathf.Max(8, Mathf.RoundToInt(BossNotifierPlugin.fontSize.Value * 0.5f * uiScale * markerInfo.Shrink));
                _infoStyle.fontSize = Mathf.Max(8, Mathf.RoundToInt(16f * uiScale * markerInfo.Shrink));

                Color color = BossNotifierPlugin.GetMarkerColor(markerInfo.GroupName);
                string symbol = BossNotifierPlugin.GetMarkerCharacter(markerInfo.GroupName);

                // Symbol sits just above the head, the name/distance just above the symbol.
                float symbolHeight = DrawLabel(x, y, symbol, _symbolStyle, color);
                DrawLabel(x, y - symbolHeight + 2f * uiScale, markerInfo.InfoText, _infoStyle, color);
            }
        }
        #endregion

        #endregion

        #region Notifications
        private void SendBossNotifications()
        {
            if (!ShouldFunction()) return;
            if (intelCenterLevel < BossNotifierPlugin.intelCenterUnlockLevel.Value) return;

            if (bossNotificationMessages.Count == 0)
            {
                NotificationManager.DisplayMessageNotification(BossNotifierPlugin.Lang.noBosses, ENotificationDurationType.Long);
                return;
            }

            foreach (var bossMessage in bossNotificationMessages)
            {
                NotificationManager.DisplayMessageNotification(bossMessage, ENotificationDurationType.Long);
            }
        }

        public void GenerateBossNotifications()
        {
            var lang = BossNotifierPlugin.Lang;
            bossNotificationMessages = new List<string>();

            bool isDayTime = IsDay();
            bool isLocationUnlocked = intelCenterLevel >= BossNotifierPlugin.intelCenterLocationUnlockLevel.Value;
            bool isDetectionUnlocked = intelCenterLevel >= BossNotifierPlugin.intelCenterDetectedUnlockLevel.Value;

            bool goonsNotificationAdded = false;

            foreach (var bossSpawn in BossLocationSpawnPatch.bossesInRaid)
            {
                if (isDayTime && bossSpawn.Key.Equals("Cultists")) continue;

                if (BossNotifierPlugin.goonMembers.Contains(bossSpawn.Key))
                {
                    if (goonsNotificationAdded) continue;

                    string goonsLocation = bossSpawn.Value;
                    bool goonsDetected = BotBossPatch.spawnedBosses.Contains("Knight") ||
                                         BotBossPatch.spawnedBosses.Contains("Big Pipe") ||
                                         BotBossPatch.spawnedBosses.Contains("Birdeye");
                    bool allGoonsDead = BotBossPatch.deadBosses.Contains("Knight") &&
                                        BotBossPatch.deadBosses.Contains("Big Pipe") &&
                                        BotBossPatch.deadBosses.Contains("Birdeye");

                    bossNotificationMessages.Add(BuildMessage("Goons", goonsLocation, allGoonsDead, isLocationUnlocked, isDetectionUnlocked && goonsDetected));
                    goonsNotificationAdded = true;
                    continue;
                }

                bool isDetected = BotBossPatch.spawnedBosses.Contains(bossSpawn.Key);
                bool isDead = BossNotifierPlugin.pluralBosses.Contains(bossSpawn.Key) || BossNotifierPlugin.customBossGroups.Contains(bossSpawn.Key)
                    ? BossNotifierPlugin.IsGroupFullyEliminated(bossSpawn.Key)
                    : BotBossPatch.deadBosses.Contains(bossSpawn.Key);

                bossNotificationMessages.Add(BuildMessage(bossSpawn.Key, bossSpawn.Value, isDead, isLocationUnlocked, isDetectionUnlocked && isDetected));
            }
        }

        private static string BuildMessage(string name, string location, bool isDead, bool isLocationUnlocked, bool showDetectedTick)
        {
            var lang = BossNotifierPlugin.Lang;
            if (isDead) return BossNotifierPlugin.Format(lang.eliminated, name);

            string tick = showDetectedTick ? " ✓" : "";
            if (!isLocationUnlocked || string.IsNullOrEmpty(location))
                return BossNotifierPlugin.Format(lang.located, name) + tick;
            return BossNotifierPlugin.Format(lang.locatedNear, name, location) + tick;
        }

        private bool IsDay()
        {
            var gameWorld = Singleton<GameWorld>.Instance;
            if (gameWorld == null || gameWorld.GameDateTime == null) return false;
            int hour = gameWorld.GameDateTime.Calculate().Hour;
            return hour >= 7 && hour < 22;
        }
        #endregion

        #region Cleanup
        public void OnDestroy()
        {
            if (_gameWorld != null && _onPersonAdd != null)
            {
                _gameWorld.OnPersonAdd -= _onPersonAdd;
            }

            if (_scopeOverlay != null) Destroy(_scopeOverlay);

            foreach (var markerInfo in _bossMarkers.Values)
            {
                if (markerInfo.MarkerObject != null) Destroy(markerInfo.MarkerObject);
                if (markerInfo.Player != null && _onDeadOrUnspawn != null) markerInfo.Player.OnPlayerDeadOrUnspawn -= _onDeadOrUnspawn;
            }
            _bossMarkers.Clear();
            _removedAlive.Clear();
            _countedProfiles.Clear();

            BossLocationSpawnPatch.bossesInRaid.Clear();
            BotBossPatch.spawnedBosses.Clear();
            BotBossPatch.deadBosses.Clear();
            BotBossPatch.vicinityNotificationsSent.Clear();
            BotBossPatch.pendingDetections.Clear();
            BossNotifierPlugin.groupSeenCount.Clear();
            BossNotifierPlugin.groupDeadCount.Clear();

            if (Instance == this) Instance = null;
            BossNotifierPlugin.InvokeOnRaidEnded();
        }
        #endregion

        #region Utility
        public bool ShouldFunction()
        {
            if (BossNotifierPlugin.FikaClientTypeProperty == null) return true;
            return (int)BossNotifierPlugin.FikaClientTypeProperty.GetValue(null) == 2;
        }

        private static bool IsKeyPressed(KeyboardShortcut key)
        {
            // KeyCode.None (hotkey disabled in the F12 menu) never reports as pressed.
            if (key.MainKey == KeyCode.None) return false;
            if (!Input.GetKeyDown(key.MainKey)) return false;
            foreach (var modifier in key.Modifiers)
            {
                if (!Input.GetKey(modifier)) return false;
            }
            return true;
        }
        #endregion
    }
    #endregion
}
