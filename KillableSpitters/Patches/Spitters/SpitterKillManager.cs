using AmorLib.Networking.StateReplicators;
using KillableSpitters.Events;
using GTFO.API;
using GTFO.API.Resources;
using Il2CppInterop.Runtime;
using SNetwork;

namespace KillableSpitters.Patches.Spitters;

/// <summary>
/// Makes InfectionSpitters killable. Vanilla spitters have no health:
/// InfectionSpitter.OnIncomingDamage just pops them and ignores the damage.
/// This class keeps a host-side health pool per spitter, fed from the
/// OnIncomingDamage prefix in Patch_SpitterDamage. When a pool empties the
/// host marks the spitter dead, every peer plays one final explosion, and the
/// spitter is deactivated for good.
///
/// Identity: spitters are keyed by m_spitterIndex, which comes from seeded
/// level-gen and matches on every peer. Dead spitters are deactivated but
/// never removed from s_allSpitters, or every later index would shift.
///
/// Network: clients send damage reports to the host on a reliable channel
/// (OnIncomingDamage only fires on the client that hit). Deaths go out through
/// a fixed set of AmorLib StateReplicators holding a dead bitmask, which also
/// covers late joiners and checkpoint recall (a recall can clear bits, which
/// revives spitters).
///
/// Config: the host's values decide health and deaths. The host also
/// publishes its C-foam settings (SpitterHostConfigState) because the freeze
/// runs locally on every peer. Until that arrives, glue stays vanilla.
///
/// Death sequence: the killing blow always gives exactly one final pop,
/// either by adopting a pop in progress or just finished, or by calling
/// DoExplode. A C-foamed spitter skips the pop and only gets the death burst.
/// The model is hidden on the same frame as the burst; deactivation follows
/// after a grace period, with a hard deadline as fallback.
///
/// Failure mode: any unexpected exception sets _broken and the mod falls back
/// to vanilla on this peer. Host migration isn't handled: replicated deaths
/// stay, health pools reset.
/// </summary>
public static class SpitterKillManager
{
    private const string DamageEventName = "killable_spitters_damage";

    // Host-to-all health fraction broadcast, drives the damage glow.
    private const string HealthEventName = "killable_spitters_health";

    // Replicator IDs are BASE + shard. "KSPT".
    private const uint REPLICATOR_BASE_ID = 0x4B535054;

    // Fixed so every peer creates the same replicators without knowing the
    // spitter count. 7680 spitters; the biggest generated level uses ~2800.
    private const int SHARD_COUNT = 4;

    public const int SpitterCapacity = SHARD_COUNT * SpitterDeathState.SpittersPerShard;

    // Host C-foam config replicator, right after the death shards.
    private const uint CONFIG_REPLICATOR_ID = REPLICATOR_BASE_ID + SHARD_COUNT;

    // Wait after the death pop before deactivating, so FX and audio finish.
    private const float FinalizeGraceSeconds = 1.5f;

    // Force finalize this long after the kill, even if the pop never ends.
    private const float FinalizeDeadlineSeconds = 5f;

    // A death this soon after a pop reuses that pop instead of popping again.
    private const float PopAdoptWindowSeconds = 1.5f;

    // Host-side cap per reported hit, against garbage data. Still enough to
    // one-shot a default-health spitter.
    private const float MaxReportedDamagePerHit = 100f;

    // Set on any unexpected exception; everything falls back to vanilla.
    private static bool _broken;

    private static bool _setupDone;
    private static bool _warnedCapacity;

    // Host only. Remaining health; no entry means full health.
    private static readonly Dictionary<ushort, float> _healthByIndex = new();

    // All peers. Health fraction from the host's broadcasts, for visuals only.
    private static readonly Dictionary<ushort, float> _healthRel = new();

    // Dead or dying spitters. Mirrors the replicated bitmask; patches check this.
    private static readonly HashSet<ushort> _dead = new();

    // Finalize time per dying spitter. float.MaxValue while the pop winds up.
    private static readonly Dictionary<ushort, float> _dyingFinalizeAt = new();

    private static readonly Dictionary<ushort, float> _dyingDeadline = new();

    private static readonly HashSet<ushort> _finalized = new();

    // Seen mid-pop by the Update postfix, to detect when the pop ends.
    private static readonly HashSet<ushort> _explodingNow = new();

    // When each spitter's last pop finished, for KillSpitter case (b). A real
    // timestamp because guessing from m_stayInTimer/m_isGlued gets glued
    // spitters and unticked nodes wrong.
    private static readonly Dictionary<ushort, float> _lastPopCompletedAt = new();

    // Live deaths whose SpitterDeathFx burst hasn't played yet.
    private static readonly HashSet<ushort> _pendingDeathFx = new();

    // Dying spitters whose model was hidden at the death burst.
    private static readonly HashSet<ushort> _modelHidden = new();

    // Host only. When each spitter was first foamed; re-foams don't reset it.
    private static readonly Dictionary<ushort, float> _gluedAt = new();

    // InfectionSpitterDamage pointer to spitter index, for Fix_SpitterHealthRel,
    // which can't call into il2cpp. Boehm GC doesn't move objects, so the
    // pointers are stable for the level.
    private static readonly Dictionary<IntPtr, ushort> _damagePtrToIndex = new();

    private static readonly StateReplicator<SpitterDeathState>?[] _replicators =
        new StateReplicator<SpitterDeathState>?[SHARD_COUNT];

    private static readonly SpitterDeathState[] _currentStates = new SpitterDeathState[SHARD_COUNT];

    // Kept so we can unsubscribe.
    private static readonly Action<SpitterDeathState, SpitterDeathState, bool>?[] _handlers =
        new Action<SpitterDeathState, SpitterDeathState, bool>?[SHARD_COUNT];

    private static StateReplicator<SpitterHostConfigState>? _configReplicator;

    private static Action<SpitterHostConfigState, SpitterHostConfigState, bool>? _configHandler;

    // The host's C-foam settings. Default (unpublished) means vanilla glue.
    private static SpitterHostConfigState _hostConfig;

    /// <summary>
    /// Called on game data init. Event registration is fine this early, but
    /// replicators need the network ready, so they're made at OnBuildDone.
    /// </summary>
    public static void Setup()
    {
        if (_setupDone)
            return;
        _setupDone = true;

        NetworkAPI.RegisterEvent<SpitterDamageEvent>(DamageEventName, OnDamageEventReceived);
        NetworkAPI.RegisterEvent<SpitterHealthEvent>(HealthEventName, OnHealthEventReceived);

        LevelAPI.OnBuildDone += OnBuildDone;
        LevelAPI.OnLevelCleanup += OnLevelCleanup;
        LevelAPI.OnEnterLevel += ReconcileDeadSpitters;
    }

    #region Patch entry points

    /// <summary>
    /// True after Break. Patches that replace a vanilla method must check this
    /// and run the original instead.
    /// </summary>
    public static bool IsBroken => _broken;

    /// <summary>True when the spitter is dead or dying.</summary>
    public static bool IsDeadOrDying(ushort spitterIndex)
        => _dead.Count != 0 && _dead.Contains(spitterIndex);

    /// <summary>
    /// Called from the OnIncomingDamage prefix for any damage type. The host
    /// applies it directly; clients send it to the host.
    /// </summary>
    public static void ReportDamage(InfectionSpitter spitter, float dam)
    {
        if (_broken || spitter == null)
            return;

        if (float.IsNaN(dam) || dam <= 0f)
            return;

        var index = spitter.m_spitterIndex;

        if (IsDeadOrDying(index))
            return;

        if (index >= SpitterCapacity)
        {
            WarnCapacityOnce(index);
            return;
        }

        if (SNet.IsMaster)
        {
            AccumulateDamage(index, Math.Min(dam, MaxReportedDamagePerHit));
            return;
        }

        // Client: send to the host, who owns the health pools.
        if (!SNet.HasMaster)
            return;

        NetworkAPI.InvokeEvent(
            DamageEventName,
            new SpitterDamageEvent { SpitterIndex = index, Damage = dam },
            SNet.Master,
            SNet_ChannelType.GameOrderCritical);
    }

    /// <summary>
    /// Health fraction for Fix_SpitterHealthRel. Runs from a native thunk, so
    /// no allocations and no calls into il2cpp. Returns the vanilla 0 for
    /// unknown or dead spitters. Live ones never go below 0.01 so they can't
    /// read as dead.
    /// </summary>
    internal static float GetHealthRelForDamagePtr(IntPtr damagePtr)
    {
        if (_broken || _damagePtrToIndex.Count == 0)
            return 0f;

        if (!_damagePtrToIndex.TryGetValue(damagePtr, out var index))
            return 0f;

        if (index >= SpitterCapacity || IsDeadOrDying(index))
            return 0f;

        if (_healthByIndex.TryGetValue(index, out var health))
            return Math.Clamp(health / Math.Max(1f, Plugin.Config_SpitterHealth), 0.01f, 1f);

        if (_healthRel.TryGetValue(index, out var rel))
            return Math.Clamp(rel, 0.01f, 1f);

        return 1f;
    }

    /// <summary>
    /// Called from Fix_SpitterBotAggro. Dead spitters must not tick, and
    /// ManagerUpdate runs even on inactive GameObjects. Also a backup
    /// finalize driver in case the Update postfix stops firing.
    /// </summary>
    public static bool ShouldBlockManagerUpdate(InfectionSpitter spitter)
    {
        if (_broken)
            return false;

        try
        {
            if (spitter == null)
                return false;

            var index = spitter.m_spitterIndex;

            // A spitter foamed while already frozen may have Update disabled
            // (see InfectionSpitter.SetRetractTarget), so tick the clock here too.
            TickGlueKill(index);

            if (_dead.Count == 0 || !_dead.Contains(index))
                return false;

            if (_dyingFinalizeAt.TryGetValue(index, out var finalizeAt))
            {
                var deadline = _dyingDeadline.TryGetValue(index, out var d) ? d : float.MaxValue;

                if (Clock.Time >= deadline
                    || (finalizeAt != float.MaxValue && Clock.Time >= finalizeAt))
                {
                    FinalizeSpitter(index, spitter);
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            Break(ex);
            return false;
        }
    }

    /// <summary>
    /// Called from the Update postfix. Tracks pop ends, drives the visuals and
    /// finalizes dying spitters after the grace period.
    /// </summary>
    public static void OnSpitterUpdatePostfix(InfectionSpitter spitter)
    {
        if (_broken || spitter == null)
            return;

        try
        {
            var index = spitter.m_spitterIndex;

            // The spitter that popped keeps updating for a while, so this
            // reliably drives the tint restores.
            SpitterVisuals.TickRestores();

            // Track pop ends for KillSpitter case (b).
            if (spitter.m_isExploding)
            {
                _explodingNow.Add(index);

                // Replace vanilla's green wind-up glow: red for death,
                // damage-tinted otherwise.
                if (_dyingFinalizeAt.ContainsKey(index))
                    SpitterVisuals.ApplyDeathRamp(spitter);
                else if (_healthRel.TryGetValue(index, out var rel))
                    SpitterVisuals.ApplyDamageRamp(spitter, rel);
            }
            else if (_explodingNow.Remove(index))
            {
                _lastPopCompletedAt[index] = Clock.Time;

                if (_dyingFinalizeAt.ContainsKey(index))
                {
                    // The death pop fired earlier in this Update. Tint it red
                    // and play the death burst and hide the model with it.
                    SpitterVisuals.TintPop(index, spitter, SpitterVisuals.DeathPopColor,
                        recolorLiveParticles: false, untilFinalize: true);

                    if (_pendingDeathFx.Remove(index))
                    {
                        SpitterDeathFx.PlayAt(spitter.m_position);
                        HideSpitterModel(index, spitter);
                    }
                }
                else if (_healthRel.TryGetValue(index, out var rel))
                {
                    // Normal pop: tint it by damage and re-apply the body tint
                    // vanilla just reset.
                    SpitterVisuals.TintPop(index, spitter, SpitterVisuals.GetPopColor(rel),
                        recolorLiveParticles: false, untilFinalize: false);
                    SpitterVisuals.ApplyDamageTint(spitter, rel);
                }
            }

            TickGlueKill(index);

            if (_dyingFinalizeAt.Count == 0)
                return;

            if (!_dyingFinalizeAt.TryGetValue(index, out var finalizeAt))
                return;

            var deadline = _dyingDeadline.TryGetValue(index, out var d) ? d : float.MaxValue;

            if (finalizeAt == float.MaxValue)
            {
                if (!spitter.m_isExploding)
                {
                    // Pop finished. Deactivate after the grace period.
                    _dyingFinalizeAt[index] = Clock.Time + FinalizeGraceSeconds;
                }
                else if (Clock.Time >= deadline)
                {
                    FinalizeSpitter(index, spitter);
                }

                return;
            }

            if (Clock.Time >= finalizeAt || Clock.Time >= deadline)
                FinalizeSpitter(index, spitter);
        }
        catch (Exception ex)
        {
            Break(ex);
        }
    }

    /// <summary>
    /// Called from the DoGetGlued postfix on every peer. If C-foam kills, the
    /// host starts the kill clock. Otherwise every peer shortens the vanilla
    /// 240s freeze to the host's duration.
    /// </summary>
    public static void OnSpitterGlued(InfectionSpitter spitter)
    {
        if (_broken || spitter == null)
            return;

        try
        {
            var index = spitter.m_spitterIndex;

            if (index >= SpitterCapacity)
            {
                WarnCapacityOnce(index);
                return;
            }

            if (IsDeadOrDying(index))
                return;

            // Use the host's config, not ours, or peers disagree on whether
            // the spitter thaws or dies silently.
            if (!_hostConfig.IsPublished)
                return; // no host config yet: vanilla glue

            if (_hostConfig.CfoamKills)
            {
                // Leave m_stayInTimer at the vanilla 240 on every peer. If it
                // drops below 5, Update clears m_isGlued and the kill loses
                // its pop-less foam death (KillSpitter case (c)).
                if (SNet.IsMaster)
                    _gluedAt.TryAdd(index, Clock.Time);
            }
            else
            {
                // No kill: the freeze is a local timer, so shorten it here.
                spitter.m_stayInTimer = _hostConfig.FreezeDuration;
            }
        }
        catch (Exception ex)
        {
            Break(ex);
        }
    }

    /// <summary>
    /// Host: kills a foamed spitter once it's been frozen long enough. Called
    /// from both Update and ManagerUpdate since Update can be disabled.
    /// Callers handle exceptions.
    /// </summary>
    private static void TickGlueKill(ushort index)
    {
        if (_gluedAt.Count == 0 || !SNet.IsMaster)
            return;

        if (!_gluedAt.TryGetValue(index, out var gluedAt))
            return;

        if (IsDeadOrDying(index))
        {
            _gluedAt.Remove(index);
            return;
        }

        if (Clock.Time - gluedAt < _hostConfig.FreezeDuration)
            return;

        _gluedAt.Remove(index);
        Plugin.Logger.LogDebug($"[SpitterKill] Spitter {index} killed by C-foam (host)");
        HostMarkDead(index);
    }

    /// <summary>Turns the mod off on this peer after an unexpected error.</summary>
    public static void Break(Exception ex)
    {
        if (_broken)
            return;

        _broken = true;
        Plugin.Logger.LogError($"[SpitterKill] Unexpected error, disabling killable spitters locally: {ex}");

        // Pooled FX outlive the level, so don't leave them tinted.
        try
        {
            SpitterVisuals.RestoreAll();
        }
        catch (Exception restoreEx)
        {
            Plugin.Logger.LogWarning($"[SpitterKill] FX restore during Break failed: {restoreEx.Message}");
        }

        // Unhide any models hidden for a death that never finalized.
        try
        {
            foreach (var index in _modelHidden.ToList())
            {
                var spitter = TryGetSpitter(index);
                if (spitter != null)
                    ShowSpitterModel(index, spitter);
            }
            _modelHidden.Clear();
        }
        catch (Exception showEx)
        {
            Plugin.Logger.LogWarning($"[SpitterKill] Model restore during Break failed: {showEx.Message}");
        }
    }

    #endregion

    #region Host health ledger

    // Host: damage report from a client.
    private static void OnDamageEventReceived(ulong senderPlayer, SpitterDamageEvent data)
    {
        if (_broken || !SNet.IsMaster)
            return;

        try
        {
            if (float.IsNaN(data.Damage) || data.Damage <= 0f)
                return;

            if (data.SpitterIndex >= SpitterCapacity)
            {
                WarnCapacityOnce(data.SpitterIndex);
                return;
            }

            AccumulateDamage(data.SpitterIndex, Math.Min(data.Damage, MaxReportedDamagePerHit));
        }
        catch (Exception ex)
        {
            Break(ex);
        }
    }

    // Host only. Applies damage and kills at zero.
    private static void AccumulateDamage(ushort index, float dam)
    {
        if (IsDeadOrDying(index))
            return;

        if (!_healthByIndex.TryGetValue(index, out var health))
            health = Math.Max(1f, Plugin.Config_SpitterHealth);

        health -= dam;

        if (health > 0f)
        {
            _healthByIndex[index] = health;
            BroadcastHealth(index, health);
            return;
        }

        HostMarkDead(index);
    }

    // Host only. Every kill source ends here: replicate the death and apply it.
    private static void HostMarkDead(ushort index)
    {
        _healthByIndex.Remove(index);
        _gluedAt.Remove(index);
        _dead.Add(index);

        var (shard, local) = SpitterDeathState.MapIndex(index);
        _currentStates[shard].SetDead(local);

        var replicator = _replicators[shard];
        if (replicator != null && replicator.IsValid)
        {
            // Also fires our own OnStateChanged. The KillSpitter below is a
            // harmless backup.
            replicator.SetState(_currentStates[shard]);
        }
        else
        {
            Plugin.Logger.LogWarning(
                $"[SpitterKill] Replicator for shard {shard} missing, spitter {index} death is local-only");
        }

        Plugin.Logger.LogDebug($"[SpitterKill] Spitter {index} killed (host)");
        KillSpitter(index, silent: false);
    }

    /// <summary>
    /// Host only: sends the health fraction for the glow. The broadcast doesn't
    /// reach the sender, so the host applies it directly. Uses the
    /// non-critical channel so cosmetic spam can't hold up damage and death
    /// messages.
    /// </summary>
    private static void BroadcastHealth(ushort index, float health)
    {
        var data = new SpitterHealthEvent
        {
            SpitterIndex = index,
            HealthRel = Math.Clamp(health / Math.Max(1f, Plugin.Config_SpitterHealth), 0f, 1f),
        };

        NetworkAPI.InvokeEvent(HealthEventName, data, SNet_ChannelType.GameNonCritical);
        OnHealthEventReceived(0uL, data);
    }

    // All peers: store the fraction and tint the body. If the spitter is mid
    // wind-up, vanilla overwrites it and the pop-end handler reapplies it.
    private static void OnHealthEventReceived(ulong senderPlayer, SpitterHealthEvent data)
    {
        if (_broken)
            return;

        try
        {
            if (float.IsNaN(data.HealthRel))
                return;

            if (data.SpitterIndex >= SpitterCapacity)
            {
                WarnCapacityOnce(data.SpitterIndex);
                return;
            }

            if (IsDeadOrDying(data.SpitterIndex))
                return;

            var healthRel = Math.Clamp(data.HealthRel, 0f, 1f);
            _healthRel[data.SpitterIndex] = healthRel;

            var spitter = TryGetSpitter(data.SpitterIndex);
            if (spitter != null)
                SpitterVisuals.ApplyDamageTint(spitter, healthRel);
        }
        catch (Exception ex)
        {
            Break(ex);
        }
    }

    #endregion

    #region Death application (all peers)

    private static void OnDeathStateChanged(
        int shard, SpitterDeathState oldState, SpitterDeathState newState, bool isRecall)
    {
        if (_broken)
            return;

        try
        {
            _currentStates[shard] = newState;

            for (var i = 0; i < SpitterDeathState.MaskBytes; i++)
            {
                var oldByte = oldState.GetMaskByte(i);
                var newByte = newState.GetMaskByte(i);

                if (oldByte == newByte)
                    continue;

                var set = (byte)(newByte & ~oldByte);
                var cleared = (byte)(oldByte & ~newByte);

                for (var bit = 0; bit < 8; bit++)
                {
                    var index = (ushort)(shard * SpitterDeathState.SpittersPerShard + i * 8 + bit);
                    var mask = 1 << bit;

                    if ((set & mask) != 0)
                    {
                        _dead.Add(index);
                        // Recall (drop-in or checkpoint): no explosion.
                        KillSpitter(index, silent: isRecall);
                    }
                    else if ((cleared & mask) != 0)
                    {
                        // Only a checkpoint recall clears bits.
                        ReviveSpitter(index);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Break(ex);
        }
    }

    /// <summary>
    /// Applies a death locally. A live death gets exactly one burst: reuse a
    /// pop in progress (a) or just finished (b), skip the pop for a foamed
    /// spitter (c), or start one (d). Silent deaths (recall) just deactivate.
    /// </summary>
    private static void KillSpitter(ushort index, bool silent)
    {
        if (_finalized.Contains(index))
            return;

        if (_dyingFinalizeAt.ContainsKey(index) && !silent)
            return;

        _dead.Add(index);

        var spitter = TryGetSpitter(index);
        if (spitter == null)
        {
            // Not built yet. ReconcileDeadSpitters picks it up at OnEnterLevel.
            Plugin.Logger.LogDebug($"[SpitterKill] Spitter {index} not resolvable yet, deferring removal");
            return;
        }

        if (silent)
        {
            FinalizeSpitter(index, spitter);
            return;
        }

        if (spitter.m_isExploding)
        {
            // (a) A pop is winding up. Use it; the burst plays when it ends.
            _dyingFinalizeAt[index] = float.MaxValue;
            _pendingDeathFx.Add(index);
        }
        else if (_lastPopCompletedAt.TryGetValue(index, out var poppedAt)
                 && Clock.Time - poppedAt <= PopAdoptWindowSeconds)
        {
            // (b) A pop just finished, probably from the killing hit. Use it
            // instead of popping twice.
            _dyingFinalizeAt[index] = Clock.Time + FinalizeGraceSeconds;

            // Its particles are probably still in the air, so turn them red.
            SpitterVisuals.TintPop(index, spitter, SpitterVisuals.DeathPopColor,
                recolorLiveParticles: true, untilFinalize: true);
            SpitterDeathFx.PlayAt(spitter.m_position);
            HideSpitterModel(index, spitter);
        }
        else if (spitter.m_isGlued)
        {
            // (c) Foamed: no infection pop, just the death burst. m_isGlued is
            // synced by vanilla, so every peer takes this branch.
            SpitterDeathFx.PlayAt(spitter.m_position);
            HideSpitterModel(index, spitter);
            _dyingFinalizeAt[index] = Clock.Time + FinalizeGraceSeconds;
        }
        else
        {
            // (d) No pop yet, e.g. the vanilla explode packet hasn't arrived.
            // Start one, like vanilla SendSlowExplode does.
            spitter.DoExplode(
                spitter.m_currentState == InfectionSpitter.eSpitterState.Retracted ? 0.5f : 1f);
            _dyingFinalizeAt[index] = float.MaxValue;
            _pendingDeathFx.Add(index);
        }

        _dyingDeadline[index] = Clock.Time + FinalizeDeadlineSeconds;
    }

    // Hides the model at the death burst. The GameObject stays active because
    // its Update drives finalization. The damage proxy goes too, so it can't
    // block shots.
    private static void HideSpitterModel(ushort index, InfectionSpitter spitter)
        => SetModelVisible(index, spitter, visible: false);

    // Used on checkpoint revive and Break.
    private static void ShowSpitterModel(ushort index, InfectionSpitter spitter)
        => SetModelVisible(index, spitter, visible: true);

    // Runs on pop frames, where the IL2CPP GC can collect a wrapper before it's
    // pinned (ObjectCollectedException, see SpitterVisuals). Each part is
    // guarded on its own: a glitch for one frame beats a Break.
    private static void SetModelVisible(ushort index, InfectionSpitter spitter, bool visible)
    {
        if (visible)
            _modelHidden.Remove(index);
        else
            _modelHidden.Add(index);

        try
        {
            if (spitter.m_renderer != null)
                spitter.m_renderer.enabled = visible;
        }
        catch (ObjectCollectedException)
        {
            // GC race, skip.
        }

        try
        {
            if (spitter.m_light != null)
                spitter.m_light.enabled = visible;
        }
        catch (ObjectCollectedException)
        {
            // GC race, skip.
        }

        try
        {
            if (spitter.m_damage != null && spitter.m_damage.gameObject != spitter.gameObject)
                spitter.m_damage.gameObject.SetActive(visible);
        }
        catch (ObjectCollectedException)
        {
            // GC race, skip.
        }
    }

    // Deactivates a dead spitter and does the sound cleanup the vanilla Frozen
    // state would have. It stays in s_allSpitters and in its update node;
    // editing m_staticUpdateOwners isn't safe, so the ManagerUpdate gate
    // blocks ticks instead.
    private static void FinalizeSpitter(ushort index, InfectionSpitter spitter)
    {
        if (!_finalized.Add(index))
            return;

        _dyingFinalizeAt.Remove(index);
        _dyingDeadline.Remove(index);
        _explodingNow.Remove(index);
        _lastPopCompletedAt.Remove(index);
        _modelHidden.Remove(index);
        _healthRel.Remove(index);

        // Every death path ends here. Pooled FX outlive the level, so untint.
        SpitterVisuals.RestoreForSpitter(index);

        spitter.CleanupSound();

        // No wind-up light to release in the current build; m_fx is pooled
        // and returned at level teardown.

        // Deadline hit before the pop ended: still play the burst.
        if (_pendingDeathFx.Remove(index))
            SpitterDeathFx.PlayAt(spitter.m_position);

        spitter.enabled = false;
        spitter.gameObject.SetActive(false);

        if (spitter.m_damage != null && spitter.m_damage.gameObject != spitter.gameObject)
            spitter.m_damage.gameObject.SetActive(false);

        Plugin.Logger.LogDebug($"[SpitterKill] Spitter {index} removed");
    }

    // Undoes a death after a checkpoint recall. The spitter comes back at full
    // health and wakes up through ManagerUpdate.
    private static void ReviveSpitter(ushort index)
    {
        _dead.Remove(index);
        _finalized.Remove(index);
        _dyingFinalizeAt.Remove(index);
        _dyingDeadline.Remove(index);
        _explodingNow.Remove(index);
        _lastPopCompletedAt.Remove(index);
        _pendingDeathFx.Remove(index);
        _healthByIndex.Remove(index);
        _healthRel.Remove(index);
        _gluedAt.Remove(index);
        SpitterVisuals.RestoreForSpitter(index);

        var spitter = TryGetSpitter(index);
        if (spitter == null)
            return;

        spitter.gameObject.SetActive(true);

        // Always, since the model may have been hidden at the death burst.
        ShowSpitterModel(index, spitter);

        // Clear the leftover death/damage tint.
        SpitterVisuals.ResetBodyGlow(spitter);

        Plugin.Logger.LogDebug($"[SpitterKill] Spitter {index} revived (checkpoint recall)");
    }

    // Finalize dead spitters that a recall reported before they existed.
    private static void ReconcileDeadSpitters()
    {
        if (_broken || _dead.Count == 0)
            return;

        try
        {
            foreach (var index in _dead.ToList())
            {
                if (_finalized.Contains(index) || _dyingFinalizeAt.ContainsKey(index))
                    continue;

                var spitter = TryGetSpitter(index);
                if (spitter != null)
                    FinalizeSpitter(index, spitter);
            }
        }
        catch (Exception ex)
        {
            Break(ex);
        }
    }

    private static InfectionSpitter? TryGetSpitter(ushort index)
    {
        var all = InfectionSpitter.s_allSpitters;

        if (all == null || index >= all.Count)
            return null;

        return all[index];
    }

    #endregion

    #region Level lifecycle

    // Creates the replicators. A late joiner's OnBuildDone runs before their
    // recall arrives, so the handlers are in place in time.
    private static void OnBuildDone()
    {
        if (_broken)
            return;

        try
        {
            UnloadReplicators();
            ClearRuntimeState();

            if (!APIStatus.Network.Ready)
            {
                // Shouldn't happen. Stay vanilla.
                Plugin.Logger.LogError("[SpitterKill] NetworkAPI not ready during OnBuildDone, spitters stay vanilla");
                return;
            }

            for (var i = 0; i < SHARD_COUNT; i++)
            {
                var initial = new SpitterDeathState { ShardIndex = (byte)i };

                var replicator = StateReplicator<SpitterDeathState>.Create(
                    REPLICATOR_BASE_ID + (uint)i,
                    initial,
                    LifeTimeType.Session);

                if (replicator == null)
                {
                    Plugin.Logger.LogError($"[SpitterKill] Failed to create replicator shard {i}");
                    continue;
                }

                _currentStates[i] = initial;

                var shard = i;
                Action<SpitterDeathState, SpitterDeathState, bool> handler =
                    (oldState, newState, isRecall) => OnDeathStateChanged(shard, oldState, newState, isRecall);

                replicator.OnStateChanged += handler;
                _handlers[i] = handler;
                _replicators[i] = replicator;
            }

            CreateConfigReplicator();
            RegisterDamagePointers();

            Plugin.Logger.LogDebug(
                $"[SpitterKill] Ready ({SHARD_COUNT} shards, " +
                $"health={Plugin.Config_SpitterHealth}, IsMaster={SNet.IsMaster})");
        }
        catch (Exception ex)
        {
            Break(ex);
        }
    }

    // Publishes the host's C-foam settings. The host sets its own copy
    // directly so a failed Create doesn't leave it on vanilla glue.
    private static void CreateConfigReplicator()
    {
        var published = SpitterHostConfigState.FromHostConfig();

        if (SNet.IsMaster)
            _hostConfig = published;

        var replicator = StateReplicator<SpitterHostConfigState>.Create(
            CONFIG_REPLICATOR_ID,
            default,
            LifeTimeType.Session);

        if (replicator == null)
        {
            Plugin.Logger.LogError(
                "[SpitterKill] Failed to create the host-config replicator; clients keep vanilla glue");
            return;
        }

        Action<SpitterHostConfigState, SpitterHostConfigState, bool> handler = OnHostConfigChanged;
        replicator.OnStateChanged += handler;
        _configHandler = handler;
        _configReplicator = replicator;

        if (SNet.IsMaster)
            replicator.SetState(published);
    }

    // AmorLib calls this from native code without a try/catch, so an escaping
    // exception would crash the game.
    private static void OnHostConfigChanged(
        SpitterHostConfigState oldState, SpitterHostConfigState newState, bool isRecall)
    {
        if (_broken)
            return;

        try
        {
            if (!newState.IsPublished)
                return; // default state, nothing to apply

            _hostConfig = newState;
            Plugin.Logger.LogDebug(
                $"[SpitterKill] Host C-foam config received (kills={newState.CfoamKills}, " +
                $"freeze={newState.FreezeDuration}s, recall={isRecall})");
        }
        catch (Exception ex)
        {
            Break(ex);
        }
    }

    // Fills _damagePtrToIndex. Spitters only spawn during level build, so the
    // list is complete here.
    private static void RegisterDamagePointers()
    {
        var all = InfectionSpitter.s_allSpitters;
        if (all == null || all.Count == 0)
            return;

        for (var i = 0; i < all.Count; i++)
        {
            var spitter = all[i];
            if (spitter == null || spitter.m_damage == null)
                continue;

            _damagePtrToIndex[spitter.m_damage.Pointer] = spitter.m_spitterIndex;
        }

        Plugin.Logger.LogDebug(
            $"[SpitterKill] Registered {_damagePtrToIndex.Count} spitter damage pointer(s)");

        var first = all[0];
        if (first != null && first.m_damage != null)
            Fix_SpitterHealthRel.LogSmokeCheck(first.m_damage);
    }

    private static void OnLevelCleanup()
    {
        try
        {
            UnloadReplicators();
            ClearRuntimeState();
        }
        catch (Exception ex)
        {
            // Cleanup failures shouldn't disable the feature permanently.
            Plugin.Logger.LogError($"[SpitterKill] Cleanup error: {ex}");
        }
    }

    private static void UnloadReplicators()
    {
        for (var i = 0; i < SHARD_COUNT; i++)
        {
            var replicator = _replicators[i];
            if (replicator == null)
                continue;

            if (_handlers[i] != null)
                replicator.OnStateChanged -= _handlers[i];

            replicator.Unload();
            _replicators[i] = null;
            _handlers[i] = null;
        }

        if (_configReplicator != null)
        {
            if (_configHandler != null)
                _configReplicator.OnStateChanged -= _configHandler;

            _configReplicator.Unload();
            _configReplicator = null;
            _configHandler = null;
        }
    }

    private static void ClearRuntimeState()
    {
        _healthByIndex.Clear();
        _healthRel.Clear();
        _dead.Clear();
        _dyingFinalizeAt.Clear();
        _dyingDeadline.Clear();
        _finalized.Clear();
        _explodingNow.Clear();
        _lastPopCompletedAt.Clear();
        _pendingDeathFx.Clear();
        _modelHidden.Clear();
        _gluedAt.Clear();
        _damagePtrToIndex.Clear();
        _hostConfig = default;
        _warnedCapacity = false;

        // Pooled FX outlive the level, so don't leave a tint behind.
        SpitterVisuals.RestoreAll();

        for (var i = 0; i < SHARD_COUNT; i++)
            _currentStates[i] = new SpitterDeathState { ShardIndex = (byte)i };
    }

    private static void WarnCapacityOnce(ushort index)
    {
        if (_warnedCapacity)
            return;

        _warnedCapacity = true;
        Plugin.Logger.LogWarning(
            $"[SpitterKill] Spitter index {index} exceeds capacity {SpitterCapacity}; " +
            "spitters beyond capacity stay vanilla (unkillable)");
    }

    #endregion
}
