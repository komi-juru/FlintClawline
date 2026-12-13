using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using GlobalSettings;
using HarmonyLib;
using UnityEngine;

namespace Silksong.FlintTweaks.Patches;

/// <summary>
/// Volt Filament + Flintslate HUD equip presentation (tool-selection menu only).
///
/// Vanilla HUD equip effects live on <see cref="InventoryItemToolBase"/>: when a crest
/// slot's equipped tool gains poison/zap ticks from an equipped Pollip Pouch / Volt
/// Filament, <see cref="InventoryItemToolBase.UpdateGetIconColour"/> tints the slot icon
/// and activates the slot's poison/zap equip-effect object (runtime BURST-ALL log:
/// ".../Inventory/Tools/Crest List/.../Poison Tool Equip Effect/Smoke Burst",
/// ".../Zap Tool Equip Effect Variant/Pt Cast"). Flintslate itself carries no zap ticks,
/// so with only Volt Filament equipped its slot gets neither the pink tint nor the
/// lightning equip effect, even though in-game its fire presents as pink lightning.
///
/// This postfix bridges that gap for the Flintslate slot specifically:
///   * the slot icon colour becomes bright pink while the Flintslate/Volt combo is
///     equipped, by replicating Pollip's own icon branch from UpdateGetIconColour with
///     Volt substituted for Pollip: items without a dedicated poison sprite are
///     recoloured by sourceColor * tintColour under RECOLOUR (UsePoisonTintRecolour
///     items) and/or hue-shifted under CAN_HUESHIFT by an offset from the item's
///     authored PoisonHueShift - here with a saturated pink tint/shift instead of
///     poison's. All colours stay LDR (<=1) per user direction (HDR tested white-out).
///     With Pollip Pouch also equipped, half the pink offset is used instead, landing
///     the icon midway between Pollip's purple and Volt's pink;
///   * on the combo's rising edge (equipping either tool while the other is already in),
///     the game's lightning HUD equip effect plays at the Flintslate icon in its vanilla
///     colours (the burst particles are not tinted), and completing the Pollip+Volt trio
///     additionally restarts the vanilla poison equip burst so both bursts play.
///     Attack-slot prefabs have no zap
///     equip-effect object of their own (runtime log: only Skill slots carry "Zap Tool
///     Equip Effect Variant"), so a clone of a Skill slot's zap effect is parented under
///     the Flintslate slot at the icon position - a pooled world-space zap instead
///     rendered through the main camera away from the HUD icon in testing.
/// Only the visible (active-in-hierarchy) slot plays the effect; the many inactive crest
/// preview slots also refresh on equip changes and must not burst off-screen. Gated on
/// the [VoltFilament.Nail] Enabled config like the
/// in-game presentation. Fail-open: any failure leaves the vanilla HUD untouched.
/// </summary>
internal static class VoltHudEquipFxState
{
    // Saturated bright pink for the Flintslate HUD slot, modelled on Pollip's tint
    // colour strength (see the Pollip-branch replication in OnIconColourUpdated): the
    // RECOLOUR path takes this as its tint. (Flintslate itself takes the hue-shift path,
    // so this is only reached by recolour-branch items.)
    // LDR only (<=1): HDR versions of this tint tested as white-out by the user, and a
    // pale tint tested dull because RECOLOUR preserves the tint's saturation.
    internal static readonly Color BrightPink = new Color(1f, 0.38f, 0.68f, 1f);

    private static readonly int HueShiftPropId = Shader.PropertyToID("_HueShift");

    // One-shot-per-state diagnostic signatures for the Flintslate icon state dump.
    private static readonly HashSet<string> LoggedIconStates = new();

    private static readonly FieldInfo? ZapEquipEffectField =
        AccessTools.Field(typeof(InventoryItemToolBase), "zapEquipEffect");

    private static readonly FieldInfo? CrestListField =
        AccessTools.Field(typeof(InventoryToolCrestSlot), "crestList");

    private static readonly FieldInfo? PoisonEquipEffectField =
        AccessTools.Field(typeof(InventoryItemToolBase), "poisonEquipEffect");

    // Slot instances currently showing the combo presentation, for rising/falling edges.
    private static readonly HashSet<InventoryItemToolBase> ActiveCombos = new();

    // Slot instances already in the Pollip+Volt trio state, so completing the trio
    // replays both equip bursts once instead of only the newly added tool's.
    private static readonly HashSet<InventoryItemToolBase> TrioCombos = new();

    // Per-slot clones of a Skill slot's zap equip effect, for slot variants (Attack)
    // that carry no zap effect object of their own. Created once per slot on first use.
    private static readonly Dictionary<InventoryItemToolBase, GameObject> ZapClones = new();
    private static GameObject? _zapDonor;

    // Flintslate's ToolItem asset, resolved from the Fire imbuement config's ToolSource
    // (asset name "Flintstone" in runtime logs); the name check below is the fallback.
    private static ToolItem? _flintslateTool;
    private static bool _flintResolveAttempted;

    private static ManualLogSource? _log;

    internal static void Init(ManualLogSource log) => _log = log;

    private static bool DebugLogOn => FlintTweaksPlugin.LogParticles?.Value ?? false;

    private static void Log(string message)
    {
        if (DebugLogOn)
        {
            _log?.LogInfo(message);
        }
    }

    internal static void OnIconColourUpdated(
        InventoryItemToolBase hudItem,
        SpriteRenderer applyToSprite,
        Color sourceColor,
        bool spawnEffects,
        ref Color result)
    {
        try
        {
            ToolItem? item = hudItem.ItemData;
            if (item == null)
            {
                // Empty slot: clear edge state now (vanilla resets its own wasPoison/
                // wasZap here). Returning without this would leave stale ActiveCombos/
                // TrioCombos entries that suppress bursts when Flintslate is re-equipped.
                ActiveCombos.Remove(hudItem);
                TrioCombos.Remove(hudItem);
                ActiveCombos.RemoveWhere(w => w == null);
                TrioCombos.RemoveWhere(w => w == null);
                return;
            }

            if (IsVoltFlintslateCombo(hudItem, item))
            {
                // Pollip-branch replication (vanilla InventoryItemToolBase.
                // UpdateGetIconColour): Pollip's icon change is gated on the item having
                // no dedicated poison sprite (flag4), then either recolours by
                // sourceColor * tintColour with the RECOLOUR keyword (items with
                // UsePoisonTintRecolour) and/or hue-shifts by the item's authored
                // PoisonHueShift with CAN_HUESHIFT. The Volt combo runs the same branch
                // structure with a saturated pink tint, and a hue shift offset from the
                // item's own poison shift toward pink. Items with a dedicated poison
                // sprite instead swap artwork under Pollip; there is no pink artwork, so
                // the hue-shift path is the closest analogue and is applied regardless.
                LogIconStateIfChanged(hudItem, item, result);

                bool pollipHud = Gameplay.PoisonPouchTool != null
                    && IsToolEquippedForSlot(hudItem, Gameplay.PoisonPouchTool);

                bool sameSprite =
                    item.GetInventorySprite(ToolItem.IconVariants.Poison)
                    == item.InventorySpriteBase;
                if (applyToSprite != null)
                {
                    if (sameSprite && item.UsePoisonTintRecolour)
                    {
                        result = sourceColor * BrightPink;
                        applyToSprite.material.EnableKeyword("RECOLOUR");
                    }
                    else
                    {
                        result = sourceColor;
                        applyToSprite.material.DisableKeyword("RECOLOUR");
                    }

                    // Hue-shift: on the default artwork (sameSprite) it is the item's
                    // poison shift plus the pink/middle offset. For dedicated-poison-
                    // sprite items Pollip swaps artwork instead; with Pollip also
                    // equipped the middle hue is a further +0.08 from that artwork.
                    if (!sameSprite && !pollipHud)
                    {
                        applyToSprite.material.DisableKeyword("CAN_HUESHIFT");
                    }
                    else
                    {
                        applyToSprite.material.EnableKeyword("CAN_HUESHIFT");
                    // Offset calibrated from user screenshots: Pollip's -0.350 shift
                    // renders at hue 272deg, and the +0.25 offset previously used
                    // measured hue 2deg (exactly +90deg = 0.25 turn, confirming the
                    // shader unit is turns). Volt-only +0.16 lands near hue 330deg
                    // bright pink; with Pollip also equipped, half that offset
                    // (+0.08) lands midway between poison purple and Volt pink.
                        float absoluteShift = sameSprite
                            ? item.PoisonHueShift + (pollipHud ? 0.08f : 0.16f)
                            : 0.08f;
                        applyToSprite.material.SetFloat(
                            HueShiftPropId, WrapHueShift(absoluteShift));
                    }
                }

                // Edge tracking mirrors vanilla wasZap: the edge is consumed on EVERY
                // combo call, but the burst only plays when vanilla would spawn HUD
                // effects (not an instant menu-setup refresh) on the visible slot.
                // (Previously the Add itself was gated, so a combo established during
                // an instant/inactive refresh burst late on an unrelated refresh.)
                bool comboEntered = ActiveCombos.Add(hudItem);
                bool comboJustPlayed = comboEntered
                    && spawnEffects
                    && hudItem.gameObject.activeInHierarchy;
                if (comboJustPlayed)
                {
                    PlayZapEquipEffect(hudItem, item, applyToSprite);
                }

                // Trio state (Pollip + Volt both equipped): both equip bursts play when
                // the trio completes. Vanilla fires the poison burst on Pollip's own
                // rising edge and the block above fires the zap burst on Volt's, but
                // completing the trio by adding the second tool only fires that tool's
                // burst - so restart the poison burst here, and replay the zap burst
                // too unless it just played above.
                if (pollipHud)
                {
                    bool trioEntered = TrioCombos.Add(hudItem);
                    if (trioEntered
                        && spawnEffects
                        && hudItem.gameObject.activeInHierarchy)
                    {
                        RestartPoisonEquipEffect(hudItem);
                        if (!comboJustPlayed)
                        {
                            PlayZapEquipEffect(hudItem, item, applyToSprite);
                        }

                        Log(
                            $"[Dbg] Volt HUD equip FX: Pollip+Volt trio on '{item.name}' "
                            + $"slot '{hudItem.name}' - poison and lightning bursts played");
                    }
                }
                else
                {
                    TrioCombos.Remove(hudItem);
                }
            }
            else if (ActiveCombos.Remove(hudItem))
            {
                TrioCombos.Remove(hudItem);
                Log(
                    $"[Dbg] Volt HUD equip FX: combo ended for '{item.name}' "
                    + $"on '{hudItem.name}'");
            }
        }
        catch (Exception e)
        {
            Log($"[Dbg] Volt HUD equip FX exception: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// Debug dump of the values Pollip's icon branch reads for Flintslate, so the pink
    /// analogue above can be calibrated against the real poison tint/shift: logged once
    /// per distinct (pollip, volt, sprite, recolour, shift) state, debug builds only.
    /// </summary>
    private static void LogIconStateIfChanged(
        InventoryItemToolBase hudItem,
        ToolItem item,
        Color incomingResult)
    {
        if (!DebugLogOn)
        {
            return;
        }

        bool pollipHud = Gameplay.PoisonPouchTool != null
            && IsToolEquippedForSlot(hudItem, Gameplay.PoisonPouchTool);
        bool voltHud = Gameplay.ZapImbuementTool != null
            && IsToolEquippedForSlot(hudItem, Gameplay.ZapImbuementTool);
        bool sameSprite =
            item.GetInventorySprite(ToolItem.IconVariants.Poison)
            == item.InventorySpriteBase;
        string signature =
            $"{pollipHud}|{voltHud}|{sameSprite}|{item.UsePoisonTintRecolour}"
            + $"|{item.PoisonHueShift:F3}|{incomingResult}";
        if (!LoggedIconStates.Add(signature))
        {
            return;
        }

        Color poisonTint = Gameplay.PoisonPouchTintColour;
        Color zapTint = Gameplay.ZapDamageTintColour;
        Log(
            $"[Dbg] Volt HUD icon state item='{item.name}' pollipHud={pollipHud} voltHud={voltHud} "
            + $"poisonTicks={item.PoisonDamageTicks} zapTicks={item.ZapDamageTicks} "
            + $"samePoisonSprite={sameSprite} useRecolour={item.UsePoisonTintRecolour} "
            + $"poisonHueShift={item.PoisonHueShift:F3} vanillaResult={incomingResult} "
            + $"poisonTint=({poisonTint.r:F2},{poisonTint.g:F2},{poisonTint.b:F2}) "
            + $"zapTint=({zapTint.r:F2},{zapTint.g:F2},{zapTint.b:F2})");
    }

    private static float WrapHueShift(float value)
    {
        while (value > 1f)
        {
            value -= 2f;
        }

        while (value < -1f)
        {
            value += 2f;
        }

        return value;
    }

    /// <summary>
    /// Crest-relative equip check mirroring vanilla InventoryToolCrestSlot.
    /// IsToolEquipped: the current crest reads HUD equip state, a previewed crest
    /// reads its own saved slots. (A global IsEquippedHud here would tint preview
    /// crests whose own loadout lacks Volt, and miss trios that only exist in a
    /// previewed crest.)
    /// </summary>
    private static bool IsToolEquippedForSlot(InventoryItemToolBase hudItem, ToolItem? tool)
    {
        if (tool == null)
        {
            return false;
        }

        if (hudItem is InventoryToolCrestSlot slot && slot.Crest != null)
        {
            InventoryToolCrestList? crestList =
                CrestListField?.GetValue(slot) as InventoryToolCrestList
                ?? slot.GetComponentInParent<InventoryToolCrestList>();
            if (crestList != null)
            {
                if (!crestList.IsSwitchingCrests && slot.Crest == crestList.CurrentCrest)
                {
                    return tool.IsEquippedHud;
                }

                return slot.Crest.GetEquippedToolSlot(tool) != null;
            }
        }

        return tool.IsEquippedHud;
    }

    private static bool IsVoltFlintslateCombo(InventoryItemToolBase hudItem, ToolItem item)
    {
        if (FlintTweaksPlugin.VoltNailEnabled is { } enabled && !enabled.Value)
        {
            return false;
        }

        ToolItem? zapTool = Gameplay.ZapImbuementTool;
        if (zapTool == null || !IsToolEquippedForSlot(hudItem, zapTool))
        {
            return false;
        }

        // Crest slots show their own equipped item (current crest or a previewed one);
        // the tool list shows HUD-equipped state. Either way the effect only applies to an
        // item that is actually equipped, mirroring vanilla's poison/zap equip effects.
        if (hudItem is InventoryToolCrestSlot slot)
        {
            if (slot.EquippedItem != item)
            {
                return false;
            }
        }
        else if (!item.IsEquippedHud)
        {
            return false;
        }

        return IsFlintslateTool(item);
    }

    private static bool IsFlintslateTool(ToolItem item)
    {
        if (_flintslateTool == null && !_flintResolveAttempted)
        {
            _flintslateTool = ResolveFlintslateTool();
        }

        if (_flintslateTool != null && _flintslateTool == item)
        {
            return true;
        }

        string name = item.name;
        return name.IndexOf("Flintstone", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Flintslate", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static ToolItem? ResolveFlintslateTool()
    {
        try
        {
            HeroNailImbuement[] all = UnityEngine.Object.FindObjectsByType<HeroNailImbuement>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None);
            if (all.Length == 0)
            {
                // Hero not loaded yet: retry on a later HUD refresh.
                return null;
            }

            _flintResolveAttempted = true;
            ToolItem? source = all[0].GetConfig(NailElements.Fire)?.ToolSource;
            Log($"[Dbg] Volt HUD equip FX: Fire config ToolSource='{source?.name ?? "<null>"}'");
            return source;
        }
        catch (Exception e)
        {
            Log($"[Dbg] Volt HUD equip FX Flintslate resolve exception: {e.GetType().Name}: {e.Message}");
            _flintResolveAttempted = true;
            return null;
        }
    }

    /// <summary>
    /// Restarts the slot's vanilla poison equip effect (untinted, authored colours),
    /// using the same deactivate/reactivate pattern vanilla uses on its rising edge.
    /// </summary>
    private static void RestartPoisonEquipEffect(InventoryItemToolBase hudItem)
    {
        if (PoisonEquipEffectField?.GetValue(hudItem) is GameObject poisonEffect
            && poisonEffect != null)
        {
            poisonEffect.SetActive(false);
            poisonEffect.SetActive(true);
        }
    }

    private static void PlayZapEquipEffect(
        InventoryItemToolBase hudItem,
        ToolItem item,
        SpriteRenderer? applyToSprite)
    {
        GameObject? zapEffect = ZapEquipEffectField?.GetValue(hudItem) as GameObject;
        if (zapEffect == null)
        {
            // Attack-slot variants carry no zap equip effect: clone a Skill slot's zap
            // effect under this slot at the icon, so the lightning renders through the
            // HUD camera at the Flintslate icon (a pooled world zap did not).
            zapEffect = EnsureZapClone(hudItem, applyToSprite);
        }

        if (zapEffect == null)
        {
            Log(
                $"[Dbg] Volt HUD equip FX: no zap equip effect available for '{item.name}' "
                + $"on '{hudItem.name}', playing nothing");
            return;
        }

        // Same restart pattern vanilla uses when the zap equip condition rises. The
        // lightning particles keep their vanilla colours (no pink tint on the burst).
        zapEffect.SetActive(false);
        zapEffect.SetActive(true);

        _log?.LogInfo(
            $"Volt HUD equip FX: Flintslate+Volt Filament combo on '{item.name}' "
            + $"slot '{hudItem.name}' - bright pink tint + zap equip effect");
        Log(
            $"[Dbg] Volt HUD equip FX: played zap equip effect '{zapEffect.name}' for '{item.name}' "
            + $"(poisonTicks={item.PoisonDamageTicks}, zapTicks={item.ZapDamageTicks})");
    }

    private static GameObject? EnsureZapClone(
        InventoryItemToolBase hudItem,
        SpriteRenderer? applyToSprite)
    {
        if (ZapClones.TryGetValue(hudItem, out GameObject? existing))
        {
            if (existing != null)
            {
                return existing;
            }

            ZapClones.Remove(hudItem);
        }

        GameObject? donor = _zapDonor != null ? _zapDonor : ResolveZapDonor();
        if (donor == null)
        {
            return null;
        }

        GameObject clone = UnityEngine.Object.Instantiate(donor);
        clone.name = "VoltHud Zap Equip Effect";
        clone.transform.SetParent(hudItem.transform, false);
        clone.transform.localRotation = donor.transform.localRotation;
        clone.transform.localScale = donor.transform.localScale;
        if (applyToSprite != null)
        {
            clone.transform.position = applyToSprite.transform.position;
        }
        else
        {
            clone.transform.localPosition = donor.transform.localPosition;
        }

        clone.SetActive(false);
        ZapClones[hudItem] = clone;
        Log(
            $"[Dbg] Volt HUD equip FX: cloned zap effect '{donor.name}' under '{hudItem.name}' "
            + "at the slot icon");
        return clone;
    }

    private static GameObject? ResolveZapDonor()
    {
        try
        {
            InventoryToolCrestSlot[] slots = UnityEngine.Object.FindObjectsByType<InventoryToolCrestSlot>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None);
            foreach (InventoryToolCrestSlot slot in slots)
            {
                if (slot != null
                    && ZapEquipEffectField?.GetValue(slot) is GameObject donor
                    && donor != null)
                {
                    _zapDonor = donor;
                    Log($"[Dbg] Volt HUD equip FX: zap effect donor '{donor.name}' resolved");
                    return donor;
                }
            }
        }
        catch (Exception e)
        {
            Log($"[Dbg] Volt HUD equip FX zap donor resolve exception: {e.GetType().Name}: {e.Message}");
        }

        Log("[Dbg] Volt HUD equip FX: no zap effect donor found on any crest slot (yet)");
        return null;
    }

    /// <summary>
    /// In-game radial tool icon (ToolHudIcon) combo check, using the same HUD equip
    /// reads vanilla's own ToolHudIcon poison/zap branches use.
    /// </summary>
    private static bool IsToolHudVoltCombo(ToolHudIcon hud, out bool pollipHud)
    {
        pollipHud = false;
        if (FlintTweaksPlugin.VoltNailEnabled is { } enabled && !enabled.Value)
        {
            return false;
        }

        ToolItem? tool = hud.CurrentTool;
        if (tool == null || !IsFlintslateTool(tool))
        {
            return false;
        }

        ToolItem? zapTool = Gameplay.ZapImbuementTool;
        if (zapTool == null || !zapTool.IsEquippedHud)
        {
            return false;
        }

        pollipHud = Gameplay.PoisonPouchTool != null
            && Gameplay.PoisonPouchTool.IsEquippedHud;
        return true;
    }

    /// <summary>
    /// In-game ToolHudIcon icon tint under the Volt combo, replicating Pollip's branch
    /// in ToolHudIcon.SetIconColour (sameSprite/recolour/hue-shift structure, offsets
    /// calibrated as in the menu patch). Runs after vanilla set the icon colour/keywords.
    /// </summary>
    internal static void OnToolHudIconColour(ToolHudIcon hud, SpriteRenderer? icon, Color color)
    {
        try
        {
            if (icon == null || !IsToolHudVoltCombo(hud, out bool pollipHud))
            {
                return;
            }

            ToolItem tool = hud.CurrentTool;
            bool sameHudSprite = tool.HudSpriteModified == tool.HudSpriteBase;
            if (sameHudSprite && tool.UsePoisonTintRecolour)
            {
                icon.color = color * BrightPink;
                icon.material.EnableKeyword("RECOLOUR");
            }
            else
            {
                icon.color = color;
                icon.material.DisableKeyword("RECOLOUR");
            }

            if (!sameHudSprite && !pollipHud)
            {
                icon.material.DisableKeyword("CAN_HUESHIFT");
            }
            else
            {
                icon.material.EnableKeyword("CAN_HUESHIFT");
                float shift = sameHudSprite
                    ? tool.PoisonHueShift + (pollipHud ? 0.08f : 0.16f)
                    : 0.08f;
                icon.material.SetFloat(HueShiftPropId, WrapHueShift(shift));
            }
        }
        catch (Exception e)
        {
            Log($"[Dbg] Volt ToolHud icon exception: {e.GetType().Name}: {e.Message}");
        }
    }

}

[HarmonyPatch]
internal static class VoltHudEquipFxPatch
{
    [HarmonyPostfix]
    [HarmonyPatch(typeof(InventoryItemToolBase), nameof(InventoryItemToolBase.UpdateGetIconColour))]
    private static void UpdateGetIconColourPostfix(
        InventoryItemToolBase __instance,
        SpriteRenderer applyToSprite,
        Color sourceColor,
        bool spawnEffects,
        ref Color __result)
    {
        VoltHudEquipFxState.OnIconColourUpdated(
            __instance, applyToSprite, sourceColor, spawnEffects, ref __result);
    }
}

/// <summary>
/// In-game radial tool icon (bottom HUD): vanilla recolours this icon for Pollip in
/// ToolHudIcon.SetIconColour but knows nothing about Volt, so Flintslate's in-game
/// icon stayed vanilla fire-red under the combo while the menu icon turned pink.
/// This postfix applies the same pink/middle treatment to the icon only; the
/// remaining-uses gauge ring (TryGetBarColour / tool-type colour) is left untouched.
/// </summary>
[HarmonyPatch]
internal static class VoltToolHudFxPatch
{
    [HarmonyPostfix]
    [HarmonyPatch(typeof(ToolHudIcon), "SetIconColour")]
    private static void SetIconColourPostfix(ToolHudIcon __instance, SpriteRenderer icon, Color color)
    {
        VoltHudEquipFxState.OnToolHudIconColour(__instance, icon, color);
    }
}
