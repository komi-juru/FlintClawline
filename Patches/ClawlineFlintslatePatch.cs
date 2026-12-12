using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using BepInEx.Logging;
using GlobalSettings;
using HarmonyLib;
using UnityEngine;

namespace Silksong.FlintTweaks.Patches;

internal static class ClawlineFlintslateState
{
    private sealed class ClawlineTargets
    {
        public DamageEnemies? HarpoonDamager { get; }
        public DamageEnemies? HarpoonDashDamager { get; }
        public tk2dSprite? NeedleSprite { get; }
        public Color OriginalNeedleColor { get; }

        public ClawlineTargets(HeroController hero)
        {
            HarpoonDamager = FindChildComponent<DamageEnemies>(hero.transform, "Attacks/Harpoon Damager");
            HarpoonDashDamager = FindChildComponent<DamageEnemies>(hero.transform, "Attacks/Harpoon Dash Damager");
            NeedleSprite = FindChildComponent<tk2dSprite>(hero.transform, "Effects/Harpoon Needle");
            OriginalNeedleColor = NeedleSprite != null ? NeedleSprite.color : Color.white;
        }
    }

    private static readonly ConditionalWeakTable<HeroController, ClawlineTargets> HeroTargets = new();
    private static readonly ConditionalWeakTable<DamageEnemies, HeroController> DamagerOwners = new();

    private static readonly FieldInfo? NailConfigsField =
        AccessTools.Field(typeof(HeroNailImbuement), "nailConfigs");

    private static readonly FieldInfo? PoisonDamageTicksField =
        AccessTools.Field(typeof(DamageEnemies), "poisonDamageTicks");

    private static readonly FieldInfo? DoesNotFlagsField =
        AccessTools.Field(typeof(DamageEnemies), "doesNotFlags");

    private static ManualLogSource? _log;
    private static string _lastDebugSignature = string.Empty;

    /// <summary>Set from [Debug] LogParticles in the config file.</summary>
    public static bool DebugLog { get; private set; }

    public static void Init(ManualLogSource log, bool debugLog)
    {
        _log = log;
        DebugLog = debugLog;
    }

    public static void RegisterHero(HeroController hero)
    {
        var targets = HeroTargets.GetValue(hero, static h => new ClawlineTargets(h));
        RegisterDamager(targets.HarpoonDamager, hero);
        RegisterDamager(targets.HarpoonDashDamager, hero);
        SyncClawlineImbuement(hero);
    }

    public static void SyncForDamager(DamageEnemies damager)
    {
        if (DamagerOwners.TryGetValue(damager, out var hero) && hero != null)
        {
            SyncClawlineImbuement(hero);
        }
    }

    public static void SyncClawlineImbuement(HeroController hero)
    {
        if (hero == null || !HeroTargets.TryGetValue(hero, out var targets))
        {
            return;
        }

        if (TryResolveClawlineImbuement(hero, out NailElements element, out NailImbuementConfig? config))
        {
            ApplyImbuement(targets, element, config);
        }
        else
        {
            ApplyImbuement(targets, NailElements.None, null);
        }

        LogDebugStateIfChanged(hero, targets);
    }

    /// <summary>
    /// Mirrors NailAttackBase (includeNailArt: false), with one override: when Pollip Pouch
    /// is equipped, Clawline deals poison instead of fire. That matches the Flintslate
    /// charge behaviour, where Pollip swaps the fire effect/damage to poison.
    ///
    /// Salt Satchel alone intentionally does nothing here: a nail-art-only imbuement
    /// (Salt) is excluded by includeNailArt: false, exactly as for normal nail hits.
    /// </summary>
    private static bool TryResolveClawlineImbuement(
        HeroController hero,
        out NailElements element,
        out NailImbuementConfig? config)
    {
        element = NailElements.None;
        config = null;

        if (ToolItemManager.ActiveState != ToolsActiveStates.Active)
        {
            return false;
        }

        HeroNailImbuement? imbuement = hero.NailImbuement;
        if (imbuement == null)
        {
            return false;
        }

        NailElements normal = imbuement.GetCurrentElement(includeNailArt: false);
        bool pollipEquipped = IsPollipEquipped();

        NailElements chosen;
        switch (normal)
        {
            case NailElements.Poison:
            case NailElements.PoisonSalt:
                // Vanilla already resolved to poison for normal hits (e.g. the
                // Flintslate use set primary=Poison because Pollip is equipped).
                chosen = normal;
                break;

            case NailElements.Fire:
            case NailElements.FireSalt:
                if (pollipEquipped)
                {
                    NailElements poisonElement = normal == NailElements.FireSalt
                        ? NailElements.PoisonSalt
                        : NailElements.Poison;

                    if (TryGetUsableConfig(imbuement, poisonElement, out NailImbuementConfig? poisonConfig))
                    {
                        element = poisonElement;
                        config = poisonConfig;
                        return true;
                    }

                    // Poison config unavailable: fall through and keep fire rather than none.
                }

                chosen = normal;
                break;

            default:
                // None / Salt: no imbuement on Clawline.
                return false;
        }

        if (!TryGetUsableConfig(imbuement, chosen, out config))
        {
            return false;
        }

        element = chosen;
        return true;
    }

    private static bool TryGetUsableConfig(
        HeroNailImbuement imbuement,
        NailElements element,
        out NailImbuementConfig? config)
    {
        config = imbuement.GetConfig(element);
        if (config == null)
        {
            return false;
        }

        if (config.ToolSource != null && !config.ToolSource.IsEquipped)
        {
            config = null;
            return false;
        }

        return true;
    }

    private static bool IsPollipEquipped()
    {
        try
        {
            ToolItem? tool = Gameplay.PoisonPouchTool;
            return tool != null && tool.IsEquipped;
        }
        catch
        {
            return false;
        }
    }

    private static void ApplyImbuement(ClawlineTargets targets, NailElements element, NailImbuementConfig? config)
    {
        bool poisonImbued = config != null
            && (element == NailElements.Poison || element == NailElements.PoisonSalt);

        ApplyToDamager(targets.HarpoonDamager, element, config, poisonImbued);
        ApplyToDamager(targets.HarpoonDashDamager, element, config, poisonImbued);

        if (targets.NeedleSprite != null)
        {
            targets.NeedleSprite.color = config != null ? config.NailTintColor : targets.OriginalNeedleColor;
        }
    }

    private static void ApplyToDamager(
        DamageEnemies? damager,
        NailElements element,
        NailImbuementConfig? config,
        bool poisonImbued)
    {
        if (damager == null)
        {
            return;
        }

        damager.NailElement = element;
        damager.NailImbuement = config;
        SyncDamagerPoisonTicks(damager, poisonImbued);
    }

    /// <summary>
    /// When the poison NailImbuementConfig is applied, its DamageTag is the poison
    /// damage source (same path as nail hits / nail arts). The harpoon damager may
    /// ALSO carry tool poison ticks via DamageEnemies.PoisonDamageTicks when Pollip
    /// is equipped; adding both would refresh the same tag with max(ticks, config)
    /// instead of the config duration. Suppress the tool ticks while poison-imbued,
    /// and restore the vanilla value otherwise (recomputed every sync, so equipping
    /// or unequipping Pollip stays correct).
    /// </summary>
    private static void SyncDamagerPoisonTicks(DamageEnemies damager, bool suppressToolPoisonTicks)
    {
        try
        {
            if (suppressToolPoisonTicks)
            {
                damager.OverridePoisonDamage(0);
            }
            else if (TryGetVanillaPoisonTicks(damager, out int vanillaTicks))
            {
                damager.OverridePoisonDamage(vanillaTicks);
            }
        }
        catch
        {
            // Debug/reflection failure must never break Clawline damage.
        }
    }

    private static bool TryGetVanillaPoisonTicks(DamageEnemies damager, out int ticks)
    {
        ticks = 0;

        if (!IsPollipEquipped())
        {
            return true;
        }

        if (DoesNotAffectPoisonTicks(damager))
        {
            return true;
        }

        if (damager.RepresentingTool != null)
        {
            ticks = damager.RepresentingTool.PoisonDamageTicks;
            return true;
        }

        if (PoisonDamageTicksField != null)
        {
            ticks = (int)PoisonDamageTicksField.GetValue(damager);
            return true;
        }

        return false;
    }

    private static bool DoesNotAffectPoisonTicks(DamageEnemies damager)
    {
        if (DoesNotFlagsField == null)
        {
            return false;
        }

        object? value = DoesNotFlagsField.GetValue(damager);
        // DoesNotFlags.PoisonTicks = 1
        return value != null && (Convert.ToInt32(value) & 1) != 0;
    }

    private static void RegisterDamager(DamageEnemies? damager, HeroController hero)
    {
        if (damager == null)
        {
            return;
        }

        DamagerOwners.Remove(damager);
        DamagerOwners.Add(damager, hero);
    }

    private static T? FindChildComponent<T>(Transform root, string path) where T : Component
    {
        Transform? child = root.Find(path);
        return child != null ? child.GetComponent<T>() : null;
    }

    // --- Debug dump (only with [Debug] LogParticles=true) ---
    // Logged once per distinct imbuement/tool state, so enabling it and cycling
    // Flintslate/Pollip/Salt combinations shows exactly how vanilla resolves
    // GetCurrentElement and what each config is bound to.

    private static void LogDebugStateIfChanged(HeroController hero, ClawlineTargets targets)
    {
        if (!DebugLog || _log == null)
        {
            return;
        }

        try
        {
            HeroNailImbuement? imbuement = hero.NailImbuement;
            NailElements normal = imbuement != null
                ? imbuement.GetCurrentElement(includeNailArt: false)
                : NailElements.None;
            NailElements art = imbuement != null
                ? imbuement.GetCurrentElement(includeNailArt: true)
                : NailElements.None;

            var sb = new StringBuilder();
            sb.Append($"normal={normal} art={art} pollip={IsPollipEquipped()} activeState={ToolItemManager.ActiveState}");

            if (imbuement != null && NailConfigsField != null)
            {
                if (NailConfigsField.GetValue(imbuement) is NailImbuementConfig[] configs)
                {
                    for (int i = 0; i < configs.Length; i++)
                    {
                        NailImbuementConfig? c = configs[i];
                        if (c == null)
                        {
                            sb.Append($" [{(NailElements)i}=null]");
                            continue;
                        }

                        sb.Append(
                            $" [{(NailElements)i} name={Name(c)} always={Name(c.AlwaysActiveTool)} alwaysEq={Equipped(c.AlwaysActiveTool)}"
                            + $" onlyArt={c.OnlyAffectNailArts} src={Name(c.ToolSource)} srcEq={Equipped(c.ToolSource)}"
                            + $" tag={Name(c.DamageTag)} tagTicks={c.DamageTagTicksOverride} hits={c.HitsToTag} mult={c.NailDamageMultiplier}]");
                    }
                }
            }

            DamageEnemies? harpoon = targets.HarpoonDamager;
            if (harpoon != null)
            {
                sb.Append(
                    $" harpoon(rep={Name(harpoon.RepresentingTool)} repTicks={harpoon.RepresentingTool?.PoisonDamageTicks}"
                    + $" getterTicks={harpoon.PoisonDamageTicks} elem={harpoon.NailElement})");
            }

            string signature = sb.ToString();
            if (signature == _lastDebugSignature)
            {
                return;
            }

            _lastDebugSignature = signature;
            _log.LogInfo("[Dbg][Clawline] " + signature);
        }
        catch
        {
            // Debug-only path: never break gameplay.
        }
    }

    private static string Name(UnityEngine.Object? obj)
    {
        return obj != null ? obj.name : "<null>";
    }

    private static bool Equipped(ToolItem? tool)
    {
        if (tool == null)
        {
            return false;
        }

        try
        {
            return tool.IsEquipped;
        }
        catch
        {
            return false;
        }
    }
}

[HarmonyPatch]
internal static class ClawlineFlintslatePatch
{
    [HarmonyPostfix]
    [HarmonyPatch(typeof(HeroController), "Awake")]
    private static void HeroControllerAwakePostfix(HeroController __instance)
    {
        ClawlineFlintslateState.RegisterHero(__instance);
        ChargeSlashFxWatcher.Reset(__instance);
        FlintstoneFxTweaks.Reset(__instance);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(HeroController), "Update")]
    private static void HeroControllerUpdatePostfix(HeroController __instance)
    {
        ChargeSlashFxWatcher.EnsureInitialized(__instance);
        ChargeSlashFxWatcher.Tick();
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(HeroNailImbuement), "Awake")]
    private static void HeroNailImbuementAwakePostfix(HeroNailImbuement __instance)
    {
        HeroController hero = __instance.GetComponent<HeroController>();
        if (hero == null)
        {
            return;
        }

        EventRegister.GetRegisterGuaranteed(__instance.gameObject, "TOOL EQUIPS CHANGED").ReceivedEvent += () =>
        {
            ClawlineFlintslateState.SyncClawlineImbuement(hero);
        };
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(HeroNailImbuement), nameof(HeroNailImbuement.SetElement))]
    private static void HeroNailImbuementSetElementPostfix(HeroNailImbuement __instance)
    {
        HeroController hero = __instance.GetComponent<HeroController>();
        if (hero != null)
        {
            ClawlineFlintslateState.SyncClawlineImbuement(hero);
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(DamageEnemies), nameof(DamageEnemies.DoDamage), typeof(GameObject), typeof(bool))]
    private static void DamageEnemiesDoDamagePrefix(DamageEnemies __instance)
    {
        ClawlineFlintslateState.SyncForDamager(__instance);
    }
}
