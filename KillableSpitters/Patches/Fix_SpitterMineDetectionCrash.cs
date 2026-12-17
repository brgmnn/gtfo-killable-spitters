using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace KillableSpitters.Patches;

/// <summary>
/// Neutralizes the NullReferenceException DoorEnemyFixUpdated (MinePatches.Pre_Detection) and
/// ToolBugFix (Mines/DetectionPatches.Pre_Detection) throw when a mine laser's nearest hit is a
/// spitter. Both prefixes are a copy of vanilla UpdateDetection that, for any hit on the mine's
/// enemy mask, calls GetBaseAgent() and dereferences agent.Position / agent.CourseNode. A
/// spitter's damage collider sits on that mask, but its InfectionSpitterDamage.GetBaseAgent() is
/// hardcoded null (decompile InfectionSpitterDamage.cs:53). Observed with KillableSpitters 1.2 +
/// DoorEnemyFixUpdated: not fatal, but the NRE is logged on every host FixedUpdate for as long as
/// the beam rests on the spitter.
///
/// Fix_SpitterMineTrigger cannot prevent this: HarmonyX runs every prefix even after one returns
/// false, so the foreign prefix still executes and throws. A finalizer wraps the whole patch chain
/// regardless of load order. It swallows the exception only when another mod patches
/// UpdateDetection and the beam's nearest hit really is a spitter; anything else is re-thrown.
///
/// Limitation: the throw also skips Fix_SpitterMineTrigger's look-past (when the foreign prefix
/// runs first) and vanilla, so while DoorEnemyFixUpdated / ToolBugFix are installed a mine whose
/// beam is blocked by a spitter does not fire at an enemy crossing the beam behind it. The mine
/// never detonates on the spitter itself, which is the outcome that matters.
///
/// Detection only runs on the host (MineDeployerInstance.FixedUpdate gates on SNet.IsMaster).
/// UpdateDetection has a real body, so patching it is safe per the identical-code-folding rule.
/// </summary>
[HarmonyPatch]
internal static class Fix_SpitterMineDetectionCrash
{
    private const string LogTag = "SpitterMineDetectionCrash";

    /// <summary>One-time log: the foreign prefix throws on every FixedUpdate while the beam
    /// stays on a spitter.</summary>
    private static bool _logged;

    /// <summary>Only the positive answer is cached; see Fix_SpitterGlueCollisionCrash.</summary>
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
    /// Re-runs the beam probe every UpdateDetection variant starts with (same frame, same physics
    /// state) and reports whether its nearest hit is a spitter. A probe that throws means the mine
    /// itself is broken (vanilla can leave m_lineRendererAlign null), which is not the spitter case,
    /// so the original exception surfaces.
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
