using EWC.CustomWeapon.Enums;
using EWC.CustomWeapon.Properties.Effects;
using EWC.CustomWeapon.Properties.Shared.Triggers;
using EWC.CustomWeapon.WeaponContext.Contexts.Base;
using HarmonyLib;
using KillableSpitters.Patches.Spitters;

namespace KillableSpitters.Patches.Compat;

/// <summary>
/// Makes EWC foam glue spitters. EWC doesn't use GlueGunProjectile, and its
/// Foam effect blacklists DamageType.Object (what a spitter hit counts as)
/// because its enemy code hard-casts Dam_EnemyDamageLimb.
///
///  - Foam ctor postfix: removes Object from the blacklist so spitter hits
///    reach TriggerApply. Other Object hits (locks, doors) are still skipped
///    by the original.
///  - TriggerApply prefix: calls InfectionSpitter.OnIncomingGlue() for spitter
///    hits, same as a C-foam hit. Any amount of foam fully glues a spitter.
///
/// TriggerApply is patched first so a half-applied patch can't leave the
/// blacklist relaxed with nothing handling it.
/// </summary>
internal static class Fix_EWCFoam
{
    // Set if a patch throws, disables both for the session
    private static bool _broken;

    private static bool _applied;

    internal static void Apply(Harmony harmony)
    {
        if (_applied)
            return;

        var triggerApply = AccessTools.Method(typeof(Foam), nameof(Foam.TriggerApply))
            ?? throw new MissingMethodException("EWC Foam.TriggerApply not found");
        var ctor = AccessTools.Constructor(typeof(Foam), Type.EmptyTypes)
            ?? throw new MissingMethodException("EWC Foam constructor not found");

        // Resolve the private field now so a rename fails here, not mid-game.
        _ = Cache.BlacklistType;

        harmony.Patch(triggerApply, prefix: new HarmonyMethod(typeof(Fix_EWCFoam), nameof(Pre_TriggerApply)));
        harmony.Patch(ctor, postfix: new HarmonyMethod(typeof(Fix_EWCFoam), nameof(Post_FoamCtor)));

        _applied = true;
    }

    // Lazy so EWC types only load when EWC is present
    private static class Cache
    {
        internal static readonly AccessTools.FieldRef<Effect, DamageType> BlacklistType =
            AccessTools.FieldRefAccess<Effect, DamageType>("_blacklistType");
    }

    public static void Post_FoamCtor(Foam __instance)
    {
        if (_broken)
            return;

        try
        {
            Cache.BlacklistType(__instance) &= ~DamageType.Object;

            // The default trigger was already set up in the ctor, so clear it there too.
            var coordinator = __instance.Trigger;
            if (coordinator == null)
                return;

            foreach (var trigger in coordinator.Activate.Triggers)
            {
                if (trigger is IDamageTypeTrigger typeTrigger)
                    typeTrigger.BlacklistType &= ~DamageType.Object;
            }
        }
        catch (Exception ex)
        {
            _broken = true;
            Plugin.Logger.LogError(
                $"[EWCFoam] Blacklist relax failed, EWC foam no longer affects spitters: {ex}");
        }
    }

    public static void Pre_TriggerApply(Foam __instance, List<TriggerContext> triggerList)
    {
        if (_broken)
            return;

        try
        {
            HashSet<IntPtr>? gluedSpitters = null;

            foreach (var tContext in triggerList)
            {
                if (tContext.context is not WeaponHitDamageableContextBase damContext)
                    continue;

                if ((damContext.DamageType & DamageType.Object) == 0)
                    continue;

                var damageable = damContext.Damageable?.TryCast<InfectionSpitterDamage>();
                if (damageable == null)
                    continue;

                // Several hits can land on one spitter. Glue it once, since each
                // call sends a network packet and plays a sound.
                gluedSpitters ??= new HashSet<IntPtr>();
                if (!gluedSpitters.Add(damageable.Pointer))
                    continue;

                var spitter = damageable.m_spitter;
                if (spitter == null || SpitterKillManager.IsDeadOrDying(spitter.m_spitterIndex))
                    continue;

                // Any foam at all fully freezes a spitter
                var sizeMod = tContext.triggerAmt * (__instance.IgnoreFalloff ? 1f : damContext.Falloff);
                if (Math.Max(__instance.Amount, __instance.BubbleAmount) * sizeMod <= 0f)
                    continue;

                spitter.OnIncomingGlue();
            }
        }
        catch (Exception ex)
        {
            _broken = true;
            Plugin.Logger.LogError(
                $"[EWCFoam] Spitter foam apply failed, EWC foam no longer affects spitters: {ex}");
        }
    }
}
