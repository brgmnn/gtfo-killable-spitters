using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace KillableSpitters.Patches.Spitters;

/// <summary>
/// Damage visuals: the body glow goes green, orange, red as health drops,
/// pops are tinted the same way, and the death pop is red. SpitterKillManager
/// decides when; this class does the colours.
///
/// Body glow: vanilla only writes _GlowColor at AssignCourseNode and during a
/// pop wind-up, so a tint sticks on its own. We override the wind-up per
/// frame from the Update postfix and re-apply the tint after a pop.
///
/// FX tint: FX_InfectionSpit has no colour API, so we replace each particle
/// system's startColor with a flat colour before the burst simulates.
/// The pool is shared with infectious enemy projectiles and lives all
/// session, so every tint must be restored: death pops on finalize, other
/// pops on a short timer.
///
/// Gotchas:
/// - Tint errors disable visuals locally, never the kill feature. Restores
///   keep running regardless.
/// - IL2CPP's GC can collect freshly boxed objects before interop roots them
///   (ObjectCollectedException), especially on pop frames. So we reuse one
///   shared MinMaxGradient, store originals by value, cache MainModule, and
///   retry the remaining allocations.
/// - The visor splatter is a shared ScriptableObject and stays green.
/// </summary>
public static class SpitterVisuals
{
    #region Tunables

    // Must outlast the burst.
    private const float FxRestoreSeconds = 3f;

    // Vanilla: s_startGlowColor = s_glowColor * 0.6.
    private const float SteadyGlowScale = 0.6f;

    // Glow colours at wind-up scale, like s_glowColor. Green comes from the
    // game itself.
    private static readonly Color OrangeGlowBase = new Color(1f, 0.45f, 0f) * 0.5f;
    private static readonly Color RedGlowBase = new Color(1f, 0.06f, 0.04f) * 0.5f;

    // Pop particle colours. Green approximates the vanilla goo colour.
    private static readonly Color32 GreenPopColor = new(60, 255, 200, 255);
    private static readonly Color32 OrangePopColor = new(255, 150, 30, 255);
    private static readonly Color32 RedPopColor = new(255, 24, 16, 255);

    #endregion

    /// <summary>The death pop's particle color.</summary>
    public static Color32 DeathPopColor => RedPopColor;

    // Disables tinting only. Restores ignore it.
    private static bool _visualsBroken;

    #region FX tint registry

    // Retries for the IL2CPP GC race before skipping.
    private const int GcRaceAttempts = 3;

    // Original startColor, stored by value since a stored boxed wrapper could
    // be collected. Our wrappers keep the Gradients alive. MainModule is
    // cached because every ps.main call allocates.
    private readonly struct OriginalStartColor
    {
        public readonly ParticleSystem Ps;
        public readonly ParticleSystem.MainModule Main;
        public readonly ParticleSystemGradientMode Mode;
        public readonly Color ColorMin;
        public readonly Color ColorMax;
        public readonly Gradient? GradientMin;
        public readonly Gradient? GradientMax;

        public OriginalStartColor(
            ParticleSystem ps, ParticleSystem.MainModule main, ParticleSystem.MinMaxGradient captured)
        {
            Ps = ps;
            Main = main;
            Mode = captured.m_Mode;
            ColorMin = captured.m_ColorMin;
            ColorMax = captured.m_ColorMax;
            GradientMin = captured.m_GradientMin;
            GradientMax = captured.m_GradientMax;
        }
    }

    // Reused for every startColor write. The setter copies it, so reuse is safe.
    private static ParticleSystem.MinMaxGradient? _sharedGradient;

    // Keyed by instance ID. Only captured once so a re-tint can't save our
    // own colour as the original.
    private static readonly Dictionary<int, OriginalStartColor> _tintedSystems = new();

    // float.MaxValue means "restore on finalize" (death pops).
    private static readonly Dictionary<int, float> _pendingRestores = new();

    // Death-pop systems per dying spitter.
    private static readonly Dictionary<ushort, List<int>> _tintedBySpitter = new();

    #endregion

    #region Color math

    // Green to orange over the first half of lost health, then orange to red.
    private static Color GetBaseGlow(float healthRel)
    {
        healthRel = Mathf.Clamp01(healthRel);

        return healthRel >= 0.5f
            ? Color.Lerp(InfectionSpitter.s_glowColor, OrangeGlowBase, (1f - healthRel) * 2f)
            : Color.Lerp(OrangeGlowBase, RedGlowBase, (0.5f - healthRel) * 2f);
    }

    /// <summary>Particle colour for a non-death pop, same scale as the glow.</summary>
    public static Color32 GetPopColor(float healthRel)
    {
        healthRel = Mathf.Clamp01(healthRel);

        return healthRel >= 0.5f
            ? Color32.Lerp(GreenPopColor, OrangePopColor, (1f - healthRel) * 2f)
            : Color32.Lerp(OrangePopColor, RedPopColor, (0.5f - healthRel) * 2f);
    }

    #endregion

    #region Body glow

    /// <summary>
    /// Writes the glow the same way vanilla does (InfectionSpitter.Update).
    /// </summary>
    public static void ApplyBodyGlow(InfectionSpitter spitter, Color color)
    {
        if (_visualsBroken)
            return;

        try
        {
            if (spitter == null || spitter.m_propBlock == null || spitter.m_renderer == null)
                return;

            spitter.m_propBlock.SetColor(InfectionSpitter.s_glowColorID, color);
            spitter.m_renderer.SetPropertyBlock(spitter.m_propBlock, 0);
        }
        catch (ObjectCollectedException)
        {
            // IL2CPP GC race. Skip, the next write fixes it.
        }
        catch (Exception ex)
        {
            BreakVisuals(ex);
        }
    }

    /// <summary>Steady damage tint. Works on frozen spitters too.</summary>
    public static void ApplyDamageTint(InfectionSpitter spitter, float healthRel)
        => ApplyBodyGlow(spitter, GetBaseGlow(healthRel) * SteadyGlowScale);

    /// <summary>Per-frame wind-up glow for a damaged spitter's pop.</summary>
    public static void ApplyDamageRamp(InfectionSpitter spitter, float healthRel)
    {
        if (spitter == null)
            return;

        ApplyBodyGlow(spitter, GetBaseGlow(healthRel) * spitter.m_explodeProgression);
    }

    /// <summary>Per-frame wind-up glow for the death pop.</summary>
    public static void ApplyDeathRamp(InfectionSpitter spitter)
    {
        if (spitter == null)
            return;

        ApplyBodyGlow(spitter, RedGlowBase * spitter.m_explodeProgression);
    }

    /// <summary>Back to the vanilla resting color (revive path).</summary>
    public static void ResetBodyGlow(InfectionSpitter spitter)
        => ApplyBodyGlow(spitter, InfectionSpitter.s_startGlowColor);

    #endregion

    #region FX tint / restore

    /// <summary>
    /// Tints the spitter's current pop effect. Call on the frame the pop
    /// fires, or pass recolorLiveParticles for a burst already in the air.
    /// untilFinalize restores on finalize instead of after a timer.
    /// </summary>
    public static void TintPop(
        ushort index, InfectionSpitter spitter, Color32 color,
        bool recolorLiveParticles, bool untilFinalize)
    {
        if (_visualsBroken)
            return;

        for (var attempt = 1; attempt <= GcRaceAttempts; attempt++)
        {
            try
            {
                TintPopCore(index, spitter, color, recolorLiveParticles, untilFinalize);
                return;
            }
            catch (ObjectCollectedException)
            {
                // IL2CPP GC race. Retrying a partial run is safe.
            }
            catch (Exception ex)
            {
                BreakVisuals(ex);
                return;
            }
        }

        Plugin.Logger.LogDebug("[SpitterKill] FX tint skipped (IL2CPP GC race persisted)");
    }

    private static void TintPopCore(
        ushort index, InfectionSpitter spitter, Color32 color,
        bool recolorLiveParticles, bool untilFinalize)
    {
        var fx = spitter?.m_fx;

        // Already back in the pool, nothing to tint.
        if (fx == null || fx.m_inPool)
            return;

        var systems = fx.GetComponentsInChildren<ParticleSystem>(true);
        if (systems == null)
            return;

        foreach (var ps in systems)
        {
            if (ps == null)
                continue;

            var id = ps.GetInstanceID();

            if (!_tintedSystems.TryGetValue(id, out var entry))
            {
                // The boxed startColor is copied out, never stored.
                var main = ps.main;
                entry = new OriginalStartColor(ps, main, main.startColor);
                _tintedSystems[id] = entry;
            }

            WriteStartColor(entry.Main, (Color)color);

            if (recolorLiveParticles)
                RecolorLiveParticles(ps, color);

            if (untilFinalize)
            {
                _pendingRestores[id] = float.MaxValue;

                if (!_tintedBySpitter.TryGetValue(index, out var ids))
                    _tintedBySpitter[index] = ids = new List<int>();
                if (!ids.Contains(id))
                    ids.Add(id);
            }
            else
            {
                _pendingRestores[id] = Clock.Time + FxRestoreSeconds;
            }
        }
    }

    private static void WriteStartColor(ParticleSystem.MainModule main, Color color)
        => WriteStartColor(main, ParticleSystemGradientMode.Color, color, color, null, null);

    // Goes through the shared gradient so it doesn't allocate.
    private static void WriteStartColor(
        ParticleSystem.MainModule main, ParticleSystemGradientMode mode,
        Color colorMin, Color colorMax, Gradient? gradientMin, Gradient? gradientMax)
    {
        var g = _sharedGradient ??= new ParticleSystem.MinMaxGradient(Color.white);

        g.m_Mode = mode;
        g.m_GradientMin = gradientMin;
        g.m_GradientMax = gradientMax;
        g.m_ColorMin = colorMin;
        g.m_ColorMax = colorMax;

        main.startColor = g;
    }

    // Particle.startColor has no getter in interop, so alpha is set to full.
    // colorOverLifetime still handles the fade.
    private static void RecolorLiveParticles(ParticleSystem ps, Color32 color)
    {
        var count = ps.particleCount;
        if (count <= 0)
            return;

        var particles = new Il2CppStructArray<ParticleSystem.Particle>(count);
        var n = ps.GetParticles(particles);

        for (var i = 0; i < n; i++)
        {
            // The indexer returns a copy, so write it back.
            var p = particles[i];
            p.startColor = new Color32(color.r, color.g, color.b, 255);
            particles[i] = p;
        }

        ps.SetParticles(particles, n);
    }

    /// <summary>
    /// Restores timed tints that are due. Called from the Update postfix.
    /// </summary>
    public static void TickRestores()
    {
        if (_pendingRestores.Count == 0)
            return;

        List<int>? due = null;

        foreach (var (id, restoreAt) in _pendingRestores)
        {
            if (restoreAt != float.MaxValue && Clock.Time >= restoreAt)
                (due ??= new List<int>()).Add(id);
        }

        if (due == null)
            return;

        foreach (var id in due)
            RestoreSystem(id);
    }

    /// <summary>Restores a dying spitter's death-pop tints.</summary>
    public static void RestoreForSpitter(ushort index)
    {
        if (!_tintedBySpitter.TryGetValue(index, out var ids))
            return;

        foreach (var id in ids)
            RestoreSystem(id);

        _tintedBySpitter.Remove(index);
    }

    /// <summary>Restores everything (level cleanup, rebuild, Break).</summary>
    public static void RestoreAll()
    {
        foreach (var id in _tintedSystems.Keys.ToList())
            RestoreSystem(id);

        _tintedSystems.Clear();
        _pendingRestores.Clear();
        _tintedBySpitter.Clear();
    }

    private static void RestoreSystem(int id)
    {
        if (_tintedSystems.TryGetValue(id, out var entry))
        {
            for (var attempt = 1; attempt <= GcRaceAttempts; attempt++)
            {
                try
                {
                    // Destroyed systems compare equal to null.
                    if (entry.Ps != null)
                    {
                        WriteStartColor(entry.Main, entry.Mode,
                            entry.ColorMin, entry.ColorMax, entry.GradientMin, entry.GradientMax);
                    }

                    break;
                }
                catch (ObjectCollectedException)
                {
                    // IL2CPP GC race, retry.
                    if (attempt == GcRaceAttempts)
                        Plugin.Logger.LogDebug("[SpitterKill] FX tint restore skipped (IL2CPP GC race persisted)");
                }
                catch (Exception ex)
                {
                    Plugin.Logger.LogWarning($"[SpitterKill] Failed to restore FX tint: {ex.Message}");
                    break;
                }
            }
        }

        _tintedSystems.Remove(id);
        _pendingRestores.Remove(id);
    }

    #endregion

    private static void BreakVisuals(Exception ex)
    {
        if (_visualsBroken)
            return;

        _visualsBroken = true;
        Plugin.Logger.LogWarning(
            $"[SpitterKill] Damage-state visuals failed, disabling visuals locally (kill feature unaffected): {ex}");
    }
}
