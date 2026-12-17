using System.Runtime.CompilerServices;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;

namespace KillableSpitters.Patches.Compat;

/// <summary>
/// Applies the ExtraWeaponCustomization (EWC) compat patches when EWC is loaded.
/// EWC skips spitters in its own damage code. Projectiles/DoT are already
/// handled by Fix_SpitterHealthRel; explosions and foam need patches here.
///
/// Gotchas:
///  - The EWC patch classes have no [HarmonyPatch] attributes so PatchAll()
///    never loads EWC types. Keep EWC types out of this class's signatures.
///  - Each patch is applied in its own try/catch so an EWC update only breaks
///    that feature. Tested with EWC 4.12.0 and 4.12.6.
/// </summary>
internal static class EWCCompat
{
    internal const string PluginGuid = "Dinorush.ExtraWeaponCustomization";

    internal static void Init(Harmony harmony)
    {
        if (!IL2CPPChainloader.Instance.Plugins.TryGetValue(PluginGuid, out var pluginInfo))
        {
            Plugin.Logger.LogDebug("[EWCCompat] ExtraWeaponCustomization not present, compat patches skipped");
            return;
        }

        Plugin.Logger.LogInfo(
            $"[EWCCompat] ExtraWeaponCustomization {pluginInfo.Metadata.Version} detected, applying compat patches");

        TryApply(harmony, "explosion", Fix_EWCExplosion.Apply);
        TryApply(harmony, "foam", Fix_EWCFoam.Apply);
    }

    private static void TryApply(Harmony harmony, string name, Action<Harmony> apply)
    {
        try
        {
            ApplyIsolated(harmony, apply);
            Plugin.Logger.LogDebug($"[EWCCompat] {name} compat patch applied");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning(
                $"[EWCCompat] {name} compat patch failed (EWC version mismatch?), that feature stays " +
                $"EWC-default for spitters: {ex}");
        }
    }

    // Keeps the JIT of the EWC-typed Apply inside the caller's try/catch.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ApplyIsolated(Harmony harmony, Action<Harmony> apply) => apply(harmony);
}
