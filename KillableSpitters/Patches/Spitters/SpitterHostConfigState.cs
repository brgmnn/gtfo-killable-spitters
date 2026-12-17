using System.Runtime.InteropServices;

namespace KillableSpitters.Patches.Spitters;

/// <summary>
/// The host's C-foam settings, sent to every peer once per level using
/// replicator ID SpitterKillManager.CONFIG_REPLICATOR_ID.
///
/// Every peer runs the freeze timer locally, so they all need the host's
/// values. If a peer used its own config, vanilla could thaw the spitter
/// (at m_stayInTimer &lt; 5) before the death arrives, and that peer would
/// see an infection pop. Until the state arrives, peers leave glue vanilla.
///
/// The flags are bytes because Marshal.SizeOf (used by AmorLib) treats bool as 4 bytes.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct SpitterHostConfigState
{
    private byte _published;

    private byte _cfoamKills;

    /// <summary>Freeze seconds before death or thaw. Finite and &gt;= 0.</summary>
    public float FreezeDuration;

    /// <summary>True once the host's state has arrived.</summary>
    public readonly bool IsPublished => _published != 0;

    public readonly bool CfoamKills => _cfoamKills != 0;

    /// <summary>This process's config, for the host to publish.</summary>
    public static SpitterHostConfigState FromHostConfig()
    {
        var freeze = Plugin.Config_SpitterFreezeDuration;

        return new SpitterHostConfigState
        {
            _published = 1,
            _cfoamKills = Plugin.Config_CfoamKillsSpitters ? (byte)1 : (byte)0,
            FreezeDuration = float.IsFinite(freeze) ? Math.Max(0f, freeze) : 0f,
        };
    }
}
