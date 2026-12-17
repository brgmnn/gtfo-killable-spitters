using System.Runtime.InteropServices;

namespace KillableSpitters.Patches.Spitters;

/// <summary>
/// Dead-spitter bitmask for one shard, synced with an AmorLib StateReplicator
/// (also covers late joiners). AmorLib payloads max out at 256 bytes, so
/// indices are split across SpitterKillManager.SHARD_COUNT shards.
/// Size is 1 + 240 = 241 bytes.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct SpitterDeathState
{
    public const int MaskBytes = 240;

    /// <summary>1920 spitters per shard.</summary>
    public const int SpittersPerShard = MaskBytes * 8;

    /// <summary>Set at creation, only used as a debugging check.</summary>
    public byte ShardIndex;

    private fixed byte _deadBits[MaskBytes];

    /// <summary>Spitter index to (shard, index within shard).</summary>
    public static (int shard, int local) MapIndex(ushort spitterIndex)
        => (spitterIndex / SpittersPerShard, spitterIndex % SpittersPerShard);

    // Can't be readonly, fixed buffers can't be pinned in readonly members.
    public void SetDead(int localIndex)
    {
        if (localIndex < 0 || localIndex >= SpittersPerShard)
            return;

        fixed (byte* bits = _deadBits)
            bits[localIndex >> 3] |= (byte)(1 << (localIndex & 7));
    }

    /// <summary>Raw mask byte, for diffing old and new state.</summary>
    public byte GetMaskByte(int byteIndex)
    {
        if (byteIndex < 0 || byteIndex >= MaskBytes)
            return 0;

        fixed (byte* bits = _deadBits)
            return bits[byteIndex];
    }
}
