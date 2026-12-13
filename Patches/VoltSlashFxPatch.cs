using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using GlobalSettings;
using HarmonyLib;
using UnityEngine;

namespace Silksong.FlintTweaks.Patches;

/// <summary>
/// Volt Filament plain-slash bubble removal.
///
/// Vanilla NailAttackBase.OnPlaySlash spawns the imbuement config's SlashEffect as a child of
/// the attack object (config selected from the remapped GetCurrentElement, so under Volt it is
/// the poison slash effect). Runtime log: "Attacks/Scythe/Slash/Poison Slash Effect
/// Variant(Clone)/Pt Poison Bubble" counted 20 particles on a plain slash while the body-loop
/// bubbles were already suppressed.
///
/// A postfix on OnPlaySlash finds that freshly spawned "*Slash Effect*" clone among the attack
/// object's direct children and stops/disables only its bubble-named particle systems,
/// leaving any slash-arc sprite in the clone alone. Gating: suppresses whenever Volt
/// is active and Flintslate's imbuement is presented (remapped Fire/FireSalt or native
/// Pollip Poison/PoisonSalt, includeNailArt:false matching how OnSlashStarting picks
/// the slash config); without Volt, a native Pollip slash keeps its bubbles.
///
/// The slash-effect clone is pooled, so disabling its bubble systems would otherwise leak into
/// a later native Pollip slash reusing the same instance. Suppressed systems are tracked and,
/// when a later slash is not suppressed, restored (emission/renderer back on, restarted)
/// instead of being left disabled. Fail-open: any failure leaves the vanilla effect alone.
///
/// Replacement effect: where bubbles were removed, spawn the zap damage tag's start effect -
/// the lightning effect vanilla spawns on an enemy when Volt Filament ticks begin
/// (DamageTag.OnBegin) - at the slash effect's position, so a swing shows the game's own
/// lightning hit effect instead of poison bubbles. Falls back to the per-tick hit effect,
/// then to the Parry Thread Zap particles used for the cast burst. No extra sound is played:
/// the vanilla slash whoosh stays as-is. The hit effect spawns once per slash with its
/// particle colour decided per particle (white or pale pink, randomly), and the pooled
/// instances' original particle colours are restored shortly afterwards.
/// </summary>
internal static class VoltSlashFxState
{
    private static ManualLogSource? _log;

    // Bubble systems we disabled, so a later non-suppressed slash reusing the pooled
    // slash-effect clone can restore exactly those systems.
    private static readonly HashSet<ParticleSystem> SuppressedBubbles = new();

    // Plain-slash zap effects parented to the slash clone (following the swing),
    // stopped and recycled when the attack is canceled.
    private static readonly HashSet<GameObject> AttachedZapEffects = new();

    // Distance from the slash clone origin to spawn the zap effect toward the weapon side,
    // along the attack's cardinal direction (roughly the slash arc's radius).
    private const float WeaponSideOffset = 1.1f;

    // Toolmaster Crest's plain attacks reach further: its zap spawns at a larger offset.
    private const float ToolmasterWeaponSideOffset = 1.5f;

    internal const float PinkMix = 0.7f;
    private const float TintRestoreDelay = 1.2f;

    // Each spawned bolt runs at 25% of its original max particles / emission rate /
    // burst counts (originals restored with the tint snapshot).
    private const float ParticleCountScale = 0.25f;

    // Pale bright pink, kept very light rather than saturated.
    internal static readonly Color PinkLightning = new Color(1f, 0.82f, 0.90f, 1f);

    private sealed class TintSnapshot
    {
        public ParticleSystem Ps = null!;
        public ParticleSystem.MinMaxGradient StartColor;
        public bool HasColorOverLifetime;
        public ParticleSystem.MinMaxGradient ColorOverLifetimeColor;
        public int MaxParticles;
        public float EmissionRateMultiplier;
        public ParticleSystem.Burst[] Bursts = Array.Empty<ParticleSystem.Burst>();
        public float RestoreAt;
    }

    private static readonly List<TintSnapshot> TintSnapshots = new();

    // Charged-attack weapon effect asset ("Parry Thread Zap", F6 preview 11/24),
    // resolved by exact name on first successful charged attack and cached.
    private static GameObject? _parryThreadZapPrefab;

    // Reaper charged-attack effect asset ("lightning_water_travel", F6 preview 10/24),
    // resolved by exact name on first successful charged attack and cached.
    private static GameObject? _lightningWaterTravelPrefab;

    // How far to lighten the (remapped-poison) slash tint toward white under Volt.
    private const float SlashTintLightenAmount = 0.6f;

    private static readonly FieldInfo? SlashSpriteField =
        AccessTools.Field(typeof(NailAttackBase), "slashSprite");

    private static readonly FieldInfo? ImbuedSlashSpriteField =
        AccessTools.Field(typeof(NailAttackBase), "imbuedSlashSprite");

    private static readonly FieldInfo? ZapStartEffectField =
        AccessTools.Field(typeof(DamageTag), "startEffect");

    private static readonly FieldInfo? ZapHitEffectField =
        AccessTools.Field(typeof(DamageTag), "spawnHitEffect");

    internal static void Init(ManualLogSource log) => _log = log;

    private static bool DebugLogOn => FlintTweaksPlugin.LogParticles?.Value ?? false;

    private static void Log(string message)
    {
        if (DebugLogOn)
        {
            _log?.LogInfo(message);
        }
    }

    internal static void SuppressSlashBubbles(NailAttackBase attack)
    {
        try
        {
            SuppressedBubbles.RemoveWhere(ps => ps == null);

            HeroController? hero = attack.GetComponentInParent<HeroController>();
            HeroNailImbuement? imbuement = hero?.NailImbuement;
            bool shouldSuppress = imbuement != null
                && VoltFilamentNailState.IsFlintslateImbuementActive(imbuement, includeNailArt: false);

            int suppressed = 0;
            int restored = 0;
            bool lightningAttempted = false;
            for (int i = 0; i < attack.transform.childCount; i++)
            {
                Transform child = attack.transform.GetChild(i);
                // Spawned clones are direct children named e.g. "Poison Slash Effect
                // Variant(Clone)". Match on the "(Clone)" suffix rather than active state:
                // an FSM-activated pool clone may not be active yet at postfix time, and
                // authored (non-clone) objects under the attack must never be touched.
                if (child == null
                    || child.name.IndexOf("Slash Effect", StringComparison.OrdinalIgnoreCase) < 0
                    || !child.name.EndsWith("(Clone)", StringComparison.Ordinal))
                {
                    continue;
                }

                int cloneSuppressed = 0;
                foreach (ParticleSystem ps in child.GetComponentsInChildren<ParticleSystem>(true))
                {
                    if (ps == null || !IsBubbleSystem(ps.transform, child))
                    {
                        continue;
                    }

                    if (shouldSuppress)
                    {
                        ParticleSystem.EmissionModule emission = ps.emission;
                        emission.enabled = false;
                        if (ps.GetComponent<ParticleSystemRenderer>() is { } renderer)
                        {
                            renderer.enabled = false;
                        }

                        ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                        ps.Clear();
                        SuppressedBubbles.Add(ps);
                        suppressed++;
                        cloneSuppressed++;
                    }
                    else if (SuppressedBubbles.Remove(ps))
                    {
                        ParticleSystem.EmissionModule emission = ps.emission;
                        emission.enabled = true;
                        if (ps.GetComponent<ParticleSystemRenderer>() is { } renderer)
                        {
                            renderer.enabled = true;
                        }

                        ps.Play(true);
                        restored++;
                    }
                }

                // Brighten any arc sprites inside the slash effect clone itself, matching
                // the attack-sprite lightening in LightenSlashTint.
                if (shouldSuppress)
                {
                    foreach (SpriteRenderer renderer in child.GetComponentsInChildren<SpriteRenderer>(true))
                    {
                        if (renderer != null)
                        {
                            renderer.color = LightenColor(renderer.color);
                        }
                    }

                    foreach (tk2dSprite sprite in child.GetComponentsInChildren<tk2dSprite>(true))
                    {
                        if (sprite != null)
                        {
                            sprite.color = LightenColor(sprite.color);
                        }
                    }
                }

                // Bubbles gone from this clone: put the zap hit lightning in their place,
                // once per slash, offset toward the weapon side along the attack direction.
                if (shouldSuppress && cloneSuppressed > 0 && !lightningAttempted)
                {
                    lightningAttempted = true;
                    if (SpawnZapHitEffect(child, attack) == null)
                    {
                        VoltCastFxState.PlayZapParticles();
                        Log("[Dbg] Volt slash FX: zap hit effect unresolved, played Parry Thread Zap particles instead");
                    }
                }
            }

            if (suppressed > 0)
            {
                Log($"[Dbg] Volt slash FX: suppressed {suppressed} bubble system(s) on slash");
            }
            else if (restored > 0)
            {
                Log($"[Dbg] Volt slash FX: restored {restored} bubble system(s) on slash");
            }
        }
        catch (Exception e)
        {
            Log($"[Dbg] Volt slash FX exception: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// Brightens the slash tint under the Volt remap: vanilla SetNailImbuement tints the
    /// slash sprites with the (remapped poison) config colour, which reads as a saturated
    /// purple. Lerp those sprite colours toward white (alpha preserved) so the slash reads
    /// pale/bright instead. Runs as a postfix on SetNailImbuement, i.e. after vanilla has
    /// applied the config tint and before the slash plays.
    /// </summary>
    internal static void LightenSlashTint(NailAttackBase attack)
    {
        try
        {
            HeroController? hero = attack.GetComponentInParent<HeroController>();
            if (hero?.NailImbuement == null
                || !VoltFilamentNailState.IsFlintslateImbuementActive(hero.NailImbuement, includeNailArt: false))
            {
                return;
            }

            if (SlashSpriteField?.GetValue(attack) is tk2dSprite slashSprite && slashSprite != null)
            {
                slashSprite.color = LightenColor(slashSprite.color);
            }

            if (ImbuedSlashSpriteField?.GetValue(attack) is tk2dSprite imbued && imbued != null)
            {
                imbued.color = LightenColor(imbued.color);
            }

            Log("[Dbg] Volt slash FX: lightened slash tint toward white");
        }
        catch (Exception e)
        {
            Log($"[Dbg] Volt slash FX lightened tint exception: {e.GetType().Name}: {e.Message}");
        }
    }

    internal static Color LightenColor(Color color) => new Color(
        Mathf.Lerp(color.r, 1f, SlashTintLightenAmount),
        Mathf.Lerp(color.g, 1f, SlashTintLightenAmount),
        Mathf.Lerp(color.b, 1f, SlashTintLightenAmount),
        color.a);

    /// <summary>
    /// Attack canceled: stop, clear and recycle the zap effects parented to this
    /// attack's slash clone so their particles vanish with the canceled swing
    /// instead of lingering at the weapon side.
    /// </summary>
    internal static void StopAttachedZapEffects(NailAttackBase attack)
    {
        try
        {
            AttachedZapEffects.RemoveWhere(zap => zap == null || !zap.activeInHierarchy);
            if (AttachedZapEffects.Count == 0)
            {
                return;
            }

            var toStop = new List<GameObject>();
            foreach (GameObject zap in AttachedZapEffects)
            {
                if (zap.transform.IsChildOf(attack.transform))
                {
                    toStop.Add(zap);
                }
            }

            foreach (GameObject zap in toStop)
            {
                foreach (ParticleSystem ps in zap.GetComponentsInChildren<ParticleSystem>(true))
                {
                    if (ps != null)
                    {
                        ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                        ps.Clear();
                    }
                }

                ObjectPoolExtensions.Recycle(zap);
                AttachedZapEffects.Remove(zap);
            }

            if (toStop.Count > 0)
            {
                Log($"[Dbg] Volt slash FX: stopped {toStop.Count} attached zap effect(s) on attack cancel");
            }
        }
        catch (Exception e)
        {
            Log($"[Dbg] Volt slash FX cancel exception: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// Spawns the zap hit effect at the weapon-side point along the attack's cardinal
    /// direction (the same direction vanilla OnPlaySlash used to rotate the slash effect),
    /// with the colour decided per particle (each particle randomly white or pale pink,
    /// so every burst mixes both instead of being one solid colour per swing). Returns a
    /// spawned object, or null when neither effect resolves (caller falls back to Parry
    /// Thread Zap particles).
    /// </summary>
    private static GameObject? SpawnZapHitEffect(Transform slashClone, NailAttackBase attack)
    {
        int cardinal = DirectionUtils.GetCardinalDirection(attack.EnemyDamager?.direction ?? 0f);
        var direction = new Vector3(
            DirectionUtils.GetX(cardinal),
            DirectionUtils.GetY(cardinal),
            0f);
        float offset = Gameplay.ToolmasterCrest.IsEquipped
            ? ToolmasterWeaponSideOffset
            : WeaponSideOffset;
        Vector3 weaponSide = slashClone.position + direction * offset;
        GameObject? spawned = SpawnRandomZap(weaponSide);
        if (spawned != null)
        {
            // Attach to the slash effect so the particles follow the weapon swing
            // instead of staying at the world-space spawn point.
            spawned.transform.SetParent(slashClone, true);
            AttachedZapEffects.Add(spawned);
        }

        return spawned;
    }

    /// <summary>
    /// Spawns ONE zap bolt at <paramref name="center"/> whose particles each randomly
    /// pick fully white or pale pink (reduced particle counts), so every burst mixes
    /// both colours instead of the whole burst being one colour per spawn. Shared by
    /// the slash weapon-side effect, the Clawline impact effect and the charged-attack
    /// pair component. Returns a spawned object, or null if none resolved.
    /// </summary>
    internal static GameObject? SpawnRandomZap(Vector3 center)
    {
        RestoreDueTints();

        GameObject? spawned = SpawnZapEffect(center, 1f);
        if (spawned != null)
        {
            TintZapEffectRandomPerParticle(spawned);
            Log("[Dbg] Volt slash FX: spawned zap hit effect (white/pink random per particle)");
        }

        return spawned;
    }

    /// <summary>
    /// Charged-attack weapon effect (user pick from the F6 preview, 11/24): spawns the
    /// Parry Thread Zap effect at full size at <paramref name="center"/> (the weapon-side
    /// point), untinted - exactly as previewed, unless <paramref name="mirrorDirection"/>
    /// is given, in which case it is mirror-flipped along that axis (Witch opposite side).
    /// Resolved by exact asset name, retried per
    /// charged attack until found; if unavailable, nothing spawns and the failure is
    /// logged (no substitute effect). Activation plays its particle systems, and any
    /// PlayParticleEffects players are kicked like the preview does.
    /// </summary>
    internal static GameObject? SpawnParryThreadZapAt(Vector3 center, Vector3? mirrorDirection = null, bool flipVertical = false)
    {
        GameObject? prefab = ResolveParryThreadZap();
        if (prefab == null)
        {
            Log("[Dbg] Volt charged FX: Parry Thread Zap not found, playing nothing");
            return null;
        }

        Vector3 position = center;
        position.z = prefab.transform.localPosition.z;

        bool wasSuppressed = VoltCastFxState.SuppressCastSpawnSwap;
        VoltCastFxState.SetSuppressCastSpawnSwap(true);
        GameObject? spawned;
        try
        {
            spawned = ObjectPoolExtensions.Spawn(prefab, position, Quaternion.identity);
        }
        finally
        {
            VoltCastFxState.SetSuppressCastSpawnSwap(wasSuppressed);
        }

        if (spawned == null)
        {
            Log("[Dbg] Volt charged FX: Parry Thread Zap spawn returned null");
            return null;
        }

        // Mirror flip for opposite-side spawns: reflect across the plane perpendicular
        // to the attack direction (negative scale along that axis), like a mirror image.
        // flipVertical additionally flips up-down (Witch back-side effect).
        Vector3 scale = mirrorDirection.HasValue
            ? new Vector3(
                mirrorDirection.Value.x != 0f ? -1f : 1f,
                mirrorDirection.Value.y != 0f ? -1f : 1f,
                1f)
            : Vector3.one;
        if (flipVertical)
        {
            scale.y *= -1f;
        }

        spawned.transform.localScale = scale;
        foreach (PlayParticleEffects ppe in spawned.GetComponentsInChildren<PlayParticleEffects>(true))
        {
            if (ppe != null)
            {
                ppe.PlayParticleSystems();
            }
        }

        foreach (ParticleEffectsLerpEmission le in spawned.GetComponentsInChildren<ParticleEffectsLerpEmission>(true))
        {
            if (le != null)
            {
                le.Play(1.2f);
            }
        }

        Log("[Dbg] Volt charged FX: spawned Parry Thread Zap at charged slash");
        return spawned;
    }

    /// <summary>
    /// Reaper Crest charged-attack effect (F6 preview 10/24): spawns the
    /// "lightning_water_travel" effect at full size at <paramref name="center"/>
    /// (above the hero, for the radial spin), untinted, exactly as previewed.
    /// Resolved by exact asset name, retried per charged attack until found; if
    /// unavailable, nothing spawns and the failure is logged. Activation plays its
    /// particle systems, and any PlayParticleEffects players are kicked like the
    /// preview does.
    /// </summary>
    internal static GameObject? SpawnLightningWaterTravelAt(Vector3 center)
    {
        GameObject? prefab = ResolveLightningWaterTravel();
        if (prefab == null)
        {
            Log("[Dbg] Volt charged FX: lightning_water_travel not found, playing nothing");
            return null;
        }

        Vector3 position = center;
        position.z = prefab.transform.localPosition.z;

        bool wasSuppressed = VoltCastFxState.SuppressCastSpawnSwap;
        VoltCastFxState.SetSuppressCastSpawnSwap(true);
        GameObject? spawned;
        try
        {
            spawned = ObjectPoolExtensions.Spawn(prefab, position, Quaternion.identity);
        }
        finally
        {
            VoltCastFxState.SetSuppressCastSpawnSwap(wasSuppressed);
        }

        if (spawned == null)
        {
            Log("[Dbg] Volt charged FX: lightning_water_travel spawn returned null");
            return null;
        }

        spawned.transform.localScale = Vector3.one;
        foreach (PlayParticleEffects ppe in spawned.GetComponentsInChildren<PlayParticleEffects>(true))
        {
            if (ppe != null)
            {
                ppe.PlayParticleSystems();
            }
        }

        foreach (ParticleEffectsLerpEmission le in spawned.GetComponentsInChildren<ParticleEffectsLerpEmission>(true))
        {
            if (le != null)
            {
                le.Play(1.2f);
            }
        }

        Log("[Dbg] Volt charged FX: spawned lightning_water_travel at charged slash");
        return spawned;
    }

    private static GameObject? ResolveLightningWaterTravel()
    {
        if (_lightningWaterTravelPrefab != null)
        {
            return _lightningWaterTravelPrefab;
        }

        foreach (GameObject go in Resources.FindObjectsOfTypeAll<GameObject>())
        {
            if (go != null && !go.scene.isLoaded && go.name == "lightning_water_travel")
            {
                _lightningWaterTravelPrefab = go;
                Log("[Dbg] Volt charged FX: lightning_water_travel asset resolved");
                return go;
            }
        }

        Log("[Dbg] Volt charged FX: lightning_water_travel asset not found in loaded assets (yet)");
        return null;
    }

    private static GameObject? ResolveParryThreadZap()
    {
        if (_parryThreadZapPrefab != null)
        {
            return _parryThreadZapPrefab;
        }

        foreach (GameObject go in Resources.FindObjectsOfTypeAll<GameObject>())
        {
            if (go != null && !go.scene.isLoaded && go.name == "Parry Thread Zap")
            {
                _parryThreadZapPrefab = go;
                Log("[Dbg] Volt charged FX: Parry Thread Zap asset resolved");
                return go;
            }
        }

        Log("[Dbg] Volt charged FX: Parry Thread Zap asset not found in loaded assets (yet)");
        return null;
    }

    /// <summary>
    /// Tints every particle system so each particle randomly picks fully white or pale
    /// pink (see RandomPerParticleGradient), and scales particle count/emission down.
    /// Colour-over-lifetime is flattened to white (alpha preserved) so it acts as an
    /// identity multiplier and cannot wash out the per-particle white/pink choice.
    /// Originals are snapshotted once per pooled system and restored after the burst,
    /// so vanilla zap effects reusing the instance later are unaffected; re-tinting a
    /// still-tracked system extends its restore time from the true original.
    /// </summary>
    internal static void TintZapEffectRandomPerParticle(GameObject spawned, float countScale = ParticleCountScale)
    {
        float restoreAt = Time.realtimeSinceStartup + TintRestoreDelay;
        foreach (ParticleSystem ps in spawned.GetComponentsInChildren<ParticleSystem>(true))
        {
            if (ps == null)
            {
                continue;
            }

            TintSnapshot snapshot = GetOrCreateTintSnapshot(ps);
            snapshot.RestoreAt = restoreAt;
            ParticleSystem.MainModule main = ps.main;
            main.startColor = RandomPerParticleGradient(snapshot.StartColor);
            ApplyCountScale(ps, snapshot, countScale);
            if (snapshot.HasColorOverLifetime)
            {
                ParticleSystem.ColorOverLifetimeModule colorOverLifetime = ps.colorOverLifetime;
                colorOverLifetime.color = MixedToward(snapshot.ColorOverLifetimeColor, Color.white, 1f);
            }
        }
    }

    private static void ApplyCountScale(ParticleSystem ps, TintSnapshot snapshot, float countScale)
    {
        ParticleSystem.MainModule main = ps.main;
        main.maxParticles = Mathf.Max(1, Mathf.RoundToInt(snapshot.MaxParticles * countScale));
        ParticleSystem.EmissionModule emission = ps.emission;
        emission.rateOverTimeMultiplier = snapshot.EmissionRateMultiplier * countScale;
        for (int i = 0; i < snapshot.Bursts.Length; i++)
        {
            ParticleSystem.Burst burst = snapshot.Bursts[i];
            burst.minCount = ScaleBurstCount(burst.minCount, countScale);
            burst.maxCount = ScaleBurstCount(burst.maxCount, countScale);
            emission.SetBurst(i, burst);
        }
    }

    private static TintSnapshot GetOrCreateTintSnapshot(ParticleSystem ps)
    {
        TintSnapshot? snapshot = TintSnapshots.Find(s => s.Ps == ps);
        if (snapshot != null)
        {
            return snapshot;
        }

        int burstCount = ps.emission.burstCount;
        var bursts = new ParticleSystem.Burst[burstCount];
        if (burstCount > 0)
        {
            ParticleSystem.EmissionModule capture = ps.emission;
            capture.GetBursts(bursts);
        }

        snapshot = new TintSnapshot
        {
            Ps = ps,
            StartColor = ps.main.startColor,
            HasColorOverLifetime = ps.colorOverLifetime.enabled,
            ColorOverLifetimeColor = ps.colorOverLifetime.color,
            MaxParticles = ps.main.maxParticles,
            EmissionRateMultiplier = ps.emission.rateOverTimeMultiplier,
            Bursts = bursts,
        };
        TintSnapshots.Add(snapshot);
        return snapshot;
    }

    /// <summary>
    /// Builds a TwoGradients start colour where each particle randomly picks one of the
    /// two gradients - the pale-pink version of <paramref name="source"/> or the fully
    /// white version - so the white/pink choice is made per particle and every burst
    /// mixes both colours. Alpha (and, for gradient sources, the gradient's colour
    /// variation and alpha keys) is preserved from the source on both sides.
    /// </summary>
    internal static ParticleSystem.MinMaxGradient RandomPerParticleGradient(
        ParticleSystem.MinMaxGradient source)
    {
        switch (source.mode)
        {
            case ParticleSystemGradientMode.Gradient:
            case ParticleSystemGradientMode.RandomColor:
                return new ParticleSystem.MinMaxGradient(
                    MixGradient(source.gradient, PinkLightning, PinkMix),
                    MixGradient(source.gradient, Color.white, 1f));
            case ParticleSystemGradientMode.TwoGradients:
                return new ParticleSystem.MinMaxGradient(
                    MixGradient(source.gradient, PinkLightning, PinkMix),
                    MixGradient(source.gradientMax, Color.white, 1f));
            case ParticleSystemGradientMode.TwoColors:
                return new ParticleSystem.MinMaxGradient(
                    SolidGradient(MixColor(source.colorMin, PinkLightning, PinkMix)),
                    SolidGradient(MixColor(source.colorMax, Color.white, 1f)));
            default: // Color: colorMin/colorMax are not independent endpoints.
                return new ParticleSystem.MinMaxGradient(
                    SolidGradient(MixColor(source.colorMin, PinkLightning, PinkMix)),
                    SolidGradient(MixColor(source.colorMin, Color.white, 1f)));
        }
    }

    private static Gradient SolidGradient(Color color)
    {
        var gradient = new Gradient();
        gradient.SetKeys(
            new[]
            {
                new GradientColorKey(color, 0f),
                new GradientColorKey(color, 1f),
            },
            new[]
            {
                new GradientAlphaKey(color.a, 0f),
                new GradientAlphaKey(color.a, 1f),
            });
        return gradient;
    }

    internal static void RestoreAllTints() => RestoreDueTints(force: true);

    /// <summary>
    /// Per-frame due-tint restore (called from the watcher Tick): without it, snapshots
    /// from the last slash-zap would sit unpurged - pooled instances keeping pink/white
    /// colour and reduced counts - until some future spawn or cast end restored them.
    /// </summary>
    internal static void RestoreDueTintsNow()
    {
        try
        {
            RestoreDueTints();
        }
        catch (Exception e)
        {
            Log($"[Dbg] Volt slash FX tint restore exception: {e.GetType().Name}: {e.Message}");
        }
    }

    private static void RestoreDueTints(bool force = false)
    {
        float now = Time.realtimeSinceStartup;
        for (int i = TintSnapshots.Count - 1; i >= 0; i--)
        {
            TintSnapshot snapshot = TintSnapshots[i];
            if (!force && now < snapshot.RestoreAt)
            {
                continue;
            }

            TintSnapshots.RemoveAt(i);
            if (snapshot.Ps == null)
            {
                continue;
            }

            ParticleSystem.MainModule main = snapshot.Ps.main;
            main.startColor = snapshot.StartColor;
            main.maxParticles = snapshot.MaxParticles;
            ParticleSystem.EmissionModule emission = snapshot.Ps.emission;
            emission.rateOverTimeMultiplier = snapshot.EmissionRateMultiplier;
            for (int burstIndex = 0; burstIndex < snapshot.Bursts.Length; burstIndex++)
            {
                emission.SetBurst(burstIndex, snapshot.Bursts[burstIndex]);
            }
            if (snapshot.HasColorOverLifetime)
            {
                ParticleSystem.ColorOverLifetimeModule colorOverLifetime = snapshot.Ps.colorOverLifetime;
                colorOverLifetime.color = snapshot.ColorOverLifetimeColor;
            }
        }
    }

    internal static ParticleSystem.MinMaxGradient MixedToward(
        ParticleSystem.MinMaxGradient source,
        Color target,
        float amount)
    {
        ParticleSystem.MinMaxGradient result = source;
        switch (source.mode)
        {
            case ParticleSystemGradientMode.Color:
            case ParticleSystemGradientMode.TwoColors:
            case ParticleSystemGradientMode.RandomColor:
                result.colorMin = MixColor(source.colorMin, target, amount);
                result.colorMax = MixColor(source.colorMax, target, amount);
                break;
            case ParticleSystemGradientMode.Gradient:
                result.gradient = MixGradient(source.gradient, target, amount);
                break;
            case ParticleSystemGradientMode.TwoGradients:
                result.gradient = MixGradient(source.gradient, target, amount);
                result.gradientMax = MixGradient(source.gradientMax, target, amount);
                break;
        }

        return result;
    }

    private static Gradient MixGradient(Gradient source, Color target, float amount)
    {
        GradientColorKey[] colorKeys = source.colorKeys;
        for (int i = 0; i < colorKeys.Length; i++)
        {
            colorKeys[i].color = MixColor(colorKeys[i].color, target, amount);
        }

        var result = new Gradient();
        result.SetKeys(colorKeys, source.alphaKeys);
        return result;
    }

    private static short ScaleBurstCount(short count, float scale) =>
        (short)Mathf.Max(0, Mathf.RoundToInt(count * scale));

    private static Color MixColor(Color color, Color target, float amount) => new Color(
        Mathf.Lerp(color.r, target.r, amount),
        Mathf.Lerp(color.g, target.g, amount),
        Mathf.Lerp(color.b, target.b, amount),
        color.a);

    /// <summary>
    /// Shared zap-effect spawn: resolves startEffect, falling back to spawnHitEffect, and
    /// pooled-spawns it at <paramref name="position"/> (Z taken from the prefab, like vanilla)
    /// with the given uniform scale. The scale is always written explicitly so a pooled
    /// instance previously spawned at a reduced scale (idle body pulses) is reset to full
    /// size when reused at scale 1. Returns null when neither effect resolves.
    /// </summary>
    internal static GameObject? SpawnZapEffect(Vector3 position, float scale)
    {
        try
        {
            DamageTag? tag = Gameplay.ZapDamageTag;
            if (tag == null)
            {
                return null;
            }

            GameObject? prefab = ZapStartEffectField?.GetValue(tag) as GameObject;
            if (prefab == null)
            {
                prefab = ZapHitEffectField?.GetValue(tag) as GameObject;
            }

            if (prefab == null)
            {
                return null;
            }

            position.z = prefab.transform.localPosition.z;
            // This pooled spawn must not be mistaken for a cast burst by the spawn swap.
            bool wasSuppressed = VoltCastFxState.SuppressCastSpawnSwap;
            VoltCastFxState.SetSuppressCastSpawnSwap(true);
            GameObject? spawned;
            try
            {
                spawned = ObjectPoolExtensions.Spawn(prefab, position, Quaternion.identity);
            }
            finally
            {
                VoltCastFxState.SetSuppressCastSpawnSwap(wasSuppressed);
            }

            if (spawned != null)
            {
                spawned.transform.localScale = Vector3.one * scale;
            }

            return spawned;
        }
        catch (Exception e)
        {
            Log($"[Dbg] Volt zap effect spawn exception: {e.GetType().Name}: {e.Message}");
            return null;
        }
    }

    private static bool IsBubbleSystem(Transform psTransform, Transform cloneRoot)
    {
        for (Transform? t = psTransform; t != null; t = t.parent)
        {
            if (t.name.IndexOf("Bubble", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (t == cloneRoot)
            {
                break;
            }
        }

        return false;
    }
}

[HarmonyPatch]
internal static class VoltSlashFxPatch
{
    [HarmonyPostfix]
    [HarmonyPatch(typeof(NailAttackBase), nameof(NailAttackBase.OnPlaySlash))]
    private static void OnPlaySlashPostfix(NailAttackBase __instance)
    {
        VoltSlashFxState.SuppressSlashBubbles(__instance);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(NailAttackBase), nameof(NailAttackBase.OnCancelAttack))]
    private static void OnCancelAttackPostfix(NailAttackBase __instance)
    {
        VoltSlashFxState.StopAttachedZapEffects(__instance);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(NailAttackBase), nameof(NailAttackBase.SetNailImbuement))]
    private static void SetNailImbuementPostfix(NailAttackBase __instance)
    {
        VoltSlashFxState.LightenSlashTint(__instance);
        // SetNailImbuement may run after OnSlashStarting on charged attacks and
        // re-apply the remapped-poison config to the damagers; strip it again here
        // so charged hits cannot carry poison tag damage (idempotent with the
        // OnSlashStarting sync).
        VoltFilamentNailState.SyncNailZap(__instance);
    }
}
