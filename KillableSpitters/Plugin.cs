using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using GTFO.API;
using HarmonyLib;
using KillableSpitters.Patches;
using KillableSpitters.Patches.Compat;
using KillableSpitters.Patches.Spitters;

namespace KillableSpitters;

[BepInPlugin(Name, "KillableSpitters", Version)]
[BepInProcess("GTFO.exe")]
[BepInDependency("dev.gtfomodding.gtfo-api")]
[BepInDependency("Amor.AmorLib", ">=1.2.2")]
[BepInDependency(EWCCompat.PluginGuid, BepInDependency.DependencyFlags.SoftDependency)]
public class Plugin : BasePlugin
{
    public const string Version = "1.2.0";

    public const string Name = "the_tavern-KillableSpitters";

    public static ManualLogSource Logger { get; private set; } = new("KillableSpitters");

    /// <summary>Spitter health. Only the host's value is used in multiplayer.</summary>
    public static float Config_SpitterHealth { get; set; }

    /// <summary>
    /// Seconds a foamed spitter stays frozen before it dies or thaws,
    /// depending on <see cref="Config_CfoamKillsSpitters"/>. Host's value is used.
    /// </summary>
    public static float Config_SpitterFreezeDuration { get; set; }

    /// <summary>
    /// Whether C-foam kills spitters (no infection pop). Off keeps vanilla
    /// freeze-only behaviour. Host's value is used.
    /// </summary>
    public static bool Config_CfoamKillsSpitters { get; set; }

    public override void Load()
    {
        Logger = Log;

        var spitterHealth = Config.Bind(
            new ConfigDefinition("General", "SpitterHealth"),
            30.0f,
            new ConfigDescription("Health pool for killable spitters. Values below 1.0 are " +
                                  "raised to 1.0. Only the lobby host's value applies."));

        var spitterFreezeDuration = Config.Bind(
            new ConfigDefinition("C-Foam", "SpitterFreezeDuration"),
            0.7f,
            new ConfigDescription("How many seconds a C-foamed spitter stays frozen before it " +
                                  "dies if CfoamKillsSpitters is on, otherwise before it thaws back " +
                                  "to normal. Only the lobby host's value applies to the kill timing.\n" +
                                  "Note: Base GTFO freezes spitters for 240 seconds."));

        var cfoamKillsSpitters = Config.Bind(
            new ConfigDefinition("C-Foam", "CfoamKillsSpitters"),
            true,
            new ConfigDescription("Whether C-foam kills spitters. Off keeps the vanilla freeze-only " +
                                  "behavior. Only the lobby host's value applies."));

        Config_SpitterHealth = spitterHealth.Value;
        Config_SpitterFreezeDuration = spitterFreezeDuration.Value;
        Config_CfoamKillsSpitters = cfoamKillsSpitters.Value;

        if (Config_SpitterHealth < 1f)
            Logger.LogWarning(
                $"SpitterHealth {Config_SpitterHealth} is below the minimum of 1.0 and will " +
                "be raised to 1.0");

        Config.Save();

        GameDataAPI.OnGameDataInitialized += SpitterKillManager.Setup;

        // Logs whether the ICF assumption behind the bullet damage patch holds.
        Patch_SpitterDamage.LogDamageForwarderFoldState();

        // Not a Harmony patch because of ICF, see Fix_SpitterHealthRel.
        Fix_SpitterHealthRel.Install();

        // Apply patches
        var harmony = new Harmony(Name);
        harmony.PatchAll();

        // Does nothing if EWC isn't installed
        EWCCompat.Init(harmony);
    }
}
