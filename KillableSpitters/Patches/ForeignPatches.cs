using System.Reflection;
using HarmonyLib;

namespace KillableSpitters.Patches;

/// <summary>
/// Detects Harmony patches other mods placed on a method. Used by the crash finalizers, which only
/// arm when a foreign patch exists so an unrelated vanilla exception is never hidden.
/// </summary>
internal static class ForeignPatches
{
    /// <summary>
    /// True when a Harmony patch owned by anyone but this mod sits on <paramref name="original"/>.
    /// If the inspection itself fails, answers true (arm conservatively). Never throws.
    /// </summary>
    internal static bool Present(MethodBase original, string logTag)
    {
        try
        {
            var owners = Harmony.GetPatchInfo(original)?.Owners
                ?.Where(owner => owner != Plugin.Name)
                .ToList() ?? new List<string>();

            var present = owners.Count > 0;
            Plugin.Logger.LogDebug(present
                ? $"[{logTag}] Foreign {original.Name} patch owner(s): {string.Join(", ", owners)} — " +
                  "spitter NRE suppression armed"
                : $"[{logTag}] No foreign {original.Name} patch — spitter NRE suppression disarmed");
            return present;
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning(
                $"[{logTag}] Could not inspect {original.Name} patches, arming the suppression " +
                $"conservatively: {ex.Message}");
            return true;
        }
    }
}
