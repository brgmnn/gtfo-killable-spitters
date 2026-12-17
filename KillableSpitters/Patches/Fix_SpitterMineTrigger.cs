using HarmonyLib;
using UnityEngine;

namespace KillableSpitters.Patches;

/// <summary>
/// Stops spitters from triggering mines. All mine types share
/// MineDeployerInstance_Detect_Laser, which fires as soon as the nearest hit on
/// the beam is on the EnemyDamagable layer. Spitter colliders are on that layer,
/// so a mine pointed at a spitter goes off in the player's face when placed.
///
/// If the nearest hit is a spitter, we look past it. If a real enemy is on the
/// beam before a wall, vanilla triggers as normal (and the blast still hurts the
/// spitter). If only spitters are on the beam, we skip the trigger and just
/// update the laser length.
///
/// We look past rather than just ignoring the nearest spitter because enemies
/// often cross the beam behind the spitter, and the mine should still fire.
///
/// Detection only runs on the host, so no netcode is needed. UpdateDetection
/// has a real body, so it's safe from ICF.
///
/// We use the same single-hit Physics.SphereCast the game uses, stepping past
/// each spitter. SphereCast ignores colliders it starts inside, so it can't
/// re-hit the same spitter.
///
/// See MineDeployerInstance_Detect_Laser in the decompile.
/// </summary>
[HarmonyPatch]
internal static class Fix_SpitterMineTrigger
{
    // Same radius vanilla UpdateDetection uses.
    internal const float BeamRadius = 0.1f;

    // Safety cap on spitters stepped over per beam. Real beams hit one or two at most.
    private const int MaxLookPastSteps = 8;

    // Set if the patch throws; we then use vanilla for good.
    private static bool _broken;

    [HarmonyPatch(typeof(MineDeployerInstance_Detect_Laser),
        nameof(MineDeployerInstance_Detect_Laser.UpdateDetection))]
    [HarmonyPrefix]
    public static bool Pre_UpdateDetection(MineDeployerInstance_Detect_Laser __instance)
    {
        if (_broken)
            return true;

        try
        {
            // Vanilla returns early for other modes.
            var mode = __instance.m_core.Mode;
            if (mode != eStickyMineMode.Explode && mode != eStickyMineMode.Alarm)
                return true;

            if (__instance.m_maxLineDistance <= 0f)
                return true;

            var align = __instance.m_lineRendererAlign;
            var origin = align.position;
            var dir = align.forward;
            var maxDist = __instance.m_maxLineDistance;
            var scanMask = __instance.m_scanMask;
            var enemyMask = __instance.m_enemyMask;

            // Same nearest-hit probe as vanilla.
            if (!Physics.SphereCast(origin, BeamRadius, dir, out var nearest, maxDist, scanMask))
                return true;                                    // clear beam, vanilla
            if (!IsOnMask(nearest.collider, enemyMask))
                return true;                                    // wall nearest, vanilla (no trigger)
            if (!SpitterColliders.IsSpitter(nearest.collider))
                return true;                                    // real enemy nearest, vanilla triggers

            // Nearest hit is a spitter. Look past it for a real enemy before a wall.
            if (HasNonSpitterEnemy(origin, dir, maxDist, scanMask, enemyMask))
                return true;                                    // real enemy on the beam, let vanilla trigger

            // Only spitters on the beam. Don't trigger, but set the laser length like vanilla
            // does for a non-triggering hit.
            if (nearest.distance != __instance.DetectionRange)
                __instance.UpdateDetectionRange(nearest.distance);
            return false;
        }
        catch (Exception ex)
        {
            _broken = true;
            Plugin.Logger.LogError(
                $"[SpitterMineTrigger] Detection patch failed, reverting to vanilla behavior: {ex}");
            return true;
        }
    }

    /// <summary>
    /// Walks the beam past spitters and returns true if a real enemy is hit before a wall.
    /// </summary>
    private static bool HasNonSpitterEnemy(
        Vector3 origin, Vector3 dir, float remaining, int scanMask, LayerMask enemyMask)
    {
        for (var step = 0; step < MaxLookPastSteps && remaining > 0.01f; step++)
        {
            if (!Physics.SphereCast(origin, BeamRadius, dir, out var hit, remaining, scanMask))
                return false;                                   // nothing more on the beam
            if (!IsOnMask(hit.collider, enemyMask))
                return false;                                   // wall, everything past it is blocked
            if (!SpitterColliders.IsSpitter(hit.collider))
                return true;                                    // a real enemy is on the beam

            // Spitter: step just past it and cast again. If the new start is inside a thick
            // collider, SphereCast ignores it, so we always make progress.
            var advance = hit.distance + 0.2f;
            origin += dir * advance;
            remaining -= advance;
        }

        return false;
    }

    private static bool IsOnMask(Collider collider, LayerMask mask)
        => collider != null && (mask.value & (1 << collider.gameObject.layer)) != 0;
}
