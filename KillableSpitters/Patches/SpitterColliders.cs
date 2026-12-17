using UnityEngine;

namespace KillableSpitters.Patches;

/// <summary>
/// Helpers to get a spitter from a hit collider.
/// </summary>
internal static class SpitterColliders
{
    /// <summary>
    /// Gets the InfectionSpitterDamage on the collider, falling back to ColliderMaterial.Damageable.
    /// </summary>
    internal static bool TryGetDamage(Collider collider, out InfectionSpitterDamage damage)
    {
        damage = null!;

        if (collider == null)
            return false;

        damage = collider.GetComponent<InfectionSpitterDamage>();
        if (damage != null)
            return true;

        var damageable = collider.GetComponent<ColliderMaterial>()?.Damageable;
        if (damageable != null)
            damage = damageable.TryCast<InfectionSpitterDamage>()!;

        return damage != null;
    }

    /// <summary>True if the collider belongs to a spitter.</summary>
    internal static bool IsSpitter(Collider collider) => TryGetDamage(collider, out _);
}
