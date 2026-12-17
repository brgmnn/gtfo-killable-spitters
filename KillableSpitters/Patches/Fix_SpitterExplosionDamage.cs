using HarmonyLib;

namespace KillableSpitters.Patches;

/// <summary>
/// Makes explosions (mines, grenades, anything using DamageUtil.DoExplosionDamage)
/// damage spitters.
///
/// DoExplosionDamage_Capsule aims a line-of-sight raycast and distance falloff
/// at IDamageable.DamageTargetPos. InfectionSpitterDamage never sets that, so
/// it stays at world origin. The raycast hits something else and the spitter's
/// ExplosionDamage is never called. Bullets and melee don't use
/// DamageTargetPos, which is why only explosions were affected.
///
/// This postfix sets DamageTargetPos to m_damage.transform.position in
/// AssignCourseNode. Spitters never move, so setting it once is enough. The
/// collider and m_damage share a GameObject, so that's the collider position.
///
/// We patch AssignCourseNode rather than the trivial get_DamageTargetPos getter
/// because of ICF. The setter is private in the game but public in
/// Il2CppInterop, so direct assignment works.
/// </summary>
[HarmonyPatch]
internal static class Fix_SpitterExplosionDamage
{
    // Set if the patch throws; we then use vanilla for good.
    private static bool _broken;

    [HarmonyPatch(typeof(InfectionSpitter), nameof(InfectionSpitter.AssignCourseNode))]
    [HarmonyPostfix]
    public static void Post_AssignCourseNode(InfectionSpitter __instance)
    {
        if (_broken)
            return;

        try
        {
            var dam = __instance.m_damage;
            if (dam == null)
                return;

            // The game leaves this at Vector3.zero.
            dam.DamageTargetPos = dam.transform.position;
        }
        catch (Exception ex)
        {
            _broken = true;
            Plugin.Logger.LogError(
                $"[SpitterExplosionDamage] Failed to set DamageTargetPos; explosions will not " +
                $"damage spitters: {ex}");
        }
    }
}
