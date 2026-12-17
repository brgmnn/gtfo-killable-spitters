using System.Runtime.InteropServices;

namespace KillableSpitters.Events;

/// <summary>
/// Damage report sent from the shooter to the host, which tracks spitter health.
/// SpitterIndex is InfectionSpitter.m_spitterIndex, which comes from seeded
/// level generation and so matches on every peer.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct SpitterDamageEvent
{
    public ushort SpitterIndex { get; set; }

    public float Damage { get; set; }
}
