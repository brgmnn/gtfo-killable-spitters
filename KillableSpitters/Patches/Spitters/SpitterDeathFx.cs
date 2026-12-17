using AK;
using Enemies;
using FX_EffectSystem;
using Il2CppInterop.Runtime;
using UnityEngine;

namespace KillableSpitters.Patches.Spitters;

/// <summary>
/// Plays the Flyer's death burst (FXC_FlyerDeath) and FLYER_DIE sound where a
/// spitter dies. Silent removals (recall/reconcile) don't call this.
///
/// The flyer's FX pool only exists once a flyer spawns, so otherwise we take
/// the prefab from the flyer's pre-built enemy prefab (EnemyPrefabManager
/// builds one for every EnemyDataBlock). Pools are keyed by prefab name, so a
/// later flyer reuses the same pool.
///
/// Cosmetic only: errors disable it locally instead of calling
/// SpitterKillManager.Break.
/// </summary>
public static class SpitterDeathFx
{
    // Flyer EnemyDataBlock persistentID.
    private const uint FlyerEnemyId = 42;

    // Pool lookups are keyed by prefab name.
    private const string DeathFxPrefabName = "FXC_FlyerDeath";

    private static bool _broken;

    private static bool _warnedNoPool;

    // Re-resolved when the pool gets destroyed.
    private static FX_Pool? _pool;

    /// <summary>
    /// Plays the death burst and sound on this peer. The sound still plays
    /// if the FX pool can't be found.
    /// </summary>
    public static void PlayAt(Vector3 position)
    {
        if (_broken)
            return;

        try
        {
            CellSound.Post(EVENTS.FLYER_DIE, position);

            var pool = ResolvePool();
            if (pool == null)
            {
                WarnNoPoolOnce();
                return;
            }

            var effect = pool.AquireEffect();
            if (effect == null)
                return;

            // Same call as the vanilla flyer death (ES_HitreactFlyer).
            effect.Play(null, position, Quaternion.identity);
        }
        catch (ObjectCollectedException)
        {
            // IL2CPP GC race (see SpitterVisuals). Skip this burst.
            _pool = null;
        }
        catch (Exception ex)
        {
            _broken = true;
            Plugin.Logger.LogWarning($"[SpitterKill] Spitter death FX disabled: {ex}");
        }
    }

    private static FX_Pool? ResolvePool()
    {
        if (_pool != null)
            return _pool;

        // Exists if a flyer has already spawned.
        _pool = FX_Manager.GetPreloadedEffectPool(DeathFxPrefabName);
        if (_pool != null)
            return _pool;

        var prefab = GetDeathFxPrefab();

        // Older builds kept the prefab in Resources.
        if (prefab == null)
            prefab = Resources.Load<GameObject>(DeathFxPrefabName);

        if (prefab != null)
            _pool = FX_Manager.GetEffectPool(prefab);

        return _pool;
    }

    // Works even in levels without flyers.
    private static GameObject? GetDeathFxPrefab()
    {
        var flyerPrefab = EnemyPrefabManager.GetEnemyPrefab(FlyerEnemyId);
        if (flyerPrefab == null)
            return null;

        var controller = flyerPrefab.GetComponentInChildren<FlyerAnimationController>(true);
        if (controller == null)
            return null;

        return controller.m_deathFX;
    }

    private static void WarnNoPoolOnce()
    {
        if (_warnedNoPool)
            return;

        _warnedNoPool = true;
        Plugin.Logger.LogWarning(
            "[SpitterKill] Could not resolve the flyer death FX pool " +
            "(FXC_FlyerDeath); spitter removals play sound only");
    }
}
