using Enemies;
using GameData;
using HarmonyLib;
using UnityEngine;

namespace KillableSpitters.Patches;

/// <summary>
/// Stops spitters from blinding sentries that use legacy detection
/// (ArchetypeDataBlock.Sentry_LegacyEnemyDetection).
/// SentryGunInstance_Detection.CheckForTargetLegacy returns on the first
/// damageable in the cone with GetHealthRel() > 0, even if it has no agent.
/// Once Fix_SpitterHealthRel gives spitters health, a visible spitter makes it
/// return null and stop scanning, so the sentry never sees enemies near it.
///
/// The prefix reimplements the scan, but agent-less damageables are skipped
/// instead of ending it. For health-0 damageables it matches vanilla, so it's
/// safe whether or not the GetHealthRel redirect installed. The method has a
/// real body, so no ICF risk.
///
/// The non-legacy CheckForTarget only walks EnemyAgents and needs no fix. The
/// scan only reads physics and sends nothing, so no netcode is needed.
/// </summary>
[HarmonyPatch]
internal static class Fix_SpitterSentryTarget
{
    // Vanilla's extra line-of-sight probe offsets (up and left of the target).
    private const float LosProbeOffset = 0.4f;

    // Set if the patch throws; we then use vanilla for good.
    private static bool _broken;

    [HarmonyPatch(typeof(SentryGunInstance_Detection),
        nameof(SentryGunInstance_Detection.CheckForTargetLegacy))]
    [HarmonyPrefix]
    public static bool Pre_CheckForTargetLegacy(
        ArchetypeDataBlock archetypeData, Transform detectionSource, ref EnemyAgent? __result)
    {
        if (_broken)
            return true;

        try
        {
            __result = CheckForTargetSkippingSpitters(archetypeData, detectionSource);
            return false;
        }
        catch (Exception ex)
        {
            _broken = true;
            Plugin.Logger.LogError(
                $"[SpitterSentryTarget] Legacy detection patch failed, reverting to vanilla behavior: {ex}");
            return true;
        }
    }

    /// <summary>
    /// Vanilla CheckForTargetLegacy, but spitters are skipped instead of ending the scan.
    /// </summary>
    private static EnemyAgent? CheckForTargetSkippingSpitters(
        ArchetypeDataBlock archetypeData, Transform detectionSource)
    {
        var forward = detectionSource.forward;
        var origin = detectionSource.position;

        var colliders = Physics.OverlapSphere(
            origin, archetypeData.Sentry_DetectionMaxRange, LayerManager.MASK_SENTRYGUN_DETECTION_TARGETS);

        for (var i = 0; i < colliders.Length; i++)
        {
            var targetPos = colliders[i].transform.position;

            if (Vector3.Angle(forward, targetPos - origin) >= archetypeData.Sentry_DetectionMaxAngle)
                continue;

            if (Physics.Linecast(origin, targetPos, LayerManager.MASK_SENTRYGUN_DETECTION_BLOCKERS)
                || Physics.Linecast(origin, targetPos + Vector3.up * LosProbeOffset,
                    LayerManager.MASK_SENTRYGUN_DETECTION_BLOCKERS)
                || Physics.Linecast(origin, targetPos + Vector3.left * LosProbeOffset,
                    LayerManager.MASK_SENTRYGUN_DETECTION_BLOCKERS))
            {
                continue;
            }

            var damageable = colliders[i].GetComponent<IDamageable>();
            if (damageable == null)
                continue;

            if (damageable.GetHealthRel() <= 0f)
                continue;

            // Only change from vanilla: it returns here even with a null agent.
            var enemy = damageable.GetBaseAgent()?.TryCast<EnemyAgent>();
            if (enemy == null)
                continue;

            if ((enemy.RequireTagForDetection || archetypeData.Sentry_FireTagOnly) && !enemy.IsTagged)
                continue;

            return enemy;
        }

        return null;
    }
}
