using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using GlobalSettings;
using HarmonyLib;
using UnityEngine;

namespace Silksong.FlintTweaks.Patches;

/// <summary>
/// Volt Filament cast presentation swap (plan A: use the real poison variant, not a tint).
///
/// Runtime evidence (BURST-ALL debug logs):
///   Volt + Flintslate cast:    "Flint Effects(Clone)/Flame/Pt1..." + "Pt2..."
///   Pollip + Flintslate cast:  "Flint Effects Poison(Clone)/Flame/Pt1..." + "Pt2..."
/// The imbuement loop already presents as poison under Volt because
/// HeroNailImbuementEffect.OnEnable compares against the remapped GetCurrentElement, but the
/// cast burst itself is a pooled "Flint Effects" clone spawned from the imbuement config's
/// HeroParticles (HeroNailImbuement.SetElement), which the remap does not reach.
///
/// The fire burst clone is spawned by the Tool Attacks FSM via ObjectPool.Spawn, so the swap
/// lives there: a postfix on the core Spawn swaps a freshly spawned fire clone for the
/// "Flint Effects Poison" prefab in the same frame and hands the caller the poison clone.
/// The FSM then drives the clone through FlintUseEffects.SetGroup/SetPt1/SetPt2, so a prefix
/// on SetGroup remaps Fire->Poison to make the poison clone play its Poison group (Pt1 burst,
/// Pt2 final burst, tinted slash sprites) exactly like a native Pollip cast. (FSM dump in
/// FlintTweaks-fsms.txt shows this flow: Set Fire Flint picks the prefab/element, Flintstone
/// spawns + SetGroup + SetPt1, Flintstone 2 does SetHeroNailImbuement + SetPt2.)
///
/// Sound: *flint*-named clips at the hero (hornet_flintstone_ignite_antic,
/// hornet_flintstone_ignite, flint_state_ambient_effect_option_loop) are suppressed while
/// Volt is active and replaced once per cast with the lightning hit sound from
/// Effects.LightningHitEffects. Fail-open everywhere: any resolution failure leaves vanilla
/// FX/sound untouched.
/// </summary>
internal static class VoltCastFxState
{
    private static ManualLogSource? _log;
    private static HeroController? _castHero;
    private static HeroNailImbuement? _castImbuement;

    /// <summary>While true, the Volt GetCurrentElement remap postfix stands down.</summary>
    internal static bool SuppressRemap { get; private set; }

    internal static void SetSuppressRemap(bool value) => SuppressRemap = value;

    /// <summary>
    /// While true, the cast-burst spawn swap stands down. Set while spawning unrelated pooled
    /// effects (e.g. the zap hit effect on a slash) whose prefab name is not ours to swap.
    /// </summary>
    internal static bool SuppressCastSpawnSwap { get; private set; }

    internal static void SetSuppressCastSpawnSwap(bool value) => SuppressCastSpawnSwap = value;

    // Fire cast clone -> poison cast clone spawned in its place.
    private static readonly Dictionary<PlayParticleEffects, PlayParticleEffects> SwappedPairs = new();

    // True while we stop the fire clone inside the swap, so the stop-redirect patch below
    // does not also stop the poison clone we just started.
    private static bool _inFireStop;

    private static float _soundSwapUntil;
    private static bool _zapPlayedForCast;
    private static bool _secondPlayedForCast;

    private static bool _zapResolved;
    private static AudioEventRandom _zapHitSounds;
    private static AudioClip? _zapFirstClip;

    private static bool _rodResolved;
    private static AudioEventRandom _rodHitSounds;
    private static AudioClip? _rodFirstClip;

    // Exact-variant poison cast prefabs by element, cached only when the variant
    // matches the preferred element (Poison vs PoisonSalt prefabs are not
    // interchangeable: a wrong-variant burst never emits). Fallback picks are not
    // cached, so a later Salt Satchel change can still resolve its own variant.
    private static readonly Dictionary<NailElements, GameObject> PoisonCastPrefabs = new();

    private static readonly List<ParticleSystem> ZapSystems = new();
    private static bool _zapSystemsCached;

    // Bubble systems disabled in swapped-in poison cast clones, restored at cast
    // end so the pooled poison prefab plays normally again for a native Pollip cast.
    private static readonly HashSet<ParticleSystem> DisabledCastBubbles = new();

    // "zap particle" systems removed from Pt2 Finger_Blade bursts, restored at
    // cast end so the pooled prefab plays normally again in other contexts.
    private static readonly HashSet<ParticleSystem> DisabledPt2ZapParticles = new();

    // Brightening for the kept poison cast systems: originals snapshotted at swap
    // time and restored at cast end, same lifecycle as DisabledCastBubbles above.
    private sealed class CastTintSnapshot
    {
        public ParticleSystem Ps = null!;
        public ParticleSystem.MinMaxGradient StartColor;
        public bool HasColorOverLifetime;
        public ParticleSystem.MinMaxGradient ColorOverLifetimeColor;
    }

    private static readonly Dictionary<ParticleSystem, CastTintSnapshot> CastTints = new();
    private const float CastFlameBrightenAmount = 0.85f;

    // Pt2 dedicated burst prefab, resolved by name on first successful Pt2 (see
    // PlayFingerBladeZapBurst); only cached once found so a too-early cast can retry.
    private static GameObject? _fingerBladeZapBurstPrefab;

    internal static void Init(ManualLogSource log) => _log = log;

    private static bool DebugLogOn => FlintTweaksPlugin.LogParticles?.Value ?? false;

    private static void Log(string message)
    {
        if (DebugLogOn)
        {
            _log?.LogInfo(message);
        }
    }

    internal static void LogException(string where, Exception e)
    {
        Log($"[Dbg] Volt cast FX swap exception in {where}: {e.GetType().Name}: {e.Message}");
    }

    internal static void LogSetGroupRemap(NailElements from, NailElements to)
    {
        Log($"[Dbg] Volt cast FX: SetGroup {from} -> {to}");
    }

    internal static void NoteImbuement(HeroNailImbuement imbuement)
    {
        _castImbuement = imbuement;
        _castHero = imbuement.GetComponent<HeroController>();
    }

    internal static void BeginCast(HeroNailImbuement? imbuement = null, bool resetZap = true)
    {
        if (imbuement != null)
        {
            NoteImbuement(imbuement);
        }

        _soundSwapUntil = Time.realtimeSinceStartup + 2f;
        if (resetZap)
        {
            _zapPlayedForCast = false;
            _secondPlayedForCast = false;
        }
    }

    /// <summary>
    /// If <paramref name="fireClone"/> is the fire cast-burst clone, plays the poison variant
    /// instead and cleans up the fire clone. Returns true when swapped.
    /// </summary>
    internal static bool TrySwapFireCast(PlayParticleEffects fireClone)
    {
        if (fireClone == null || SuppressCastSpawnSwap)
        {
            return false;
        }

        // The PlayParticleEffects component may sit on a child of the spawned clone rather
        // than its root, so match on the full hierarchy path, not just the object name.
        string rootPath = FullPathOf(fireClone.transform);
        if (!rootPath.Contains("Flint Effects") || rootPath.Contains("Poison"))
        {
            return false;
        }

        bool featureActive = VoltFilamentNailState.IsFeatureActive();
        Log($"[Dbg] Volt cast FX swap check: '{rootPath}' featureActive={featureActive}");
        if (!featureActive)
        {
            return false;
        }

        HeroNailImbuement? imbuement = ResolveImbuement();
        if (imbuement == null)
        {
            Log($"[Dbg] Volt cast FX swap check: '{rootPath}' skipped, imbuement not resolved");
            return false;
        }

        PlayParticleEffects? poisonPrefab = ResolvePoisonHeroParticles(imbuement);
        if (poisonPrefab == null)
        {
            Log($"[Dbg] Volt cast FX swap: poison prefab not found, leaving '{rootPath}' as fire");
            return false;
        }

        // Guard the nested ObjectPool.Spawn postfix: the swapped-in poison clone must
        // not be mistaken for a native Pollip cast (which would re-reset the zap sound
        // flags and re-disable its bubbles).
        bool wasSuppressedSwap = SuppressCastSpawnSwap;
        SetSuppressCastSpawnSwap(true);
        PlayParticleEffects poisonClone;
        try
        {
            poisonClone =
                ObjectPoolExtensions.Spawn<PlayParticleEffects>(poisonPrefab, RootOf(fireClone.transform).position);
        }
        finally
        {
            SetSuppressCastSpawnSwap(wasSuppressedSwap);
        }
        if (poisonClone == null)
        {
            Log($"[Dbg] Volt cast FX swap check: '{rootPath}' skipped, poison spawn returned null");
            return false;
        }

        SwappedPairs[fireClone] = poisonClone;

        // A fresh cast re-arms the sound swap; a swap detected without a preceding SetElement
        // prefix (window already expired) also starts from a clean state.
        bool windowExpired = Time.realtimeSinceStartup > _soundSwapUntil;
        BeginCast(imbuement, resetZap: windowExpired);

        poisonClone.PlayParticleSystems();

        _inFireStop = true;
        try
        {
            fireClone.StopParticleSystems();
            fireClone.ClearParticleSystems();
        }
        finally
        {
            _inFireStop = false;
        }

        try
        {
            ObjectPoolExtensions.Recycle(fireClone.gameObject);
        }
        catch
        {
            // Leaving the stopped clone active is harmless; never break the cast.
        }

        Log(
            $"[Dbg] Volt cast FX swap: '{rootPath}' -> '{poisonClone.gameObject.name}' "
            + $"(prefab '{poisonPrefab.gameObject.name}')");
        return true;
    }

    /// <summary>
    /// StopParticleSystems prefix: when the game stops the fire clone we recycled, stop the
    /// poison clone playing in its place instead.
    /// </summary>
    internal static bool StopPrefix(PlayParticleEffects instance)
    {
        if (_inFireStop || instance == null)
        {
            return true;
        }

        if (SwappedPairs.TryGetValue(instance, out PlayParticleEffects? poison))
        {
            SwappedPairs.Remove(instance);
            if (poison != null)
            {
                poison.StopParticleSystems();
            }

            return false;
        }

        return true;
    }

    /// <summary>
    /// Sound swap decision for one AudioSource play. Returns true when the original play must
    /// be suppressed (the zap sound has been played instead).
    ///
    /// Only *flint*-named clips are ever suppressed (identified from suppression logs:
    /// hornet_flintstone_ignite_antic, hornet_flintstone_ignite,
    /// flint_state_ambient_effect_option_loop). The previous "suppress everything in the cast
    /// window" version also ate unrelated hero sounds ("a18") and left the cast effectively
    /// silent, because the zap tick clip is quiet. The zap replacement plays once per cast
    /// (reset in SetElement); further flint sounds in the same cast are suppressed silently.
    /// Poison ignite clips (hornet_poisonstone_ignite*) are suppressed too, per user request.
    /// Exception: a native Pollip cast (vanilla element Poison) keeps its original sounds -
    /// the zap replacements are layered on top instead of suppressing them, so both the
    /// poison cast sounds and the lightning sounds are heard.
    /// </summary>
    internal static bool ShouldSuppressAndZap(AudioSource source, AudioClip? clip)
    {
        // Diagnostic: record everything audible at the hero during the cast window so the
        // poison variant's ignite clip name is visible in the log for the next iteration.
        if (_castHero != null && clip != null && DebugLogOn
            && Time.realtimeSinceStartup <= _soundSwapUntil
            && Vector3.Distance(source.transform.position, _castHero.transform.position) <= 6f)
        {
            Log($"[Dbg] Volt cast sound heard: '{clip.name}'");
        }

        // Outside a cast's sound window nothing is suppressed: the per-cast zap flags
        // are consumed by the last cast, so without this gate an unrelated flint/ignite
        // clip near the hero (enemy attack, ambient loop restart) would be eaten
        // silently until the next cast re-arms them.
        if (Time.realtimeSinceStartup > _soundSwapUntil)
        {
            return false;
        }

        if (clip == null
            || (clip.name.IndexOf("flint", StringComparison.OrdinalIgnoreCase) < 0
                && clip.name.IndexOf("poisonstone_ignite", StringComparison.OrdinalIgnoreCase) < 0))
        {
            return false;
        }

        if (_castHero == null)
        {
            return false;
        }

        if (!VoltFilamentNailState.IsFeatureActive())
        {
            return false;
        }

        // The fire cast sound plays at the hero; ignore distant flint sounds from enemies.
        if (Vector3.Distance(source.transform.position, _castHero.transform.position) > 6f)
        {
            return false;
        }

        if (IsZapClip(clip))
        {
            _zapPlayedForCast = true;
            return false;
        }

        // Native Pollip cast: layered instead of suppressed (both sounds should play).
        HeroNailImbuement? imbuement = _castImbuement ?? ResolveImbuement();
        bool nativePoison = imbuement != null
            && VoltFilamentNailState.IsFlintslateImbuementActive(imbuement, includeNailArt: true)
            && !VoltFilamentNailState.IsVoltRemappedFire(imbuement, includeNailArt: true);

        // Two sounds per cast, deliberately different: the first cast sound (antic) gets the
        // lightning-hit sound, the ambient-loop sound gets the Lightning Rod zap burst.
        // Reset happens at cast spawn, so neither repeats within a cast.
        string? played = null;
        bool isAntic = clip.name.IndexOf("_antic", StringComparison.OrdinalIgnoreCase) >= 0;
        bool isAmbient = clip.name.IndexOf("ambient", StringComparison.OrdinalIgnoreCase) >= 0;
        if (isAntic && !_zapPlayedForCast)
        {
            if (!ResolveZapSound())
            {
                return false;
            }

            _zapPlayedForCast = true;
            _zapHitSounds.SpawnAndPlayOneShot(source.transform.position);
            played = _zapFirstClip?.name;
            if (nativePoison)
            {
                Log($"[Dbg] Volt cast sound layer: kept '{clip.name}' + played '{played}' (native poison)");
                return false;
            }
        }
        else if (isAmbient && !_secondPlayedForCast)
        {
            if (!ResolveRodSound())
            {
                return false;
            }

            _secondPlayedForCast = true;
            _rodHitSounds.SpawnAndPlayOneShot(source.transform.position);
            played = _rodFirstClip?.name;
            if (nativePoison)
            {
                Log($"[Dbg] Volt cast sound layer: kept '{clip.name}' + played '{played}' (native poison)");
                return false;
            }
        }

        if (nativePoison)
        {
            // Main ignite etc.: original plays as-is (zap already layered at the
            // antic/ambient triggers above).
            return false;
        }

        Log(
            $"[Dbg] Volt cast sound swap: suppressed '{clip.name}' "
            + $"-> played '{played ?? "<silent>"}'");
        return true;
    }


    private static string FullPathOf(Transform t)
    {
        var parts = new List<string>();
        for (Transform? cur = t; cur != null; cur = cur.parent)
        {
            parts.Add(cur.name);
        }

        parts.Reverse();
        return string.Join("/", parts);
    }

    private static Transform RootOf(Transform t)
    {
        Transform root = t;
        while (root.parent != null)
        {
            root = root.parent;
        }

        return root;
    }

    /// <summary>
    /// ObjectPool.Spawn postfix swap: the fire cast burst clone ("Flint Effects(Clone)") is
    /// spawned by the Tool Attacks FSM from the global pool, not via PlayParticleSystems, so
    /// intercepting the spawn itself is the reliable point: recycle the fire clone in the
    /// same frame (before anything renders) and hand the caller the poison clone instead.
    /// </summary>
    internal static void SwapCastAtSpawn(ref GameObject spawned, GameObject? spawnedPrefab = null)
    {
        try
        {
            if (spawned == null || SuppressCastSpawnSwap)
            {
                return;
            }

            string spawnedName = spawned.name;
            if (!spawnedName.StartsWith("Flint Effects", StringComparison.Ordinal))
            {
                return;
            }

            if (spawnedName.Contains("Poison"))
            {
                // Native Pollip cast clone (already poison): under Volt, brighten its
                // kept systems like the swapped-in clone so the cast flames match the
                // Volt presentation instead of staying saturated.
                HeroNailImbuement? nativeImbuement = ResolveImbuement();
                if (nativeImbuement != null
                    && VoltFilamentNailState.IsFlintslateImbuementActive(nativeImbuement, includeNailArt: true))
                {
                    // Per-cast sound flag reset (the swapped-fire path does the same
                    // below): without it, chained native casts suppress silently
                    // after the first one instead of replaying the zap sounds.
                    BeginCast(nativeImbuement, resetZap: true);
                    DisableBubbles(spawned);
                }

                return;
            }

            bool featureActive = VoltFilamentNailState.IsFeatureActive();
            Log(
                $"[Dbg] Volt cast FX spawn check: '{spawnedName}' featureActive={featureActive} "
                + $"prefabEffects=[{(spawnedPrefab != null ? DescribeEffectElements(spawnedPrefab) : "<no prefab arg>")}]");
            if (!featureActive)
            {
                return;
            }

            GameObject? poisonPrefab = ResolvePoisonCastPrefab();
            if (poisonPrefab == null)
            {
                return;
            }

            // Guard the nested spawn postfix (see TrySwapFireCast): without this the
            // poison clone is treated as a native Pollip cast and BeginCast(resetZap)
            // plus a second DisableBubbles run on it.
            bool wasSuppressedSwap = SuppressCastSpawnSwap;
            SetSuppressCastSpawnSwap(true);
            GameObject? poison;
            try
            {
                poison =
                    ObjectPoolExtensions.Spawn(poisonPrefab, spawned.transform.position, spawned.transform.rotation);
            }
            finally
            {
                SetSuppressCastSpawnSwap(wasSuppressedSwap);
            }
            if (poison == null)
            {
                Log($"[Dbg] Volt cast FX spawn check: '{spawnedName}' skipped, poison spawn returned null");
                return;
            }

            // No manual playing: the FSM calls FlintUseEffects.SetGroup/SetPt1/SetPt2 on the
            // spawned clone, and the SetGroup prefix below remaps the element to Poison so
            // the poison clone plays its own Poison group (Pt1 burst, Pt2 final burst, tint
            // slash sprites) exactly like a native Pollip cast.
            DisableBubbles(poison);

            ObjectPoolExtensions.Recycle(spawned);
            spawned = poison;
            _log?.LogInfo("Volt cast FX swap: fire cast clone replaced with poison clone");

            // SetElement normally arms the sound window for this cast; arm it here too in case
            // the spawn happens on a path without it. Resetting the zap flags HERE is required:
            // runtime log order per cast is spawn -> ignite_antic -> Pt1 -> ambient loop, so
            // the antic/ambient replacement sounds only play if the per-cast flags are cleared
            // at spawn (with resetZap:false they stay consumed after the first cast and every
            // later cast's sounds are suppressed silently - regression from a prior change).
            BeginCast(null, resetZap: true);

            Log($"[Dbg] Volt cast FX swap (spawn): '{spawnedName}' -> '{poison.name}'");
        }
        catch (Exception e)
        {
            LogException(nameof(SwapCastAtSpawn), e);
        }
    }

    /// <summary>
    /// The element Pollip would present right now: vanilla current element (Volt remap
    /// suppressed) with Fire/FireSalt mapped to Poison/PoisonSalt. With Salt Satchel equipped
    /// this is PoisonSalt, which matters because the cast effect prefabs exist in per-element
    /// variants gated by HeroNailImbuementEffect.nailElement.
    /// </summary>
    private static NailElements MappedCurrentElement(HeroNailImbuement imbuement)
    {
        NailElements vanilla;
        bool wasSuppressed = SuppressRemap;
        SuppressRemap = true;
        try
        {
            vanilla = imbuement.GetCurrentElement(includeNailArt: true);
        }
        finally
        {
            SuppressRemap = wasSuppressed;
        }

        return vanilla switch
        {
            NailElements.Fire => NailElements.Poison,
            NailElements.FireSalt => NailElements.PoisonSalt,
            _ => vanilla,
        };
    }

    private static string DescribeEffectElements(GameObject go)
    {
        try
        {
            FieldInfo? field = AccessTools.Field(typeof(HeroNailImbuementEffect), "nailElement");
            var parts = new List<string>();
            foreach (HeroNailImbuementEffect effect in go.GetComponentsInChildren<HeroNailImbuementEffect>(true))
            {
                parts.Add(field?.GetValue(effect)?.ToString() ?? "?");
            }

            return parts.Count > 0 ? string.Join(",", parts) : "<none>";
        }
        catch
        {
            return "<error>";
        }
    }

    /// <summary>
    /// Only the bubble systems in the swapped-in poison clone are emission-stopped and
    /// renderer-disabled (per user request to reuse the rest of the Pollip cast effect):
    /// the Pt1/Pt2 flame systems keep playing like a native Pollip cast but brightened
    /// toward white, with the Parry Thread Zap particles and Finger_Blade burst layered
    /// on at the Pt1/Pt2 moments (see the SetPt1/SetPt2 postfixes). Disabled systems
    /// and brightened colours are restored at cast end (StopZapParticles) so the pooled
    /// prefab is clean for native Pollip reuse.
    /// </summary>
    private static void DisableBubbles(GameObject poisonClone)
    {
        try
        {
            int disabled = 0;
            int brightened = 0;
            foreach (ParticleSystem ps in poisonClone.GetComponentsInChildren<ParticleSystem>(true))
            {
                if (ps == null)
                {
                    continue;
                }

                if (!IsBubbleSystem(ps.transform, poisonClone.transform))
                {
                    BrightenCastSystem(ps);
                    brightened++;
                    continue;
                }

                ParticleSystem.EmissionModule emission = ps.emission;
                emission.enabled = false;
                if (ps.GetComponent<ParticleSystemRenderer>() is { } renderer)
                {
                    renderer.enabled = false;
                }

                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                DisabledCastBubbles.Add(ps);
                disabled++;
            }

            Log($"[Dbg] Volt cast FX: disabled {disabled} bubble systems, brightened {brightened} poison cast systems");
        }
        catch (Exception e)
        {
            LogException(nameof(DisableBubbles), e);
        }
    }

    private static void BrightenCastSystem(ParticleSystem ps)
    {
        if (!CastTints.TryGetValue(ps, out CastTintSnapshot? snapshot))
        {
            snapshot = new CastTintSnapshot
            {
                Ps = ps,
                StartColor = ps.main.startColor,
                HasColorOverLifetime = ps.colorOverLifetime.enabled,
                ColorOverLifetimeColor = ps.colorOverLifetime.color,
            };
            CastTints[ps] = snapshot;
        }

        ParticleSystem.MainModule main = ps.main;
        main.startColor = VoltSlashFxState.MixedToward(
            snapshot.StartColor, Color.white, CastFlameBrightenAmount);
        if (snapshot.HasColorOverLifetime)
        {
            ParticleSystem.ColorOverLifetimeModule colorOverLifetime = ps.colorOverLifetime;
            colorOverLifetime.color = VoltSlashFxState.MixedToward(
                snapshot.ColorOverLifetimeColor, Color.white, CastFlameBrightenAmount);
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

    /// <summary>
    /// Safety net for casts interrupted without SetEnd (death, scene change): the next
    /// cast's SetElement prefix calls this so pooled poison/FingerBlade instances are
    /// not left with bubbles disabled or colours brightened for vanilla reuse.
    /// </summary>
    internal static void RestoreCastLeftovers() => RestoreDisabledCastBubbles();

    private static void RestoreDisabledCastBubbles()
    {
        try
        {
            foreach (CastTintSnapshot snapshot in CastTints.Values)
            {
                if (snapshot.Ps == null)
                {
                    continue;
                }

                ParticleSystem.MainModule main = snapshot.Ps.main;
                main.startColor = snapshot.StartColor;
                if (snapshot.HasColorOverLifetime)
                {
                    ParticleSystem.ColorOverLifetimeModule colorOverLifetime = snapshot.Ps.colorOverLifetime;
                    colorOverLifetime.color = snapshot.ColorOverLifetimeColor;
                }
            }

            CastTints.Clear();

            DisabledCastBubbles.RemoveWhere(ps => ps == null);
            foreach (ParticleSystem ps in DisabledCastBubbles)
            {
                ParticleSystem.EmissionModule emission = ps.emission;
                emission.enabled = true;
                if (ps.GetComponent<ParticleSystemRenderer>() is { } renderer)
                {
                    renderer.enabled = true;
                }
            }

            DisabledCastBubbles.Clear();

            DisabledPt2ZapParticles.RemoveWhere(ps => ps == null);
            foreach (ParticleSystem ps in DisabledPt2ZapParticles)
            {
                ParticleSystem.EmissionModule emission = ps.emission;
                emission.enabled = true;
                if (ps.GetComponent<ParticleSystemRenderer>() is { } renderer)
                {
                    renderer.enabled = true;
                }
            }

            DisabledPt2ZapParticles.Clear();
        }
        catch (Exception e)
        {
            LogException(nameof(RestoreDisabledCastBubbles), e);
        }
    }

    private static List<ParticleSystem> GetZapSystems()
    {
        if (_zapSystemsCached)
        {
            return ZapSystems;
        }

        _zapSystemsCached = true;

        try
        {
            HeroController? hero = _castHero ?? ResolveImbuement()?.GetComponent<HeroController>();
            Transform? zapRoot = hero?.transform.Find("Special Attacks/Parry Thread Zap");
            if (zapRoot != null)
            {
                ZapSystems.AddRange(zapRoot.GetComponentsInChildren<ParticleSystem>(true));
                Log($"[Dbg] Volt cast FX: Parry Thread Zap systems={ZapSystems.Count}");
            }
            else
            {
                Log("[Dbg] Volt cast FX: Parry Thread Zap not found");
            }
        }
        catch (Exception e)
        {
            LogException(nameof(GetZapSystems), e);
        }

        return ZapSystems;
    }

    internal static void PlayZapParticles(bool force = false) =>
        PlayZapSystems(_ => true, force);

    // Pt1 particle scale.
    private const float Pt1CountScale = 0.5f;

    /// <summary>
    /// Pt1 moment: play the Parry Thread Zap systems except the "zap particle" one (Pt2's),
    /// with each particle randomly picking fully white or pale pink - so every cast mixes
    /// both colours within the burst instead of one solid colour per cast - at half
    /// particle count. Originals are snapshotted by the tint infrastructure and restored
    /// at SetEnd (StopZapParticles). Falls back to all systems if the exclusion would
    /// leave nothing to play. The same zaps are replayed at Pt2 (PlayZapParticlesAtPt2).
    /// </summary>
    internal static void PlayZapParticlesAtPt1() =>
        PlayZapParticlesCore("Pt1 white/pink random per particle");

    /// <summary>Pt2 moment: replay the Pt1 zap particles alongside the Finger_Blade burst.</summary>
    internal static void PlayZapParticlesAtPt2() =>
        PlayZapParticlesCore("Pt2 zap particles (Pt1 zaps)");

    private static void PlayZapParticlesCore(string logMessage)
    {
        // Tinting runs before PlayZapSystems' own guard; keep failures here from
        // propagating into the FSM (SetPt1/SetPt2 postfixes are presentation-only).
        try
        {
            TintPt1Systems(ps => !IsZapParticle(ps));
            if (!PlayZapSystems(ps => !IsZapParticle(ps), force: false))
            {
                TintPt1Systems(_ => true);
                PlayZapSystems(_ => true, force: false);
            }

            Log($"[Dbg] Volt cast FX: {logMessage}");
        }
        catch (Exception e)
        {
            LogException(nameof(PlayZapParticlesCore), e);
        }
    }

    private static void TintPt1Systems(Func<ParticleSystem, bool> include)
    {
        foreach (ParticleSystem ps in GetZapSystems())
        {
            if (ps != null && include(ps))
            {
                VoltSlashFxState.TintZapEffectRandomPerParticle(ps.gameObject, Pt1CountScale);
            }
        }
    }

    /// <summary>
    /// Pt2 moment (per user request): spawn the Finger_Blade_Zap_Burst effect at the hero
    /// for the final cast burst, instead of the Parry Thread Zap "zap particle". The effect
    /// is looked up by exact name among loaded assets, retried per cast until found (it
    /// lives in the shared-effects bundle loaded for gameplay), and that lookup is the
    /// whole story: if it is not found or fails to spawn, Pt2 plays nothing and the failure
    /// is logged - there is deliberately no fallback substitute effect. The spawn is guarded
    /// from the cast-burst swap and the effect's own particle players are kicked like the
    /// F6 preview does.
    /// </summary>
    internal static void PlayFingerBladeZapBurst()
    {
        try
        {
            if (!VoltFilamentNailState.IsFeatureActive())
            {
                return;
            }

            GameObject? prefab = ResolveFingerBladeZapBurst();
            HeroController? hero = _castHero ?? ResolveImbuement()?.GetComponent<HeroController>();
            if (prefab == null || hero == null)
            {
                Log("[Dbg] Volt cast FX: Finger_Blade_Zap_Burst not available at Pt2, playing nothing");
                return;
            }

            Vector3 position = hero.transform.position;
            position.z = prefab.transform.localPosition.z;

            bool wasSuppressed = SuppressCastSpawnSwap;
            SetSuppressCastSpawnSwap(true);
            GameObject? spawned;
            try
            {
                spawned = ObjectPoolExtensions.Spawn(prefab, position, Quaternion.identity);
            }
            finally
            {
                SetSuppressCastSpawnSwap(wasSuppressed);
            }

            if (spawned == null)
            {
                Log("[Dbg] Volt cast FX: Finger_Blade_Zap_Burst spawn returned null at Pt2, playing nothing");
                return;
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

            DisableZapParticleSystems(spawned);

            Log($"[Dbg] Volt cast FX: spawned Finger_Blade_Zap_Burst at Pt2");
        }
        catch (Exception e)
        {
            LogException(nameof(PlayFingerBladeZapBurst), e);
        }
    }

    /// <summary>
    /// Removes the "zap particle" systems (e.g. "zap particle (2)") from a spawned
    /// Finger_Blade burst: emission/renderer off and cleared in the same frame after
    /// the players are kicked, so they never render. Tracked for restore at cast end.
    /// </summary>
    private static void DisableZapParticleSystems(GameObject spawned)
    {
        int disabled = 0;
        foreach (ParticleSystem ps in spawned.GetComponentsInChildren<ParticleSystem>(true))
        {
            if (ps == null
                || ps.name.IndexOf("zap particle", StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            ParticleSystem.EmissionModule emission = ps.emission;
            emission.enabled = false;
            if (ps.GetComponent<ParticleSystemRenderer>() is { } renderer)
            {
                renderer.enabled = false;
            }

            ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            ps.Clear();
            DisabledPt2ZapParticles.Add(ps);
            disabled++;
        }

        Log($"[Dbg] Volt cast FX: disabled {disabled} zap particle system(s) at Pt2");
    }

    private static GameObject? ResolveFingerBladeZapBurst()
    {
        if (_fingerBladeZapBurstPrefab != null)
        {
            return _fingerBladeZapBurstPrefab;
        }

        foreach (GameObject go in Resources.FindObjectsOfTypeAll<GameObject>())
        {
            if (go != null && !go.scene.isLoaded && go.name == "Finger_Blade_Zap_Burst")
            {
                _fingerBladeZapBurstPrefab = go;
                Log("[Dbg] Volt cast FX: Finger_Blade_Zap_Burst prefab resolved");
                return go;
            }
        }

        Log("[Dbg] Volt cast FX: Finger_Blade_Zap_Burst not found in loaded assets (yet)");
        return null;
    }

    private static bool IsZapParticle(ParticleSystem ps) =>
        ps != null && ps.name.IndexOf("zap particle", StringComparison.OrdinalIgnoreCase) >= 0;

    private static bool PlayZapSystems(Func<ParticleSystem, bool> include, bool force)
    {
        try
        {
            if (!force && !VoltFilamentNailState.IsFeatureActive())
            {
                return false;
            }

            int played = 0;
            foreach (ParticleSystem ps in GetZapSystems())
            {
                if (ps == null || !include(ps))
                {
                    continue;
                }

                for (Transform t = ps.transform; t != null; t = t.parent)
                {
                    t.gameObject.SetActive(true);
                }

                ParticleSystem.EmissionModule emission = ps.emission;
                emission.enabled = true;
                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                ps.Play(true);
                played++;
            }

            Log($"[Dbg] Volt cast FX: played {played} zap systems");
            return played > 0;
        }
        catch (Exception e)
        {
            LogException(nameof(PlayZapSystems), e);
            return false;
        }
    }

    internal static void StopZapParticles()
    {
        try
        {
            // Restore Pt1 tint/count snapshots (and any due slash tints) at cast end.
            // Isolated so a tint-restore failure cannot skip the bubble restore below.
            try
            {
                VoltSlashFxState.RestoreAllTints();
            }
            catch (Exception e)
            {
                LogException(nameof(StopZapParticles) + ".RestoreAllTints", e);
            }

            RestoreDisabledCastBubbles();

            if (!VoltFilamentNailState.IsFeatureActive())
            {
                return;
            }

            foreach (ParticleSystem ps in GetZapSystems())
            {
                if (ps != null)
                {
                    ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                }
            }
        }
        catch (Exception e)
        {
            LogException(nameof(StopZapParticles), e);
        }
    }

    /// <summary>
    /// Finds the "Flint Effects Poison" prefab variant whose HeroNailImbuementEffect element
    /// matches what Pollip would present now. Several same-named assets can be loaded (plain
    /// Poison and PoisonSalt variants); picking the wrong one leaves its activateObjects
    /// inactive and the burst never emits, which is exactly what the first swap attempt hit.
    /// Falls back to any config referencing the prefab by that name, then an inactive pooled
    /// instance already in the scene.
    /// </summary>
    private static GameObject? ResolvePoisonCastPrefab()
    {
        try
        {
            HeroNailImbuement? imbuement = ResolveImbuement();
            NailElements preferred = imbuement != null
                ? MappedCurrentElement(imbuement)
                : NailElements.PoisonSalt;

            if (PoisonCastPrefabs.TryGetValue(preferred, out GameObject? cached))
            {
                return cached;
            }

            var assets = new List<GameObject>();
            foreach (GameObject go in UnityEngine.Resources.FindObjectsOfTypeAll<GameObject>())
            {
                if (go != null && go.name == "Flint Effects Poison" && !go.scene.isLoaded)
                {
                    assets.Add(go);
                }
            }

            foreach (GameObject asset in assets)
            {
                string elements = DescribeEffectElements(asset);
                Log($"[Dbg] Volt poison prefab candidate: effects=[{elements}] preferred={preferred}");
                if (elements.Contains(preferred.ToString()))
                {
                    PoisonCastPrefabs[preferred] = asset;
                    Log("[Dbg] Volt cast FX swap: poison cast prefab from loaded assets (matching variant)");
                    return asset;
                }
            }

            if (imbuement != null)
            {
                // Exact preferred-element config first (cacheable); any other element's
                // config is a fallback only and is deliberately not cached.
                PlayParticleEffects? preferredParticles = SafeConfigParticles(imbuement, preferred);
                if (preferredParticles != null
                    && preferredParticles.gameObject.name == "Flint Effects Poison")
                {
                    PoisonCastPrefabs[preferred] = preferredParticles.gameObject;
                    Log($"[Dbg] Volt cast FX swap: poison cast prefab from config '{preferredParticles.gameObject.name}'");
                    return preferredParticles.gameObject;
                }

                foreach (NailElements element in Enum.GetValues(typeof(NailElements)))
                {
                    PlayParticleEffects? particles = SafeConfigParticles(imbuement, element);
                    if (particles != null && particles.gameObject.name == "Flint Effects Poison")
                    {
                        Log("[Dbg] Volt cast FX swap: poison cast prefab from non-preferred config (uncached fallback)");
                        return particles.gameObject;
                    }
                }
            }

            if (assets.Count > 0)
            {
                Log("[Dbg] Volt cast FX swap: no preferred-variant asset, using first candidate (uncached fallback)");
                return assets[0];
            }

            foreach (GameObject go in UnityEngine.Resources.FindObjectsOfTypeAll<GameObject>())
            {
                if (go != null && go.name == "Flint Effects Poison(Clone)" && !go.activeInHierarchy)
                {
                    Log("[Dbg] Volt cast FX swap: poison cast prefab from inactive pooled instance");
                    return go;
                }
            }
        }
        catch (Exception e)
        {
            LogException(nameof(ResolvePoisonCastPrefab), e);
            return null;
        }

        Log("[Dbg] Volt cast FX swap: poison cast prefab not found");
        return null;
    }

    private static HeroNailImbuement? ResolveImbuement()
    {
        if (_castImbuement != null)
        {
            return _castImbuement;
        }

        if (_castHero != null && _castHero.NailImbuement != null)
        {
            return _castHero.NailImbuement;
        }

        HeroNailImbuement[] all = UnityEngine.Object.FindObjectsByType<HeroNailImbuement>(
            FindObjectsInactive.Include,
            FindObjectsSortMode.None);
        return all.Length > 0 ? all[0] : null;
    }

    /// <summary>
    /// Finds the PlayParticleEffects prefab the native poison cast uses. Prefers the config
    /// Pollip would select (vanilla current element with Fire->Poison mapping, remap
    /// suppressed so we see the un-remapped value), falling back to any config whose
    /// HeroParticles prefab is the poison one by name.
    /// </summary>
    private static PlayParticleEffects? ResolvePoisonHeroParticles(HeroNailImbuement imbuement)
    {
        try
        {
            NailElements preferred = MappedCurrentElement(imbuement);

            PlayParticleEffects? preferredParticles = SafeConfigParticles(imbuement, preferred);
            if (preferredParticles != null
                && preferredParticles.gameObject.name.Contains("Poison"))
            {
                return preferredParticles;
            }

            foreach (NailElements element in Enum.GetValues(typeof(NailElements)))
            {
                PlayParticleEffects? particles = SafeConfigParticles(imbuement, element);
                if (particles != null && particles.gameObject.name.Contains("Poison"))
                {
                    return particles;
                }
            }
        }
        catch
        {
            // Fall through: no swap is better than a broken cast.
        }

        return null;
    }

    private static PlayParticleEffects? SafeConfigParticles(HeroNailImbuement imbuement, NailElements element)
    {
        try
        {
            return imbuement.GetConfig(element)?.HeroParticles;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsZapClip(AudioClip clip)
    {
        if (_zapHitSounds.Clips == null)
        {
            return false;
        }

        foreach (AudioClip c in _zapHitSounds.Clips)
        {
            if (c == clip)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Second cast sound: Lightning Rod's zap burst clip.</summary>
    private static bool ResolveRodSound()
    {
        if (_rodResolved)
        {
            return _rodHitSounds.HasClips();
        }

        _rodResolved = true;

        try
        {
            foreach (AudioClip clip in UnityEngine.Resources.FindObjectsOfTypeAll<AudioClip>())
            {
                if (clip != null && clip.name == "projectile_zap_burst")
                {
                    _rodHitSounds = new AudioEventRandom
                    {
                        Clips = new[] { clip },
                        PitchMin = 1f,
                        PitchMax = 1f,
                        Volume = 1f,
                    };
                    _rodFirstClip = clip;
                    Log($"[Dbg] Volt cast sound: lightning rod zap sound resolved as '{clip.name}'");
                    return true;
                }
            }
        }
        catch
        {
            // Fall through: no second sound is better than a broken cast.
        }

        Log("[Dbg] Volt cast sound: lightning rod zap sound could not be resolved");
        return false;
    }

    /// <summary>
    /// Resolves the first cast sound: "zap_bug_pt2" (Silkspear/Silk Charge zap FX clip),
    /// per user choice after in-game preview. Falls back to the zap damage tag's tick clip,
    /// then the lightning hit-effects profile's damage sounds.
    /// </summary>
    private static bool ResolveZapSound()
    {
        if (_zapResolved)
        {
            return _zapHitSounds.HasClips();
        }

        _zapResolved = true;

        try
        {
            foreach (AudioClip clip in UnityEngine.Resources.FindObjectsOfTypeAll<AudioClip>())
            {
                if (clip != null && clip.name == "zap_bug_pt2")
                {
                    _zapHitSounds = new AudioEventRandom
                    {
                        Clips = new[] { clip },
                        PitchMin = 1f,
                        PitchMax = 1f,
                        Volume = 1f,
                    };
                    _zapFirstClip = clip;
                    Log($"[Dbg] Volt cast sound: first sound resolved as '{clip.name}'");
                    return true;
                }
            }
        }
        catch
        {
            // Fall back below.
        }

        try
        {
            DamageTag? tag = Gameplay.ZapDamageTag;
            if (tag != null)
            {
                FieldInfo? field = AccessTools.Field(typeof(DamageTag), "hitSounds");
                if (field?.GetValue(tag) is AudioEventRandom random && random.HasClips())
                {
                    _zapHitSounds = random;
                    _zapFirstClip = random.Clips[0];
                    Log($"[Dbg] Volt cast sound: zap hit sound resolved (tag) as '{_zapFirstClip?.name}'");
                    return true;
                }
            }
        }
        catch
        {
            // Fall back below.
        }

        try
        {
            EnemyHitEffectsProfile? profile = Effects.LightningHitEffects;
            FieldInfo? sectionField = profile != null
                ? AccessTools.Field(typeof(EnemyHitEffectsProfile), "FullEffects")
                : null;
            object? section = sectionField?.GetValue(profile);
            FieldInfo? soundsField = section != null
                ? AccessTools.Field(section.GetType(), "DamageSounds")
                : null;
            if (soundsField?.GetValue(section) is AudioEvent[] sounds && sounds.Length > 0
                && sounds[0].Clip != null)
            {
                AudioEvent first = sounds[0];
                _zapHitSounds = new AudioEventRandom
                {
                    Clips = new[] { first.Clip },
                    PitchMin = first.PitchMin,
                    PitchMax = first.PitchMax,
                    Volume = first.Volume,
                };
                _zapFirstClip = first.Clip;
                Log($"[Dbg] Volt cast sound: lightning hit sound resolved (profile) as '{_zapFirstClip?.name}'");
                return true;
            }
        }
        catch
        {
            // No zap sound: fail open and leave the fire cast sound alone.
        }

        Log("[Dbg] Volt cast sound: lightning hit sound could not be resolved, leaving cast sound as-is");
        return false;
    }
}

[HarmonyPatch]
internal static class VoltCastFxSwapPatch
{
    /// <summary>
    /// The actual presentation switch: FlintUseEffects picks its particle/tint group by this
    /// element. While Volt is active, present Fire as Poison here (the FSM element variable
    /// itself - and thus SetHeroNailImbuement's primary element - stays Fire).
    /// </summary>
    [HarmonyPrefix]
    [HarmonyPatch(typeof(FlintUseEffects), nameof(FlintUseEffects.SetGroup))]
    private static void SetGroupPrefix(ref NailElements element)
    {
        try
        {
            if (!VoltFilamentNailState.IsFeatureActive())
            {
                return;
            }

            NailElements remapped = element switch
            {
                NailElements.Fire => NailElements.Poison,
                NailElements.FireSalt => NailElements.PoisonSalt,
                _ => element,
            };
            if (remapped != element)
            {
                VoltCastFxState.LogSetGroupRemap(element, remapped);
                element = remapped;
            }
        }
        catch
        {
            // Presentation path only: never break the cast.
        }
    }
    [HarmonyPostfix]
    [HarmonyPatch(typeof(FlintUseEffects), nameof(FlintUseEffects.SetPt1))]
    private static void SetPt1Postfix()
    {
        VoltCastFxState.PlayZapParticlesAtPt1();
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(FlintUseEffects), nameof(FlintUseEffects.SetPt2))]
    private static void SetPt2Postfix()
    {
        VoltCastFxState.PlayFingerBladeZapBurst();
        VoltCastFxState.PlayZapParticlesAtPt2();
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(FlintUseEffects), nameof(FlintUseEffects.SetEnd))]
    private static void SetEndPostfix()
    {
        VoltCastFxState.StopZapParticles();
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(HeroNailImbuement), nameof(HeroNailImbuement.SetElement))]
    private static void SetElementPrefix(HeroNailImbuement __instance, NailElements element, bool setPrimary)
    {
        try
        {
            VoltCastFxState.NoteImbuement(__instance);
            if (!setPrimary || (element != NailElements.Fire && element != NailElements.FireSalt))
            {
                return;
            }

            if (!VoltFilamentNailState.IsFeatureActive())
            {
                return;
            }

            // Clear any leftover disabled bubbles/tints from an interrupted previous
            // cast (no SetEnd ran) before this cast's burst touches pooled instances.
            VoltCastFxState.RestoreCastLeftovers();

            // Arm the sound swap slightly before the cast burst spawns inside SetElement.
            VoltCastFxState.BeginCast(__instance, resetZap: false);
        }
        catch
        {
            // Debug/presentation path only: never break SetElement.
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(PlayParticleEffects), nameof(PlayParticleEffects.PlayParticleSystems))]
    private static bool PlayParticleSystemsPrefix(PlayParticleEffects __instance)
    {
        try
        {
            return !VoltCastFxState.TrySwapFireCast(__instance);
        }
        catch (Exception e)
        {
            VoltCastFxState.LogException(nameof(PlayParticleSystemsPrefix), e);
            return true;
        }
    }

    [HarmonyPostfix]
    [HarmonyPatch(
        typeof(ObjectPool),
        nameof(ObjectPool.Spawn),
        new[] { typeof(GameObject), typeof(Transform), typeof(Vector3), typeof(Quaternion), typeof(bool) })]
    private static void SpawnPostfix(ref GameObject __result, GameObject prefab)
    {
        VoltCastFxState.SwapCastAtSpawn(ref __result, prefab);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(PlayParticleEffects), nameof(PlayParticleEffects.StopParticleSystems))]
    private static bool StopParticleSystemsPrefix(PlayParticleEffects __instance)
    {
        try
        {
            return VoltCastFxState.StopPrefix(__instance);
        }
        catch
        {
            return true;
        }
    }
}

[HarmonyPatch]
internal static class VoltCastSoundPatch
{
    [HarmonyPrefix]
    [HarmonyPatch(typeof(AudioSource), nameof(AudioSource.PlayOneShot), new[] { typeof(AudioClip), typeof(float) })]
    private static bool PlayOneShotPrefix(AudioSource __instance, AudioClip clip)
    {
        try
        {
            return !VoltCastFxState.ShouldSuppressAndZap(__instance, clip);
        }
        catch
        {
            return true;
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(AudioSource), nameof(AudioSource.Play), new Type[0])]
    private static bool PlayPrefix(AudioSource __instance)
    {
        try
        {
            return !VoltCastFxState.ShouldSuppressAndZap(__instance, __instance.clip);
        }
        catch
        {
            return true;
        }
    }
}

