using System.Runtime.InteropServices;

namespace KillableSpitters.Events;

/// <summary>
/// Host broadcast of a spitter's health so everyone sees the same damage glow.
/// Cosmetic only, so it goes on GameNonCritical and can't hold up damage or
/// death messages. Late joiners see the default glow until the next hit.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct SpitterHealthEvent
{
    public ushort SpitterIndex { get; set; }

    /// <summary>Remaining health fraction, 0..1.</summary>
    public float HealthRel { get; set; }
}
