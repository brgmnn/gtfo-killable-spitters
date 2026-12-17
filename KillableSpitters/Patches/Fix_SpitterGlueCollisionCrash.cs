using System.Reflection;
using HarmonyLib;

namespace KillableSpitters.Patches;

/// <summary>
/// Neutralizes a hard crash that occurs when a C-Foam / glue-mine blob collides with a spitter while
/// a downstream mod postfixes GlueGunProjectile.CollisionCheck. A spitter's damageable
/// InfectionSpitterDamage is an IGlueTarget whose GlueTargetEnemyAgent and GetBaseAgent() are
/// hardcoded null (decompile InfectionSpitterDamage.cs:126 and :53) because a spitter is not an
/// EnemyAgent; DoorEnemyFixUpdated (GluePatches.Post_Collision) and ToolBugFix
/// (Foam/CollisionPatches.Post_Collision, the same code, only applied when DoorEnemyFixUpdated is
/// absent) dereference that without a guard and throw a NullReferenceException. A hard crash was
/// reported with KillableSpitters + DoorEnemyFixUpdated once foaming spitters became worthwhile;
/// the NRE alone is not what kills the game (the same unguarded deref in DoorEnemyFixUpdated's mine
/// prefix only logs, see Fix_SpitterMineDetectionCrash), so the exact fatal path is unconfirmed.
/// Swallowing the NRE here keeps the postfix chain from aborting and lets CollisionCheck return
/// vanilla's result, so the glue lands on the spitter normally.
///
/// Vanilla CollisionCheck (decompile GlueGunProjectile.cs:425-436) is pure physics plus field writes
/// and cannot itself NRE, and KillableSpitters never postfixes it, so a NullReferenceException
/// surfacing here is always a foreign postfix. A Harmony Finalizer wraps the whole patch chain and
/// receives that exception regardless of mod load order; we swallow it only for the spitter case and
/// re-throw anything else unchanged. The real fix belongs upstream (a null check on the agent).
///
/// Armed only when needed: the suppression checks once (lazily, on the first NRE, by which time
/// every plugin has loaded) whether any OTHER mod actually has a Harmony patch on CollisionCheck.
/// With none present an NRE here is something genuinely new and is surfaced unchanged rather than
/// hidden behind this workaround.
///
/// CollisionCheck has a large, unique body (not an ICF-foldable forwarder), so patching it is safe
/// per the mod's identical-code-folding rule.
///
/// There is deliberately no _broken kill-switch here: the finalizer already fails safe in both
/// directions (re-throw foreign exceptions, suppress the spitter case), and disabling it on an
/// error would reintroduce the crash it exists to prevent.
/// </summary>
[HarmonyPatch]
internal static class Fix_SpitterGlueCollisionCrash
{
    /// <summary>One-time log so a repeatedly-firing suppression doesn't spam the console.</summary>
    private static bool _logged;

    /// <summary>One-time log for the conservative fallback when the collider probe itself fails.</summary>
    private static bool _loggedProbeFailure;

    /// <summary>Set once a foreign patch on CollisionCheck has been seen. Only the positive result is
    /// cached: a "none" answer is re-checked on the next NRE so a patch applied later (a mod that
    /// patches lazily) can never be missed and leave a spitter NRE to crash the game.</summary>
    private static bool _foreignPatchSeen;

    [HarmonyPatch(typeof(GlueGunProjectile), nameof(GlueGunProjectile.CollisionCheck))]
    [HarmonyFinalizer]
    public static Exception? Finalize_CollisionCheck(
        GlueGunProjectile __instance, MethodBase __originalMethod, Exception? __exception)
    {
        // Pass through the no-exception path and anything that isn't the class we neutralize.
        if (!(__exception is NullReferenceException))
            return __exception;

        // Nobody else patches CollisionCheck: this NRE isn't the known foreign-postfix bug, and
        // vanilla can't throw it, so it must surface — never hide an unknown crash.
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
            hitSpitter = true; // field unreadable: prefer suppressing over letting the game crash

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
            return __exception; // an NRE on a non-spitter glue collision isn't ours — preserve it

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
