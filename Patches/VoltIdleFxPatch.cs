using System;
using System.Collections.Generic;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace Silksong.FlintTweaks.Patches;

/// <summary>
/// Volt Filament idle body zap: while Flintslate's imbuement is active (Volt-remapped
/// Fire/FireSalt - the same gate as the body/slash patches) and the hero is not attacking,
/// periodically spawn a reduced-scale zap hit effect at the hero's body position. This
/// replaces the removed poison body-loop bubbles with the game's own small lightning
/// crackle at idle, complementing the full-size zap effect on each slash
/// (see <see cref="VoltSlashFxPatch"/>).
///
/// The pulse timer only accumulates while eligible, so the first idle pulse lands
/// PulseInterval after attacking stops rather than immediately on swing end, and spamming
/// attacks keeps the timer reset. Pulses are fresh pooled spawns (not a parented clone
/// endlessly replayed), so the prefab's own activation plays in full each time; the reduced
/// scale written on a pooled instance is restored to 1 shortly afterwards (see
/// RestoreDueScales) so a later slash/enemy tick reusing that instance is not shrunk.
/// Fail-open: any failure simply skips the pulse.
/// </summary>
internal static class VoltIdleFxState
{
    private const float PulseInterval = 0.8f;
    private const float IdleZapScale = 0.5f;

    // How long a scaled idle pulse may live before its pooled instance's scale is reset.
    // The zap hit effect bursts and recycles well inside this; resetting afterwards also
    // covers the instance having already returned to the pool.
    private const float ScaleRestoreDelay = 1.2f;

    private static ManualLogSource? _log;
    private static float _idleTime;
    private static float _suppressUntil;

    private static readonly List<KeyValuePair<GameObject, float>> PendingScaleRestores = new();

    internal static void Init(ManualLogSource log) => _log = log;

    /// <summary>Pause idle pulses (used by the F6 effect preview so pulses don't mask candidates).</summary>
    internal static void SuppressFor(float seconds) =>
        _suppressUntil = Time.realtimeSinceStartup + seconds;

    private static bool DebugLogOn => FlintTweaksPlugin.LogParticles?.Value ?? false;

    private static void Log(string message)
    {
        if (DebugLogOn)
        {
            _log?.LogInfo(message);
        }
    }

    internal static void Tick(HeroController hero)
    {
        try
        {
            RestoreDueScales();

            if (Time.realtimeSinceStartup < _suppressUntil)
            {
                _idleTime = 0f;
                return;
            }

            if (hero == null || hero.NailImbuement == null || hero.cState == null
                || hero.cState.attacking || hero.cState.dead
                || !VoltFilamentNailState.IsVoltRemappedFire(hero.NailImbuement, includeNailArt: true))
            {
                _idleTime = 0f;
                return;
            }

            _idleTime += Time.deltaTime;
            if (_idleTime < PulseInterval)
            {
                return;
            }

            _idleTime = 0f;
            GameObject? spawned = VoltSlashFxState.SpawnZapEffect(hero.transform.position, IdleZapScale);
            if (spawned != null)
            {
                PendingScaleRestores.Add(
                    new KeyValuePair<GameObject, float>(
                        spawned,
                        Time.realtimeSinceStartup + ScaleRestoreDelay));
                Log($"[Dbg] Volt idle FX: spawned body zap '{spawned.name}' at scale {IdleZapScale}");
            }
        }
        catch (Exception e)
        {
            Log($"[Dbg] Volt idle FX exception: {e.GetType().Name}: {e.Message}");
        }
    }

    private static void RestoreDueScales()
    {
        float now = Time.realtimeSinceStartup;
        for (int i = PendingScaleRestores.Count - 1; i >= 0; i--)
        {
            if (now < PendingScaleRestores[i].Value)
            {
                continue;
            }

            GameObject spawned = PendingScaleRestores[i].Key;
            PendingScaleRestores.RemoveAt(i);
            if (spawned != null)
            {
                spawned.transform.localScale = Vector3.one;
            }
        }
    }
}

// NOTE: idle body zap is TEMP-DISABLED (user request) - VoltIdleFxState.Tick is left
// intact but deliberately not wired to any Harmony patch. To re-enable, add a
// HeroController.Update postfix calling VoltIdleFxState.Tick(__instance).
