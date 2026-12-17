using AIGraph;
using AK;
using HarmonyLib;
using Player;
using SNetwork;
using UnityEngine;

namespace KillableSpitters.Patches;

/// <summary>
/// Stops bot teammates from waking and exploding spitters. Vanilla
/// InfectionSpitter.ManagerUpdate loops over all players with no bot check.
///
/// IL2CPP can't use transpilers, so the prefix reimplements the whole method.
/// Differences from vanilla:
/// 1. Bots are skipped.
/// 2. No cap at 4 players, so spitters react to slots 5+ with LobbyExpansion.
/// 3. Coverage is read by PlayerSlotIndex, not list position, since that's how
///    PlayerCoverageSystem writes it. The bounds check also covers the case
///    where LobbyExpansion didn't expand the coverage arrays.
///
/// Explosions are host-only, so on clients this only affects cosmetic state.
///
/// Dead spitters are blocked at the top via ShouldBlockManagerUpdate.
/// StaticUpdateManager keeps ticking them even when inactive, and editing its
/// IL2CPP list isn't safe. The check runs before _broken so dead spitters stay
/// inert even after falling back to vanilla.
/// </summary>
[HarmonyPatch]
internal static class Fix_SpitterBotAggro
{
    // Set if the reimplementation throws; we then use vanilla for good.
    private static bool _broken;

    [HarmonyPatch(typeof(InfectionSpitter), nameof(InfectionSpitter.ManagerUpdate))]
    [HarmonyPrefix]
    public static bool Pre_ManagerUpdate(
        InfectionSpitter __instance,
        AIG_CourseNode courseNode,
        ref bool __result)
    {
        // Dead/dying spitters must not tick or explode. This also drives the
        // fallback finalize deadline for dying spitters.
        if (Spitters.SpitterKillManager.ShouldBlockManagerUpdate(__instance))
        {
            __result = false;
            return false;
        }

        if (_broken)
            return true;

        try
        {
            __result = ManagerUpdateNoBots(__instance, courseNode);
            return false;
        }
        catch (Exception ex)
        {
            _broken = true;
            Plugin.Logger.LogError($"[SpitterBotAggro] Reimplementation failed, reverting to vanilla behavior: {ex}");
            return true;
        }
    }

    /// <summary>
    /// Port of InfectionSpitter.ManagerUpdate with bots skipped. Local names
    /// match the decompile to make diffing after game updates easier.
    /// </summary>
    private static bool ManagerUpdateNoBots(InfectionSpitter s, AIG_CourseNode courseNode)
    {
        var localDelta = Clock.Time - s.m_lastUpdate;
        s.m_lastUpdate = Clock.Time;
        s.m_freezeTime = s.m_lastUpdate + 30f;

        var flag1 = false;
        var flag2 = s.m_currentState == InfectionSpitter.eSpitterState.Retracted;
        var flag3 = false;
        var num2 = 8.5f;
        var num3 = 0.0f;

        var coverage = courseNode.m_playerCoverage.m_coverageDatas;

        foreach (var playerAgent in PlayerManager.PlayerAgentsInLevel)
        {
            // Bots are invisible to spitters
            if (playerAgent?.Owner == null || playerAgent.Owner.IsBot)
                continue;

            // Coverage is indexed by slot. The bounds check replaces vanilla's cap of 4.
            var slot = playerAgent.PlayerSlotIndex;

            if (slot < 0 || slot >= coverage.Length)
                continue;

            if (coverage[slot].m_nodeDistanceUnblocked < 2 && playerAgent.Alive)
            {
                flag1 = true;
                var vector3 = playerAgent.EyePosition - s.m_position;
                var magnitude = vector3.magnitude;
                vector3.Normalize();
                var num5 = 0.0f;
                var flag4 = false;

                if (playerAgent.HasDetectionMod(out var distance) && magnitude < distance)
                {
                    num5 = playerAgent.GetDetectionMod(vector3, magnitude);
                    flag4 = num5 > 1f / 1000f;
                }

                var flag5 = !flag2 && magnitude < num2;

                // Precedence matches vanilla IL: flag5 | (flag4 && dot && !linecast)
                if (flag5 | flag4
                    && Vector3.Dot(s.m_fwd, vector3) >= -0.5f
                    && !Physics.Linecast(s.m_position, playerAgent.EyePosition, LayerManager.MASK_WORLD))
                {
                    if (flag5)
                    {
                        num3 = playerAgent.Locomotion.HorizontalVelocity.magnitude;
                        num2 = magnitude;
                        flag3 = true;
                    }
                    s.m_lightMeasure += num5 * localDelta * 5f;
                }
            }
        }

        if (s.m_lightMeasure > 0.5f)
        {
            if (s.m_currentState != InfectionSpitter.eSpitterState.Retracted)
            {
                s.TryPlaySound(EVENTS.INFECTION_SPITTER_SCARED, false, 1f);
                s.SetTimedRetract(30f, s.m_lightRetractSpeed);
            }
            else if (s.m_stayInTimer < 30f)
                s.m_stayInTimer = 30f;
        }

        if (s.m_currentState == InfectionSpitter.eSpitterState.Retracted)
        {
            s.m_timeToExplode = 3f;
            s.StopPurring();
            s.m_stayInTimer -= localDelta;

            if (s.m_stayInTimer < 0f)
            {
                s.m_stayInTimer = 0f;
                s.m_currentState = InfectionSpitter.eSpitterState.Woke;
            }
            else if (s.m_stayInTimer < 1f)
                s.TryPlaySound(EVENTS.INFECTION_SPITTER_PRIMED, true, 2f);
        }
        else if (flag3)
        {
            if (!s.m_isSoundOut)
            {
                s.TryPlaySound(EVENTS.INFECTION_SPITTER_OUT, true, 1f);
                s.m_isSoundOut = true;
            }
            if (num2 < 6f)
            {
                var num6 = 1f - num2 / 6f;
                var num7 = num3 > 5f ? 3f : 1f;
                s.m_timeToExplode -= localDelta * (num6 * num6 * 6.5f) * num7;
                s.UpdateTargetingRetraction();

                if (!s.m_purrLoopPlaying)
                {
                    s.TryPlaySound(EVENTS.INFECTION_SPITTER_PURR_LOOP, false, 1f);
                    s.m_purrLoopPlaying = true;
                }
                if (SNet.IsMaster && !s.m_isExploding && (num2 < 1f || s.m_timeToExplode <= 0f))
                    s.SendExplode();
            }
            else
                s.RestoreTargetTimer(localDelta);

            s.m_currentState = InfectionSpitter.eSpitterState.Woke;
        }
        else
        {
            s.RestoreTargetTimer(localDelta);
            if (s.m_currentState != InfectionSpitter.eSpitterState.Frozen)
            {
                if (s.m_hasReachedTarget && s.m_targetRetract > 0.99f)
                {
                    s.enabled = false;
                    s.m_currentState = InfectionSpitter.eSpitterState.Frozen;
                    s.CleanupSound();
                }
                else
                {
                    if (s.m_isSoundOut)
                    {
                        s.m_isSoundOut = false;
                        s.TryPlaySound(EVENTS.INFECTION_SPITTER_IN, true, 1f);
                    }

                    s.SetRetractTarget(0.5f, s.m_retractSpeed);
                }
            }
        }

        s.m_lightMeasure = Mathf.Clamp01(s.m_lightMeasure - localDelta * 0.25f);

        return flag1;
    }
}
