using EWC.CustomWeapon.Properties.Effects;
using EWC.CustomWeapon.Properties.Effects.Hit.Explosion;
using HarmonyLib;
using KillableSpitters.Patches.Spitters;
using UnityEngine;

namespace KillableSpitters.Patches.Compat;

/// <summary>
/// Makes EWC explosions damage spitters. EWC's ExplosionManager.DoExplosionDamage
/// only looks for EnemyAgents and players, so spitter colliders are never found.
///
/// The postfix finds spitter colliders in the blast radius and calls the
/// vanilla ExplosionDamage on them, so damage goes through
/// InfectionSpitter.OnIncomingDamage like any vanilla explosion. Damage copies
/// EWC's falloff maths (ExplosionManager.SendExplosionDamage) but not EWC's
/// per-shot stat mods. Uses the same line-of-sight check as vanilla explosions.
///
/// DoExplosionDamage runs once, on the shooter's client, so the usual
/// shooter-reports-to-host flow works unchanged.
/// </summary>
internal static class Fix_EWCExplosion
{
    // Set if the postfix throws, disables it for the session
    private static bool _broken;

    private static bool _applied;

    internal static void Apply(Harmony harmony)
    {
        if (_applied)
            return;

        var target = AccessTools.Method(typeof(ExplosionManager), "DoExplosionDamage")
            ?? throw new MissingMethodException("EWC ExplosionManager.DoExplosionDamage not found");

        harmony.Patch(target,
            postfix: new HarmonyMethod(typeof(Fix_EWCExplosion), nameof(Post_DoExplosionDamage)));

        _applied = true;
    }

    // Harmony matches parameters by name, so this keeps working if EWC adds
    // more (4.13 has six) as long as these names stay.
    public static void Post_DoExplosionDamage(
        Vector3 position, float falloffMod, Explosive explosiveBase, float triggerAmt)
    {
        if (_broken)
            return;

        try
        {
            // Same early-outs as the original
            var radius = explosiveBase.Radius;
            if (radius <= 0f)
                return;

            var maxDamage = explosiveBase.MaxDamage;
            var minDamage = explosiveBase.MinDamage;
            if (maxDamage == 0f && minDamage == 0f)
                return;

            var colliders = Physics.OverlapSphere(position, radius, LayerManager.MASK_EXPLOSION_TARGETS);
            HashSet<IntPtr>? hitSpitters = null;

            for (var i = 0; i < colliders.Length; i++)
            {
                var collider = colliders[i];

                if (!SpitterColliders.TryGetDamage(collider, out var damageable))
                    continue;

                // A spitter has several colliders, only damage it once.
                hitSpitters ??= new HashSet<IntPtr>();
                if (!hitSpitters.Add(damageable.Pointer))
                    continue;

                var spitter = damageable.m_spitter;
                if (spitter == null || SpitterKillManager.IsDeadOrDying(spitter.m_spitterIndex))
                    continue;

                var point = collider.bounds.ClosestPoint(position);
                if (Physics.Linecast(position, point, LayerManager.MASK_EXPLOSION_BLOCKERS))
                    continue;

                var damage = MapInverted(
                    Vector3.Distance(position, point),
                    explosiveBase.InnerRadius, radius, maxDamage, minDamage, explosiveBase.Exponent);
                // Same scaling EWC applies to enemies, minus its stat mods.
                damage *= triggerAmt * falloffMod;

                if (damage <= 0f)
                    continue;

                damageable.ExplosionDamage(damage, position, Vector3.zero);
            }
        }
        catch (Exception ex)
        {
            _broken = true;
            Plugin.Logger.LogError(
                $"[EWCExplosion] Explosion sweep failed, EWC explosions no longer damage spitters: {ex}");
        }
    }

    // Copy of EWC's NumExtensions.MapInverted so we don't depend on EWC internals.
    private static float MapInverted(
        float distance, float innerRadius, float radius, float maxDamage, float minDamage, float exponent)
    {
        if (innerRadius == radius)
            return distance < innerRadius ? maxDamage : minDamage;

        var range = radius - innerRadius;
        var t = Math.Clamp(distance - innerRadius, 0f, range);

        if (exponent != 1f)
            return (float)Math.Pow((range - t) / range, exponent) * (maxDamage - minDamage) + minDamage;

        return (range - t) / range * (maxDamage - minDamage) + minDamage;
    }
}
