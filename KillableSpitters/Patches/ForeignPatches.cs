using System.Reflection;
using HarmonyLib;

namespace KillableSpitters.Patches;

/// <summary>
/// Checks whether another mod has patched a method. The crash finalizers only kick in
/// when one has, so we don't hide unrelated exceptions.
/// </summary>
internal static class ForeignPatches
{
    /// <summary>
    /// True if someone other than us patches <paramref name="original"/>. Returns true if the check fails.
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
