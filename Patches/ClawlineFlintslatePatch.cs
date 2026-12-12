using System.Runtime.CompilerServices;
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

        if (TryGetActiveFireConfig(hero, out var fireConfig))
        {
            ApplyImbuement(targets, NailElements.Fire, fireConfig);
        }
        else
        {
            ApplyImbuement(targets, NailElements.None, null);
        }
    }

    private static bool TryGetActiveFireConfig(HeroController hero, out NailImbuementConfig? config)
    {
        config = null;
        HeroNailImbuement imbuement = hero.NailImbuement;
        if (imbuement == null)
        {
            return false;
        }

        // Passing includeNailArt: false mirrors NailAttackBase so passive nail-art-only
        // imbuements (e.g. Salt Satchel alone) do not trigger fire on Clawline.
        if (imbuement.GetCurrentElement(includeNailArt: false) != NailElements.Fire)
        {
            return false;
        }

        config = imbuement.GetConfig(NailElements.Fire);
        if (config == null)
        {
            return false;
        }

        if (ToolItemManager.ActiveState != ToolsActiveStates.Active)
        {
            config = null;
            return false;
        }

        if (config.ToolSource != null && !config.ToolSource.IsEquipped)
        {
            config = null;
            return false;
        }

        return true;
    }

    private static void ApplyImbuement(ClawlineTargets targets, NailElements element, NailImbuementConfig? config)
    {
        ApplyToDamager(targets.HarpoonDamager, element, config);
        ApplyToDamager(targets.HarpoonDashDamager, element, config);

        if (targets.NeedleSprite != null)
        {
            targets.NeedleSprite.color = config != null ? config.NailTintColor : targets.OriginalNeedleColor;
        }
    }

    private static void ApplyToDamager(DamageEnemies? damager, NailElements element, NailImbuementConfig? config)
    {
        if (damager == null)
        {
            return;
        }

        damager.NailElement = element;
        damager.NailImbuement = config;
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
