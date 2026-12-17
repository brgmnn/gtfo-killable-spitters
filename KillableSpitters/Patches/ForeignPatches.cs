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
                ? $"[{logTag}] {original.Name} is patched by {string.Join(", ", owners)}, " +
                  "suppressing spitter NREs"
                : $"[{logTag}] {original.Name} isn't patched by another mod, not suppressing");
            return present;
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning(
                $"[{logTag}] Couldn't check {original.Name} patches, suppressing spitter NREs " +
                $"anyway: {ex.Message}");
            return true;
        }
    }
}
