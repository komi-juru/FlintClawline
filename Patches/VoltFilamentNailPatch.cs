using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using GlobalSettings;
using HarmonyLib;
using UnityEngine;

namespace Silksong.FlintTweaks.Patches;

/// <summary>
/// Applies Volt Filament's lightning damage to plain nail attacks while Flintslate is active.
///
/// Vanilla applies zap ticks only to Silk Skill tools: <see cref="DamageEnemies.ZapDamageTicks"/>
/// returns the representing tool's ticks when the damager has a representing tool, and the
/// damager's own serialized <c>zapDamageTicks</c> field otherwise. Nail damagers have no
/// representing tool and that field is 0, so plain attacks never zap.
///
/// This syncs that field on every slash start, gated on:
///   * [VoltFilament.Nail] Enabled in the config, and DamageTicks &gt; 0
///   * Volt Filament (ZapImbuementTool) equipped
///   * Flintslate's timed imbuement active on the nail (Fire/FireSalt, or Poison/PoisonSalt
///     when Pollip Pouch swaps Flintslate's fire to poison) - so poison and lightning stack,
///     exactly as they already do on Silk Skills when both tools are equipped
/// The vanilla getter still gates on equip state and the damager's LightningTicks flag.
///
/// Presentation and fire damage: while Volt Filament is equipped, Fire/FireSalt elements are
/// remapped to Poison/PoisonSalt in <see cref="HeroNailImbuement.GetCurrentElement"/>, so
/// every consumer (cast particles, charged-slash particles, blade/slash tint, slash effect)
/// presents exactly like Pollip's poison instead of Flintslate's fire. The imbuement's own
/// damage tag is then stripped from nail and charged-attack (Nail Arts) damagers when
/// the underlying primary element is Fire (i.e. the poison presentation came from this
/// remap, not from Pollip), leaving the lightning ticks as the only extra damage. With
/// Pollip natively active (primary Poison), poison tag damage stays, stacking with
/// lightning as in vanilla.
/// </summary>
internal static class VoltFilamentNailState
{
    public const int DefaultDamageTicks = 3;

    private static readonly FieldInfo? ZapDamageTicksField =
        AccessTools.Field(typeof(DamageEnemies), "zapDamageTicks");

    private static readonly FieldInfo? DamagersField =
        AccessTools.Field(typeof(NailAttackBase), "damagers");

    private static readonly FieldInfo? PrimaryElementField =
        AccessTools.Field(typeof(HeroNailImbuement), "primaryElement");

    private static readonly FieldInfo? RepresentingToolField =
        AccessTools.Field(typeof(DamageEnemies), "representingTool");

    private static readonly FieldInfo? DoesNotFlagsField =
        AccessTools.Field(typeof(DamageEnemies), "doesNotFlags");

    private static readonly FieldInfo? PoisonDamageTicksField =
        AccessTools.Field(typeof(DamageEnemies), "poisonDamageTicks");

    private static readonly FieldInfo? IsPoisonOverriddenField =
        AccessTools.Field(typeof(DamageEnemies), "isPoisonDamageOverridden");

    // Pre-conversion damager state. Conversion nulls RepresentingTool (a serialized
    // field vanilla never reassigns) and suppresses poison ticks via an override flag;
    // without snapshots both would leak for the whole session after Volt is unequipped
    // (e.g. native Pollip charged hits would permanently lose poison ticks).
    private sealed class DamagerSnapshot
    {
        public ToolItem? RepresentingTool;
        public object? DoesNotFlags;
        public object? ZapDamageTicks;
        public object? PoisonDamageTicks;
        public object? IsPoisonOverridden;
    }

    private static readonly Dictionary<DamageEnemies, DamagerSnapshot> DamagerOriginals = new();

    private static ManualLogSource? _log;

    internal static void Init(ManualLogSource log) => _log = log;

    private static bool DebugLogOn => FlintTweaksPlugin.LogParticles?.Value ?? false;

    private static void LogDebug(string message)
    {
        if (DebugLogOn)
        {
            _log?.LogInfo(message);
        }
    }

    private static void CaptureDamagerOriginal(DamageEnemies damager)
    {
        if (damager == null || DamagerOriginals.ContainsKey(damager))
        {
            return;
        }

        DamagerOriginals[damager] = new DamagerSnapshot
        {
            RepresentingTool = damager.RepresentingTool,
            DoesNotFlags = DoesNotFlagsField?.GetValue(damager),
            ZapDamageTicks = ZapDamageTicksField?.GetValue(damager),
            PoisonDamageTicks = PoisonDamageTicksField?.GetValue(damager),
            IsPoisonOverridden = IsPoisonOverriddenField?.GetValue(damager),
        };
    }

    private static void RestoreDamagerOriginal(DamageEnemies damager)
    {
        if (damager == null || !DamagerOriginals.TryGetValue(damager, out DamagerSnapshot? snapshot))
        {
            return;
        }

        DamagerOriginals.Remove(damager);
        RepresentingToolField?.SetValue(damager, snapshot.RepresentingTool);
        if (snapshot.DoesNotFlags != null)
        {
            DoesNotFlagsField?.SetValue(damager, snapshot.DoesNotFlags);
        }

        if (snapshot.ZapDamageTicks != null)
        {
            ZapDamageTicksField?.SetValue(damager, snapshot.ZapDamageTicks);
        }

        // NailImbuement is deliberately not restored: vanilla SetNailImbuement
        // reassigns it on every slash, so restoring a stale config would clobber it.
        if (snapshot.PoisonDamageTicks != null)
        {
            PoisonDamageTicksField?.SetValue(damager, snapshot.PoisonDamageTicks);
        }

        if (snapshot.IsPoisonOverridden != null)
        {
            IsPoisonOverriddenField?.SetValue(damager, snapshot.IsPoisonOverridden);
        }
    }

    public static void SyncNailZap(NailAttackBase attack)
    {
        try
        {
            int ticks = ResolveTicks(attack);
            bool stripImbuementTag = ticks > 0 && IsFirePrimary(attack);
            foreach (DamageEnemies damager in GetDamagers(attack))
            {
                if (damager == null)
                {
                    continue;
                }

                // Not in the remapped-fire conversion case (Volt off, or native Pollip):
                // hand any previously converted damager its original tool/flags/poison
                // state back before vanilla values for this slash are applied.
                if (!stripImbuementTag)
                {
                    RestoreDamagerOriginal(damager);
                }

                // Skill damagers read zap ticks from their representing tool; never touch
                // that field on those (plain damagers get the configured tick count).
                if (damager.RepresentingTool == null)
                {
                    ZapDamageTicksField?.SetValue(damager, ticks);
                }

                if (stripImbuementTag)
                {
                    CaptureDamagerOriginal(damager);
                    // Fire tag damage off: the (remapped-to-poison) imbuement config stays
                    // on the attack for slash effect/tint, but the damager no longer
                    // carries it into hits, so only the lightning ticks deal extra damage.
                    // Applies to representing-tool damagers too (charged Nail Arts
                    // damagers can carry one, and were keeping the poison tag - the same
                    // strip Clawline applies). Suppress tool poison ticks as well.
                    damager.NailImbuement = null;
                    damager.OverridePoisonDamage(0);
                }
            }
        }
        catch
        {
            // A reflection/config failure must never break the slash itself.
        }
    }

    /// <summary>
    /// True when the whole Volt nail feature (presentation remap + lightning ticks) should
    /// apply: feature enabled in config with a positive tick count, tools active, and
    /// Volt Filament equipped. Flintslate activity is checked separately by callers.
    /// </summary>
    internal static bool IsFeatureActive()
    {
        if (FlintTweaksPlugin.VoltNailEnabled is { } enabled && !enabled.Value)
        {
            return false;
        }

        int configured = FlintTweaksPlugin.VoltNailDamageTicks?.Value ?? DefaultDamageTicks;
        if (configured <= 0)
        {
            return false;
        }

        if (ToolItemManager.ActiveState != ToolsActiveStates.Active)
        {
            return false;
        }

        ToolItem? zapTool = Gameplay.ZapImbuementTool;
        return zapTool != null && zapTool.IsEquipped;
    }

    /// <summary>
    /// True when the feature is active and the vanilla (unremapped) current element is
    /// Fire/FireSalt, i.e. a Poison/PoisonSalt presentation came from Volt's remap rather
    /// than a native Pollip imbuement. Shared by the cast/body/slash presentation patches
    /// that only apply to the remapped case.
    /// </summary>
    internal static bool IsVoltRemappedFire(HeroNailImbuement imbuement, bool includeNailArt)
    {
        if (imbuement == null || !IsFeatureActive())
        {
            return false;
        }

        bool wasSuppressed = VoltCastFxState.SuppressRemap;
        NailElements vanilla;
        VoltCastFxState.SetSuppressRemap(true);
        try
        {
            vanilla = imbuement.GetCurrentElement(includeNailArt);
        }
        finally
        {
            VoltCastFxState.SetSuppressRemap(wasSuppressed);
        }

        return vanilla == NailElements.Fire || vanilla == NailElements.FireSalt;
    }

    /// <summary>
    /// True when the feature is active and Flintslate's imbuement is active in any
    /// presented form - original Fire/FireSalt, native Poison/PoisonSalt (Pollip
    /// equipped), or poison presented via the Volt remap. Used by the attack/cast
    /// lightning presentation gates so Volt lightning still shows when Pollip is
    /// equipped alongside Volt Filament (damage conversion stays remap-only).
    /// </summary>
    internal static bool IsFlintslateImbuementActive(HeroNailImbuement imbuement, bool includeNailArt)
    {
        if (imbuement == null || !IsFeatureActive())
        {
            return false;
        }

        NailElements element = imbuement.GetCurrentElement(includeNailArt);
        return element == NailElements.Fire
            || element == NailElements.FireSalt
            || element == NailElements.Poison
            || element == NailElements.PoisonSalt;
    }

    /// <summary>
    /// Converts charged-attack (Nail Arts) damagers from the remapped poison presentation
    /// to lightning damage, for damagers enumerated by the caller at charged swing start.
    /// Charged damagers can carry the crest tool as their representing tool, which makes
    /// the vanilla ZapDamageTicks getter return that tool's (zero) ticks and ignore the
    /// serialized zap field - and their poison imbuement config stays attached, so hits
    /// deal poison tag damage instead of lightning ticks. Clearing the representing tool
    /// and the LightningTicks does-not flag, then writing the configured tick count to
    /// the field, makes charged hits deal the same lightning ticks as plain attacks.
    /// Returns how many damagers were converted (0 when the remap case does not apply).
    /// </summary>
    internal static int ConvertChargedDamagers(
        IEnumerable<DamageEnemies> damagers,
        HeroNailImbuement imbuement)
    {
        // Fail-open: called from the charged-swing path; a throw must never break the
        // attack. Originals are snapshotted first so SyncNailZap can restore them on a
        // later non-remapped slash (vanilla never reassigns RepresentingTool).
        try
        {
            int ticks = GetConfiguredZapTicks();
            if (ticks <= 0
                || imbuement == null
                || !IsVoltRemappedFire(imbuement, includeNailArt: true)
                || !IsFirePrimary(imbuement))
            {
                return 0;
            }

            int converted = 0;
            foreach (DamageEnemies damager in damagers)
            {
                if (damager == null)
                {
                    continue;
                }

                if (DebugLogOn)
                {
                    LogDebug(
                        $"[Dbg] Volt charged damager '{damager.name}' rep={NameOf(damager.RepresentingTool)}"
                        + $" zapGetter={damager.ZapDamageTicks}"
                        + $" zapField={ZapDamageTicksField?.GetValue(damager)}"
                        + $" poisonGetter={damager.PoisonDamageTicks}"
                        + $" imbuement={NameOf(damager.NailImbuement)}"
                        + $" element={damager.NailElement}"
                        + $" flags={DoesNotFlagsField?.GetValue(damager)}");
                }

                CaptureDamagerOriginal(damager);
                damager.NailImbuement = null;
                damager.OverridePoisonDamage(0);
                RepresentingToolField?.SetValue(damager, null);
                ClearLightningTicksFlag(damager);
                ZapDamageTicksField?.SetValue(damager, ticks);
                converted++;
            }

            return converted;
        }
        catch (Exception e)
        {
            LogDebug($"[Dbg] Volt charged damager conversion exception: {e.GetType().Name}: {e.Message}");
            return 0;
        }
    }

    private static string NameOf(UnityEngine.Object? obj) => obj != null ? obj.name : "<null>";

    private static void ClearLightningTicksFlag(DamageEnemies damager)
    {
        try
        {
            object? value = DoesNotFlagsField?.GetValue(damager);
            if (value == null)
            {
                return;
            }

            Type enumType = value.GetType();
            int flags = Convert.ToInt32(value);
            int lightningBit = Convert.ToInt32(Enum.Parse(enumType, "LightningTicks"));
            int cleared = flags & ~lightningBit;
            if (cleared != flags)
            {
                DoesNotFlagsField?.SetValue(damager, Enum.ToObject(enumType, cleared));
            }
        }
        catch
        {
            // Flag layout unknown: zap field above is still written.
        }
    }

    internal static int GetConfiguredZapTicks()
    {
        if (!IsFeatureActive())
        {
            return 0;
        }

        return FlintTweaksPlugin.VoltNailDamageTicks?.Value ?? DefaultDamageTicks;
    }

    /// <summary>
    /// True when Flintslate's own primary element is Fire, i.e. a Poison result from
    /// GetCurrentElement came from Volt's remap rather than Pollip Pouch.
    /// </summary>
    private static bool IsFirePrimary(NailAttackBase attack)
    {
        if (PrimaryElementField == null)
        {
            return false;
        }

        HeroController? hero = attack.GetComponentInParent<HeroController>();
        return hero?.NailImbuement != null && IsFirePrimary(hero.NailImbuement);
    }

    private static bool IsFirePrimary(HeroNailImbuement imbuement)
    {
        return PrimaryElementField?.GetValue(imbuement) is NailElements.Fire;
    }

    private static int ResolveTicks(NailAttackBase attack)
    {
        if (ZapDamageTicksField == null || !IsFeatureActive())
        {
            return 0;
        }

        int configured = FlintTweaksPlugin.VoltNailDamageTicks?.Value ?? DefaultDamageTicks;

        HeroController? hero = attack.GetComponentInParent<HeroController>();
        HeroNailImbuement? imbuement = hero?.NailImbuement;
        if (imbuement == null)
        {
            return 0;
        }

        // Flintslate active: Fire(/Salt), or Poison(/Salt) when Pollip Pouch swaps it.
        // Salt alone (Salt Satchel without Flintslate) intentionally gets no zap.
        NailElements element = imbuement.GetCurrentElement(includeNailArt: false);
        switch (element)
        {
            case NailElements.Fire:
            case NailElements.FireSalt:
            case NailElements.Poison:
            case NailElements.PoisonSalt:
                return configured;
            default:
                return 0;
        }
    }

    private static IEnumerable<DamageEnemies> GetDamagers(NailAttackBase attack)
    {
        // Union of every damager this attack can hit with: the serialized damagers
        // list (plain slashes), the explicit enemy/extra damagers, and every
        // DamageEnemies under the attack object (charged Nail Arts objects carry
        // their damagers as children and may not populate the list above).
        var result = new HashSet<DamageEnemies>();
        if (DamagersField?.GetValue(attack) is List<DamageEnemies> damagers)
        {
            foreach (DamageEnemies damager in damagers)
            {
                if (damager != null)
                {
                    result.Add(damager);
                }
            }
        }

        if (attack.EnemyDamager != null)
        {
            result.Add(attack.EnemyDamager);
        }

        GameObject? extra = attack.ExtraDamager;
        DamageEnemies? extraDamager = extra != null ? extra.GetComponent<DamageEnemies>() : null;
        if (extraDamager != null)
        {
            result.Add(extraDamager);
        }

        foreach (DamageEnemies damager in attack.GetComponentsInChildren<DamageEnemies>(true))
        {
            if (damager != null)
            {
                result.Add(damager);
            }
        }

        return result;
    }
}

[HarmonyPatch]
internal static class VoltFilamentNailPatch
{
    [HarmonyPostfix]
    [HarmonyPatch(typeof(NailAttackBase), nameof(NailAttackBase.OnSlashStarting))]
    private static void NailAttackOnSlashStartingPostfix(NailAttackBase __instance)
    {
        VoltFilamentNailState.SyncNailZap(__instance);
    }

    /// <summary>
    /// Volt presentation: present Flintslate's fire exactly like Pollip's poison.
    /// Remapping at this single source makes every consumer (cast/hero particles, charged
    /// slash selection, blade and slash tint, slash effect) pick the poison variants.
    /// Native poison (Pollip) is already Poison/PoisonSalt and passes through unchanged.
    /// </summary>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(HeroNailImbuement), nameof(HeroNailImbuement.GetCurrentElement))]
    private static void HeroNailImbuementGetCurrentElementPostfix(ref NailElements __result)
    {
        // Fail-open: this getter runs game-wide inside vanilla gameplay code, so any
        // failure here must leave the vanilla result untouched rather than propagate.
        try
        {
            // VoltCastFxState temporarily suppresses the remap to read the vanilla element when
            // resolving which poison config the native Pollip cast would use.
            if (VoltCastFxState.SuppressRemap || !VoltFilamentNailState.IsFeatureActive())
            {
                return;
            }

            __result = __result switch
            {
                NailElements.Fire => NailElements.Poison,
                NailElements.FireSalt => NailElements.PoisonSalt,
                _ => __result,
            };
        }
        catch
        {
            // Leave the vanilla element as-is.
        }
    }
}
