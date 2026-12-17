using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;

namespace KillableSpitters.Patches.Spitters;

/// <summary>
/// Thin Harmony taps and guards for killable spitters. The logic lives in
/// SpitterKillManager. Every patch falls back to vanilla on error.
///
/// All damage (bullets, melee, fire, explosions, modded weapons calling
/// IDamageable directly) ends up in InfectionSpitter.OnIncomingDamage, so
/// that is where we tap it. It only fires on the client that dealt the
/// damage, which matches the shooter-reports-to-host netcode. Proximity
/// self-pops go straight to SendExplode and deal no damage.
///
/// ICF warning: do not patch the InfectionSpitterDamage forwarders
/// (BulletDamage, MeleeDamage, FireDamage, ExplosionDamage). They share one
/// trivial body, so IL2CPP folds them into a single native function. A
/// detour built from one signature then gets called with another's
/// arguments and crashes the game (this was the original melee CTD).
/// The same goes for any one-line forwarder or empty method such as
/// PushDamage/FallDamage. LogDamageForwarderFoldState checks the fold at
/// startup.
///
/// The interop assembly exposes InfectionSpitter's private members as
/// public. Don't confuse global::InfectionSpitterDamage (the component) with
/// the packet struct InfectionSpitter.InfectionSpitterDamage.
/// </summary>
[HarmonyPatch]
internal static class Patch_SpitterDamage
{
    /// <summary>
    /// Reports damage to the host health pool and pops the spitter on every
    /// hit. dam is already the final value (falloff etc. applied upstream).
    ///
    /// Vanilla has a 5s cooldown between damage pops; we drop it so sustained
    /// fire keeps popping until the spitter dies. DoExplode's m_isExploding
    /// guard limits it to one pop per wind-up. Damage is reported after the
    /// pop starts so a killing blow's pop can be adopted as the death pop.
    /// </summary>
    [HarmonyPatch(typeof(InfectionSpitter), nameof(InfectionSpitter.OnIncomingDamage))]
    [HarmonyPrefix]
    public static bool Pre_OnIncomingDamage(InfectionSpitter __instance, float dam)
    {
        try
        {
            // Can't be killed: run vanilla with its cooldown, otherwise it
            // would pop forever.
            if (SpitterKillManager.IsBroken || __instance.m_spitterIndex >= SpitterKillManager.SpitterCapacity)
                return true;

            // Dead/dying spitters must not take damage or trigger further pops.
            if (SpitterKillManager.IsDeadOrDying(__instance.m_spitterIndex))
                return false;

            // Pop already winding up. Don't resend it, but the hit still counts.
            if (__instance.m_isExploding)
            {
                SpitterKillManager.ReportDamage(__instance, dam);
                return false;
            }

            // Vanilla pop minus the 5s m_damageExplodeTimer gate.
            if (__instance.m_currentState == InfectionSpitter.eSpitterState.Retracted)
                __instance.SendSlowExplode();
            else
                __instance.SendExplode();

            SpitterKillManager.ReportDamage(__instance, dam);

            return false;
        }
        catch (Exception ex)
        {
            SpitterKillManager.Break(ex);
            return true;
        }
    }

    /// <summary>
    /// C-foam kill tap. DoGetGlued runs on every peer for both the local and
    /// packet glue paths, so the host gets a clean "became glued" event.
    /// </summary>
    [HarmonyPatch(typeof(InfectionSpitter), nameof(InfectionSpitter.DoGetGlued))]
    [HarmonyPostfix]
    public static void Post_DoGetGlued(InfectionSpitter __instance)
    {
        SpitterKillManager.OnSpitterGlued(__instance);
    }

    /// <summary>
    /// Stops glue on a dying spitter, where the retract would fight the death
    /// pop. Guarded here rather than on OnIncomingGlue, which is a one-line
    /// forwarder (ICF risk).
    /// </summary>
    [HarmonyPatch(typeof(InfectionSpitter), nameof(InfectionSpitter.DoGetGlued))]
    [HarmonyPrefix]
    public static bool Pre_DoGetGlued(InfectionSpitter __instance)
    {
        try
        {
            return !SpitterKillManager.IsDeadOrDying(__instance.m_spitterIndex);
        }
        catch (Exception ex)
        {
            SpitterKillManager.Break(ex);
            return true;
        }
    }

    /// <summary>
    /// Drops stale explode/glue packets for dead or dying spitters.
    /// </summary>
    [HarmonyPatch(typeof(InfectionSpitter), nameof(InfectionSpitter.ReceiveDamage))]
    [HarmonyPrefix]
    public static bool Pre_ReceiveDamage(InfectionSpitter.InfectionSpitterDamage data)
    {
        try
        {
            return !SpitterKillManager.IsDeadOrDying(data.spitterIndex);
        }
        catch (Exception ex)
        {
            SpitterKillManager.Break(ex);
            return true;
        }
    }

    /// <summary>
    /// Watches for the death pop finishing. The component stays enabled during
    /// the death sequence. If this patch ever breaks, the deadline fallback in
    /// SpitterKillManager.ShouldBlockManagerUpdate still finalizes the spitter.
    /// </summary>
    [HarmonyPatch(typeof(InfectionSpitter), nameof(InfectionSpitter.Update))]
    [HarmonyPostfix]
    public static void Post_Update(InfectionSpitter __instance)
    {
        SpitterKillManager.OnSpitterUpdatePostfix(__instance);
    }

    /// <summary>
    /// Logs whether the four damage forwarders are still folded into one
    /// native function (expected). Diagnostic only.
    /// </summary>
    internal static void LogDamageForwarderFoldState()
    {
        try
        {
            string[] forwarders = { "BulletDamage", "MeleeDamage", "FireDamage", "ExplosionDamage" };
            var codePtrs = new Dictionary<string, IntPtr>();

            // Prefix-match the 'NativeMethodInfoPtr_<Name>_<Sig>_0' fields so
            // a signature change doesn't break the lookup.
            foreach (var field in typeof(global::InfectionSpitterDamage)
                         .GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
            {
                if (field.FieldType != typeof(IntPtr))
                    continue;

                var name = Array.Find(forwarders,
                    f => field.Name.StartsWith($"NativeMethodInfoPtr_{f}_", StringComparison.Ordinal));
                if (name == null)
                    continue;

                var methodInfoPtr = (IntPtr)field.GetValue(null)!;
                if (methodInfoPtr != IntPtr.Zero)
                    // methodPointer is the first field of Il2CppMethodInfo.
                    codePtrs[name] = Marshal.ReadIntPtr(methodInfoPtr);
            }

            if (codePtrs.Count < forwarders.Length)
            {
                Plugin.Logger.LogWarning(
                    $"[SpitterKill] Damage-forwarder fold check incomplete ({codePtrs.Count}/{forwarders.Length} resolved)");
                return;
            }

            if (codePtrs.Values.Distinct().Count() == 1)
            {
                Plugin.Logger.LogDebug(
                    "[SpitterKill] InfectionSpitterDamage damage forwarders share one native body " +
                    $"(ICF-folded at 0x{codePtrs["BulletDamage"]:X}, expected — none of them is patched)");
            }
            else
            {
                Plugin.Logger.LogWarning(
                    "[SpitterKill] Damage forwarders are NOT folded on this build — the ICF assumption " +
                    "that keeps them unpatchable no longer holds (the tap is on OnIncomingDamage, but the " +
                    "house rule against patching a forwarder still stands): "
                    + string.Join(", ", codePtrs.Select(kv => $"{kv.Key}=0x{kv.Value:X}")));
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"[SpitterKill] Damage-forwarder fold check failed (diagnostic only): {ex.Message}");
        }
    }
}
