using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace KillableSpitters.Patches;

/// <summary>
/// Same null GetBaseAgent() deref as Fix_SpitterGlueCollisionCrash, but in DoorEnemyFixUpdated
/// (MinePatches.Pre_Detection) and ToolBugFix (Mines/DetectionPatches.Pre_Detection) when a mine
/// laser hits a spitter. With DEFU it isn't fatal, but it logs every host FixedUpdate while the beam
/// is on a spitter.
///
/// Fix_SpitterMineTrigger can't stop this because HarmonyX runs every prefix even after one returns
/// false. The finalizer swallows the NRE only when another mod patches UpdateDetection and the beam
/// hits a spitter.
///
/// Limitation: with DEFU/ToolBugFix installed, a spitter blocking the beam also hides enemies behind
/// it. The mine still never fires on the spitter. Detection only runs on the host.
/// </summary>
[HarmonyPatch]
internal static class Fix_SpitterMineDetectionCrash
{
    private const string LogTag = "SpitterMineDetectionCrash";

    // Log once, it would otherwise fire every FixedUpdate
    private static bool _logged;

    // Only the positive answer is cached, see Fix_SpitterGlueCollisionCrash
    private static bool _foreignPatchSeen;

    [HarmonyPatch(typeof(MineDeployerInstance_Detect_Laser),
        nameof(MineDeployerInstance_Detect_Laser.UpdateDetection))]
    [HarmonyFinalizer]
    public static Exception? Finalize_UpdateDetection(
        MineDeployerInstance_Detect_Laser __instance, MethodBase __originalMethod, Exception? __exception)
    {
        if (!(__exception is NullReferenceException))
            return __exception;

        if (!_foreignPatchSeen)
            _foreignPatchSeen = ForeignPatches.Present(__originalMethod, LogTag);
        if (!_foreignPatchSeen)
            return __exception;

        if (!BeamHitsSpitter(__instance))
            return __exception;

        if (!_logged)
        {
            _logged = true;
            Plugin.Logger.LogWarning(
                $"[{LogTag}] Suppressed a NullReferenceException from another mod's " +
                "MineDeployerInstance_Detect_Laser.UpdateDetection prefix on a mine laser hitting a " +
                "spitter (e.g. DoorEnemyFixUpdated, ToolBugFix). That patch expects a regular enemy; " +
                "spitters aren't one, so KillableSpitters handles it to keep mines working.");
        }

        return null; // swallow
    }

    /// <summary>
    /// Redoes the beam spherecast and checks if the nearest hit is a spitter. If that throws the
    /// mine itself is broken (m_lineRendererAlign can be null), so the original exception is kept.
    /// </summary>
    private static bool BeamHitsSpitter(MineDeployerInstance_Detect_Laser instance)
    {
        try
        {
            var align = instance.m_lineRendererAlign;
            return Physics.SphereCast(align.position, Fix_SpitterMineTrigger.BeamRadius, align.forward,
                       out var hit, instance.m_maxLineDistance, instance.m_scanMask)
                   && SpitterColliders.IsSpitter(hit.collider);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
