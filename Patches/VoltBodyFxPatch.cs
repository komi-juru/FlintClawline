using System;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace Silksong.FlintTweaks.Patches;

/// <summary>
/// Volt Filament body-imbuement particle removal (particles only, first step).
///
/// The cast burst is handled in <see cref="VoltCastFxSwapPatch"/>; this covers the looping
/// particles that stay on the hero while Flintslate's imbuement is active. Vanilla spawns them
/// in HeroNailImbuement.SetElement as
/// <c>config.HeroParticles.Spawn(transform.position)</c> + <c>PlayParticleSystems()</c>, where
/// the config is selected from GetCurrentElement - which the Volt remap has already turned
/// Fire/FireSalt into Poison/PoisonSalt, so the body loop is the poison one (runtime log:
/// "Flintstone Hornet poison loop Variant(Clone)/Pt Poison Bubble" /
/// "Pt Poison Bubbleback").
///
/// A postfix on SetElement stops, clears and recycles that freshly spawned clone in the same
/// frame and nulls the imbuement's spawnedParticles field, so nothing renders and the next
/// SetElement does not stop a pooled instance a second time. Everything else SetElement sets
/// up (primary element, imbuement timer, HeroFlashing, ExtraHeroLight) is left untouched for
/// now - those stay poison-presented until a later step addresses them.
///
/// Gating mirrors the cast swap: the Volt feature must be active and the *vanilla* (unremapped)
/// current element must be Fire/FireSalt, i.e. the poison presentation came from Volt's remap.
/// A native Pollip poison imbuement (primary Poison) keeps its body particles exactly like
/// vanilla. Fail-open everywhere: any failure leaves the vanilla particles alone.
/// </summary>
internal static class VoltBodyFxState
{
    private static ManualLogSource? _log;

    private static readonly FieldInfo? SpawnedParticlesField =
        AccessTools.Field(typeof(HeroNailImbuement), "spawnedParticles");

    private static readonly FieldInfo? ImbuedHeroLightRendererField =
        AccessTools.Field(typeof(HeroNailImbuement), "imbuedHeroLightRenderer");

    internal static void Init(ManualLogSource log) => _log = log;

    private static bool DebugLogOn => FlintTweaksPlugin.LogParticles?.Value ?? false;

    private static void Log(string message)
    {
        if (DebugLogOn)
        {
            _log?.LogInfo(message);
        }
    }

    internal static void SuppressBodyParticles(HeroNailImbuement imbuement)
    {
        try
        {
            if (SpawnedParticlesField == null || !VoltFilamentNailState.IsFeatureActive())
            {
                return;
            }

            // Read the vanilla element with the Volt remap suppressed: only a Fire/FireSalt
            // imbuement (which the remap presented as poison) gets its body particles removed.
            bool wasSuppressed = VoltCastFxState.SuppressRemap;
            NailElements vanilla;
            VoltCastFxState.SetSuppressRemap(true);
            try
            {
                vanilla = imbuement.GetCurrentElement(includeNailArt: true);
            }
            finally
            {
                VoltCastFxState.SetSuppressRemap(wasSuppressed);
            }

            if (vanilla != NailElements.Fire && vanilla != NailElements.FireSalt)
            {
                return;
            }

            if (SpawnedParticlesField.GetValue(imbuement) is not PlayParticleEffects spawned
                || spawned == null)
            {
                return;
            }

            string spawnedName = spawned.gameObject.name;

            // Same cleanup the cast swap uses for its fire clone: stop the listed systems
            // through the component first (fade group etc.), then stop every child system in
            // case a looping emitter is not in its particleEffects list, clear, and recycle
            // the still-same-frame clone before anything can render it. Deliberately do not
            // disable emission/renderers: the pooled instance must play normally again if a
            // later native poison imbuement spawns it.
            spawned.StopParticleSystems();
            foreach (ParticleSystem ps in spawned.GetComponentsInChildren<ParticleSystem>(true))
            {
                if (ps == null)
                {
                    continue;
                }

                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                ps.Clear();
            }

            spawned.ClearParticleSystems();

            try
            {
                ObjectPoolExtensions.Recycle(spawned.gameObject);
            }
            catch
            {
                // Leaving the stopped clone active is harmless; never break the imbuement.
            }

            SpawnedParticlesField.SetValue(imbuement, null);

            Log($"[Dbg] Volt body FX: suppressed hero body particles '{spawnedName}' (vanilla={vanilla})");
        }
        catch (Exception e)
        {
            Log($"[Dbg] Volt body FX exception: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// Brightens the imbued hero light colour under the Volt remap (same gate/factor as
    /// the slash tint): SetElement copies the remapped poison config's
    /// ExtraHeroLightColor onto the light renderer, which otherwise glows saturated
    /// purple around the body. Runs from the SetElement postfix, after vanilla set it.
    /// </summary>
    internal static void LightenBodyLight(HeroNailImbuement imbuement)
    {
        try
        {
            if (ImbuedHeroLightRendererField == null
                || !VoltFilamentNailState.IsVoltRemappedFire(imbuement, includeNailArt: true)
                || ImbuedHeroLightRendererField.GetValue(imbuement) is not SpriteRenderer renderer
                || renderer == null)
            {
                return;
            }

            renderer.color = VoltSlashFxState.LightenColor(renderer.color);
            Log("[Dbg] Volt body FX: lightened imbued hero light colour");
        }
        catch (Exception e)
        {
            Log($"[Dbg] Volt body FX light exception: {e.GetType().Name}: {e.Message}");
        }
    }
}

[HarmonyPatch]
internal static class VoltBodyFxPatch
{
    [HarmonyPostfix]
    [HarmonyPatch(typeof(HeroNailImbuement), nameof(HeroNailImbuement.SetElement))]
    private static void SetElementPostfix(HeroNailImbuement __instance)
    {
        VoltBodyFxState.SuppressBodyParticles(__instance);
        VoltBodyFxState.LightenBodyLight(__instance);
    }
}

/// <summary>
/// Brightens the hero's repeating flash colour under the Volt remap - the purple blinking
/// on Hornet's body while imbued. SetElement starts the repeating flash from the remapped
/// poison config's HeroFlashing colour; this prefix lightens that colour (same factor as
/// the slash tint) only when the flash is repeating, on the hero, and the Volt remap is
/// presenting Fire as Poison. Single flashes (damage etc.) and native Pollip imbuement
/// flashes are untouched.
/// </summary>
[HarmonyPatch]
internal static class VoltBodyFlashPatch
{
    [HarmonyPrefix]
    [HarmonyPatch(
        typeof(SpriteFlash),
        nameof(SpriteFlash.Flash),
        new[]
        {
            typeof(Color), typeof(float), typeof(float), typeof(float), typeof(float),
            typeof(float), typeof(bool), typeof(int), typeof(int), typeof(bool),
        })]
    private static void FlashPrefix(SpriteFlash __instance, ref Color flashColour, bool repeating)
    {
        try
        {
            if (!repeating || __instance == null)
            {
                return;
            }

            HeroController? hero = __instance.GetComponent<HeroController>();
            if (hero?.NailImbuement == null
                || !VoltFilamentNailState.IsVoltRemappedFire(hero.NailImbuement, includeNailArt: true))
            {
                return;
            }

            flashColour = VoltSlashFxState.LightenColor(flashColour);
        }
        catch
        {
            // Presentation path only: never break the flash.
        }
    }
}
