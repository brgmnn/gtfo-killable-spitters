using System.Reflection;
using HarmonyLib;

namespace KillableSpitters.Patches;

/// <summary>
/// Works around a crash when glue hits a spitter with DoorEnemyFixUpdated (GluePatches.Post_Collision)
/// or ToolBugFix (Foam/CollisionPatches.Post_Collision, only applied when DEFU is absent) installed.
/// Both call GetBaseAgent() on whatever the glue hit and dereference it, but
/// InfectionSpitterDamage.GetBaseAgent() is always null.
///
/// A crash was reported with KS + DEFU, but the exact fatal path is unconfirmed: the same NRE in the
/// mine patch only logs (see Fix_SpitterMineDetectionCrash).
///
/// The finalizer swallows the NRE only when another mod patches CollisionCheck and the hit is a
/// spitter, so the glue still lands normally. Anything else is rethrown. The real fix is a null check
/// upstream. There's no _broken kill-switch on purpose, since turning this off would bring the crash back.
/// </summary>
[HarmonyPatch]
internal static class Fix_SpitterGlueCollisionCrash
{
    private static bool _logged;

    private static bool _loggedProbeFailure;

    // Only a positive answer is cached. The check runs lazily on the first NRE, and a "no" is
    // re-checked next time in case a mod patches later.
    private static bool _foreignPatchSeen;

    [HarmonyPatch(typeof(GlueGunProjectile), nameof(GlueGunProjectile.CollisionCheck))]
    [HarmonyFinalizer]
    public static Exception? Finalize_CollisionCheck(
        GlueGunProjectile __instance, MethodBase __originalMethod, Exception? __exception)
    {
        if (!(__exception is NullReferenceException))
            return __exception;

        // Vanilla can't throw here, so with no other patches this is an unknown bug. Let it through.
        if (!_foreignPatchSeen)
            _foreignPatchSeen = ForeignPatches.Present(__originalMethod, "SpitterGlueCollisionCrash");
        if (!_foreignPatchSeen)
            return __exception;

        bool hitSpitter;
        try
        {
            hitSpitter = SpitterColliders.IsSpitter(__instance.m_projLastRayHitCollider);
        }
        catch (Exception ex)
        {
            hitSpitter = true; // can't tell, so suppress rather than risk a crash

            if (!_loggedProbeFailure)
            {
                _loggedProbeFailure = true;
                Plugin.Logger.LogError(
                    "[SpitterGlueCollisionCrash] Could not identify the glue collision target; " +
                    "suppressing this and every later NullReferenceException on " +
                    "GlueGunProjectile.CollisionCheck conservatively — a real crash may be hidden " +
                    $"behind this until the probe works again: {ex}");
            }
        }

        if (!hitSpitter)
            return __exception; // not a spitter, not our problem

        if (!_logged)
        {
            _logged = true;
            Plugin.Logger.LogWarning(
                "[SpitterGlueCollisionCrash] Suppressed a NullReferenceException from another mod's " +
                "GlueGunProjectile.CollisionCheck postfix on a glue-vs-spitter collision (e.g. " +
                "DoorEnemyFixUpdated, ToolBugFix). That patch expects a regular enemy; spitters " +
                "aren't one, so KillableSpitters handles it to keep C-Foam / glue mines working.");
        }

        return null; // swallow
    }
}
