using System;
using System.Collections.Generic;
using BepInEx.Logging;
using GlobalSettings;
using HutongGames.PlayMaker;
using UnityEngine;

namespace Silksong.FlintTweaks.Patches;

/// <summary>
/// Watches every ParticleSystem under the hero's charge-slash attack objects
/// ("Flintstone Charge Slash *", "Poison Charge Slash *" etc.) and extends the
/// Flintslate (fire) and Pollip Pouch (poison) ones the moment they start emitting.
///
/// Detecting the burst this way keeps the tweak independent of which slash object the game
/// happens to route through.
/// </summary>
internal static class ChargeSlashFxWatcher
{
    private sealed class Watch
    {
        public ParticleSystem Ps = null!;
        public string Path = string.Empty;
        public bool WasLive;
        public bool IsFlintstone;
        public bool IsPoison;
        public bool IsTarget => IsFlintstone || IsPoison;
    }

    private sealed class DebugWatch
    {
        public ParticleSystem Ps = null!;
        public string Path = string.Empty;
        public bool WasLive;
    }

    private sealed class ChargedTintSnapshot
    {
        public ParticleSystem Ps = null!;
        public ParticleSystem.MinMaxGradient StartColor;
        public bool HasColorOverLifetime;
        public ParticleSystem.MinMaxGradient ColorOverLifetimeColor;
    }

    private static readonly List<Watch> Watches = new();
    private static readonly List<DebugWatch> DebugWatches = new();

    // Persistent charged-slash tint sync (Volt remap): originals per poison system,
    // applied while remapped and restored when it stops applying.
    private static readonly Dictionary<ParticleSystem, ChargedTintSnapshot> ChargedTints = new();
    private static bool _chargedTintActive;

    // Wanderer charged poison systems suppressed while the Volt remap is active
    // (their particles are the poison bubbles along the dagger trail), restored
    // when the remap stops applying so native Pollip presentation is untouched.
    private static readonly HashSet<ParticleSystem> SuppressedChargeBubbles = new();
    private static bool _wasNailCharging;

    // Charge-release zap trigger: arm on the release edge, fire when the Nail Arts FSM
    // enters an attack state. cState.attacking is plain-attack only (charged attacks are
    // FSM-driven and never set it), and trail-burst detection fires late in the swing -
    // the FSM attack state is the crest-independent swing-start signal.
    private const float PendingChargedAttackTimeout = 2.5f;
    private static bool _pendingChargedAttack;
    private static float _pendingChargedAttackAt;
    private static PlayMakerFSM? _nailArtsFsm;
    private static string? _lastNailArtsState;
    private static float _lastChargedZapAt = -999f;

    // Hunter Crest's charged attack hits twice, but the second hit lands ~0.2s after the
    // first - inside the 0.25s state-change throttle, so the FSM-change path cannot refire
    // for it. Schedule the same front pair once more, 0.2s after the first spawn.
    private const float HunterSecondHitDelay = 0.2f;
    private static float _hunterSecondHitAt = -1f;
    private static Vector3 _hunterSecondHitDirection;
    private static ManualLogSource? _log;
    private static HeroController? _hero;

    public static bool Enabled { get; set; }

    /// <summary>Set from [Debug] LogParticles in the config file.</summary>
    public static bool DebugLog { get; set; }

    public static void Init(ManualLogSource log) => _log = log;

    private static bool _initialized;

    // Debug-only rescan cadence. The initial snapshot in Reset only sees particle systems that
    // already exist under the hero; a cast effect that is pooled, cloned on cast, or parented to
    // the scene instead of the hero would never be watched and BURST-ALL would stay silent even
    // with LogParticles=true. Rescanning (hero first, then the whole scene) picks those up while
    // they are still emitting, at negligible cost for a single debug session.
    private const float DebugRescanInterval = 0.15f;

    private static float _nextDebugRescanTime;

    // Functional (non-debug) hero rescan cadence: charge-slash systems instantiated after
    // Reset (lazy crest objects, pooled clones parented under the hero) would otherwise
    // never enter Watches and never get the detach/lifetime fix. Hero-only, once a second.
    private const float WatchRescanInterval = 1f;

    private static float _nextWatchRescanTime;

    private static float _nextFsmDumpAt;
    private static string _lastTickException = string.Empty;

    /// <summary>
    /// Builds the watch list the first time it can actually see the hero's particles. Awake can
    /// fire before the hero hierarchy is populated, so this is retried from Update until it
    /// finds something.
    /// </summary>
    public static void EnsureInitialized(HeroController hero)
    {
        if (_initialized || !Enabled || hero == null)
        {
            return;
        }

        Reset(hero);
        _initialized = Watches.Count > 0;
    }

    public static void Reset(HeroController hero)
    {
        _hero = hero;
        Watches.Clear();
        DebugWatches.Clear();
        ChargedTints.Clear();
        _chargedTintActive = false;
        _wasNailCharging = false;
        _pendingChargedAttack = false;
        _nailArtsFsm = null;
        _lastNailArtsState = null;
        _lastChargedZapAt = -999f;
        _hunterSecondHitAt = -1f;
        _nextDebugRescanTime = Time.unscaledTime + DebugRescanInterval;
        _nextWatchRescanTime = Time.unscaledTime + WatchRescanInterval;
        _nextFsmDumpAt = 0f;

        if (!Enabled || hero == null)
        {
            return;
        }

        ParticleSystem[] all = hero.GetComponentsInChildren<ParticleSystem>(true);

        // Debug-only: track every hero particle system (not just charge-slash ones) so a
        // cast burst outside the charge-slash hierarchy still reveals its exact path.
        if (DebugLog)
        {
            foreach (ParticleSystem ps in all)
            {
                DebugWatches.Add(new DebugWatch
                {
                    Ps = ps,
                    Path = PathOf(ps.transform, hero.transform),
                    WasLive = false,
                });
            }
        }

        foreach (ParticleSystem ps in all)
        {
            if (!IsUnderAnyChargeSlash(ps.transform, hero.transform))
            {
                continue;
            }

            bool isFlint = FlintstoneFxTweaks.IsFlintstoneTransform(ps.transform);
            bool isPoison = FlintstoneFxTweaks.IsPoisonTransform(ps.transform);

            // Track every charge-slash system (not just fire/poison) so the debug log
            // reveals the exact poison object names if the guesses above miss. Only
            // IsTarget watches get the detach fix in Tick.
            Watches.Add(new Watch
            {
                Ps = ps,
                Path = PathOf(ps.transform, hero.transform),
                WasLive = false,
                IsFlintstone = isFlint,
                IsPoison = isPoison,
            });
        }

        Log($"[Dbg] Watching {Watches.Count} systems; flint={CountFlint()} poison={CountPoison()} target={CountTarget()}");
        foreach (Watch w in Watches)
        {
            string kind = w.IsFlintstone ? "flint" : w.IsPoison ? "poison" : "other";
            Log($"[Dbg]   {kind}: {w.Path}");
        }
    }

    private static void Log(string message)
    {
        if (DebugLog)
        {
            _log?.LogInfo(message);
        }
    }

    private static int CountFlint()
    {
        int n = 0;
        foreach (Watch w in Watches)
        {
            if (w.IsFlintstone)
            {
                n++;
            }
        }

        return n;
    }

    private static int CountPoison()
    {
        int n = 0;
        foreach (Watch w in Watches)
        {
            if (w.IsPoison)
            {
                n++;
            }
        }

        return n;
    }

    private static int CountTarget()
    {
        int n = 0;
        foreach (Watch w in Watches)
        {
            if (w.IsTarget)
            {
                n++;
            }
        }

        return n;
    }

    private static bool IsUnderAnyChargeSlash(Transform start, Transform heroRoot)
    {
        Transform? cur = start;
        for (int depth = 0; cur != null && cur != heroRoot && depth < 64; depth++)
        {
            string name = cur.name;
            // Fire: "Flintstone Charge Slash *", Poison: likely "Poison Charge Slash *" or "Pollip Charge Slash *"
            // We keep the old strict check for backward compat, but also accept generic "Charge Slash" to catch poison.
            if (name.IndexOf("Charge Slash", System.StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            cur = cur.parent;
        }

        return false;
    }

    private static bool _fsmDumped;

    /// <summary>
    /// Called every frame; extends the fire when a new burst appears. Fail-open: an
    /// exception here must never break HeroController.Update (which also drives the
    /// Clawline throw detection in the same postfix), so failures are caught, logged
    /// once per distinct failure, and swallowed.
    /// </summary>
    public static void Tick()
    {
        try
        {
            TickInternal();
        }
        catch (Exception e)
        {
            string signature = $"{e.GetType().Name}: {e.Message}";
            if (signature != _lastTickException)
            {
                _lastTickException = signature;
                _log?.LogWarning($"[Dbg] ChargeSlashFxWatcher Tick exception: {signature}");
            }
        }
    }

    private static void TickInternal()
    {
        if (!Enabled)
        {
            return;
        }

        if (DebugLog && !_fsmDumped && _hero != null && Watches.Count > 0
            && Time.unscaledTime >= _nextFsmDumpAt)
        {
            // Only mark done on success; a transient IO failure retries after a delay
            // instead of silently never dumping (or hammering the disk every frame).
            if (FsmDumper.Dump(_hero))
            {
                _fsmDumped = true;
            }
            else
            {
                _nextFsmDumpAt = Time.unscaledTime + 5f;
            }
        }

        // Hunter second-hit follow-up: spawn the same pair 0.2s after the first spawn,
        // recomputed from the hero's current position (the lunge may have moved it).
        if (_hunterSecondHitAt >= 0f && Time.realtimeSinceStartup >= _hunterSecondHitAt)
        {
            _hunterSecondHitAt = -1f;
            if (_hero != null)
            {
                ConvertChargedDamagersForZap();
                Vector3 center = _hero.transform.position + _hunterSecondHitDirection * HunterChargedWeaponSideOffset;
                VoltSlashFxState.SpawnParryThreadZapAt(center);
                VoltSlashFxState.SpawnRandomZap(center);
                Log("[Dbg] Volt charged FX: spawned Hunter second-hit zap");
            }
        }

        // Volt charged-slash presentation: keep poison charge particles tinted pale
        // pink while Flintslate's imbuement is presented (remapped or native Pollip),
        // and spawn the charged weapon effects at swing start below.
        bool voltRemappedCharged = _hero?.NailImbuement != null
            && VoltFilamentNailState.IsFlintslateImbuementActive(_hero.NailImbuement, includeNailArt: true);
        SyncChargedTint(voltRemappedCharged);
        VoltSlashFxState.RestoreDueTintsNow();

        // Zap timing: arm on the charge-release edge, fire when the Nail Arts FSM enters
        // an attack state (swing start, crest-independent). Release alone is too early
        // (pre-slash antic), trail-burst detection is too late (end of swing), and
        // cState.attacking is never set by charged attacks (plain-attack flag only).
        bool charging = _hero?.cState != null && _hero.cState.nailCharging;
        if (_wasNailCharging && !charging && voltRemappedCharged)
        {
            _pendingChargedAttack = true;
            _pendingChargedAttackAt = Time.realtimeSinceStartup;
        }

        // Fire on attack-state entry, and again on later attack-state CHANGES while armed:
        // multi-hit charged attacks (Hunter's double slash, Witch's chained follow-up when
        // attack is pressed again) re-enter/advance through attack states (often
        // attack->attack, e.g. via Slash Recoil) within one release, so a strict
        // non-attack->attack entry check misses the follow-up hits. The 0.25s throttle
        // stops one hit's internal state sequence (Kickoff -> Slash -> Spin) refiring.
        string? nailArtsState = ResolveNailArtsFsm()?.Fsm?.ActiveStateName;
        bool isAttackState = IsChargedAttackState(nailArtsState);
        bool enteredAttackState = isAttackState && !IsChargedAttackState(_lastNailArtsState);
        bool changedAttackState = isAttackState && nailArtsState != _lastNailArtsState
            && Time.realtimeSinceStartup - _lastChargedZapAt >= 0.25f;
        if ((enteredAttackState || changedAttackState) && _pendingChargedAttack && voltRemappedCharged)
        {
            _lastChargedZapAt = Time.realtimeSinceStartup;
            SpawnChargedZap(CurrentChargeDirection(), nailArtsState);
            Log($"[Dbg] Volt charged FX: attack state '{nailArtsState}'");
        }

        if (_pendingChargedAttack
            && (!voltRemappedCharged
                || Time.realtimeSinceStartup - _pendingChargedAttackAt > PendingChargedAttackTimeout))
        {
            _pendingChargedAttack = false;
        }

        _lastNailArtsState = nailArtsState;
        _wasNailCharging = charging;

        for (int i = Watches.Count - 1; i >= 0; i--)
        {
            Watch w = Watches[i];
            if (w.Ps == null)
            {
                // Destroyed systems are pruned instead of skipped forever.
                Watches.RemoveAt(i);
                continue;
            }

            int count = w.Ps.particleCount;
            bool hasParticles = count > 0;

            if (hasParticles && !w.WasLive)
            {
                string kind = w.IsFlintstone ? "FLINT" : w.IsPoison ? "POISON" : "other";
                Log(
                    $"[Dbg] BURST {kind} '{w.Path}' count={count} "
                    + $"parent={(w.Ps.transform.parent == null ? "<null>" : w.Ps.transform.parent.name)} "
                    + $"space={w.Ps.main.simulationSpace} "
                    + $"life={w.Ps.main.startLifetime.constantMin:F2}..{w.Ps.main.startLifetime.constantMax:F2}");

                if (w.IsTarget)
                {
                    FlintstoneFxTweaks.ApplyTo(w.Ps);
                    Log(
                        $"[Dbg]   -> applied; now life="
                        + $"{w.Ps.main.startLifetime.constantMin:F2}..{w.Ps.main.startLifetime.constantMax:F2} "
                        + $"parent={(w.Ps.transform.parent == null ? "<null>" : w.Ps.transform.parent.name)}");

                }
            }
            else if (!hasParticles && w.WasLive && w.IsTarget)
            {
                Log(
                    $"[Dbg] DIED '{w.Path}' objectActive={w.Ps.gameObject.activeInHierarchy} "
                    + $"parent={(w.Ps.transform.parent == null ? "<null>" : w.Ps.transform.parent.name)}");
            }

            w.WasLive = hasParticles;
        }

        RescanWatchesIfDue();

        if (DebugLog)
        {
            RescanDebugWatchesIfDue();

            foreach (DebugWatch w in DebugWatches)
            {
                if (w.Ps == null)
                {
                    continue;
                }

                bool hasParticles = w.Ps.particleCount > 0;
                if (hasParticles && !w.WasLive)
                {
                    Log($"[Dbg] BURST-ALL '{w.Path}' count={w.Ps.particleCount}");
                }

                w.WasLive = hasParticles;
            }
        }
    }

    private static PlayMakerFSM? ResolveNailArtsFsm()
    {
        if (_nailArtsFsm != null || _hero == null)
        {
            return _nailArtsFsm;
        }

        foreach (PlayMakerFSM fsm in _hero.GetComponents<PlayMakerFSM>())
        {
            if (fsm?.Fsm?.Name == "Nail Arts")
            {
                _nailArtsFsm = fsm;
                break;
            }
        }

        return _nailArtsFsm;
    }

    /// <summary>
    /// Nail Arts FSM states that mark the swing itself (per FSM dump): crest attack states
    /// and Reaper/Shaman kickoff/lunge/spin execution - excluding antic/setup states
    /// (Antic*, Get Charge Slash) which run before the slash.
    /// </summary>
    private static bool IsChargedAttackState(string? stateName)
    {
        if (string.IsNullOrEmpty(stateName) || stateName == "Get Charge Slash"
            || stateName == "Begin Spin")
        {
            return false;
        }

        if (stateName.IndexOf("Antic", System.StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return false;
        }

        return stateName.IndexOf("Attack", System.StringComparison.OrdinalIgnoreCase) >= 0
            || stateName.IndexOf("Slash", System.StringComparison.OrdinalIgnoreCase) >= 0
            || stateName.IndexOf("Kickoff", System.StringComparison.OrdinalIgnoreCase) >= 0
            || stateName.IndexOf("Spin", System.StringComparison.OrdinalIgnoreCase) >= 0
            || stateName.IndexOf("Drill", System.StringComparison.OrdinalIgnoreCase) >= 0
            || stateName == "Do Lunge";
    }

    /// <summary>
    /// Charged-attack weapon effects at swing start, together (per user request): the
    /// Parry Thread Zap effect (user pick from the F6 preview) at the weapon-side point,
    /// plus one zap bolt whose particles randomly pick white or pale pink per particle -
    /// the same bolt the plain slash uses. The pale-pink trail tint is separate
    /// (SyncChargedTint).
    /// Witch Crest charged attacks strike to both sides, so it additionally gets one
    /// more Parry Thread Zap mirrored to the opposite offset (simultaneous with the
    /// front side, additionally flipped up-down). Seafarer Crest's charged thrust
    /// reaches much further forward, so its effects spawn at a larger offset; Hunter
    /// Crest's charged attack likewise spawns the same pair at its own larger offset,
    /// plus one more pair 0.2s later for its second hit (see Tick); Wanderer Crest
    /// likewise spawns the same pair at its own larger offset; Warrior (Beast) Crest
    /// likewise spawns the same pair at its own larger offset; Toolmaster Crest likewise
    /// spawns the same pair at its own larger offset. Reaper Crest additionally
    /// spawns the preview 10/24 "lightning_water_travel" effect above the hero (radial
    /// spin); Warrior Crest's Warrior2 Slash state spawns it forward instead.
    /// </summary>
    private const float ChargedWeaponSideOffset = 1.1f;
    private const float SeafarerChargedWeaponSideOffset = 5.2f;
    private const float HunterChargedWeaponSideOffset = 3.0f;
    private const float WandererChargedWeaponSideOffset = 5.0f;
    private const float WarriorChargedWeaponSideOffset = 3.5f;
    private const float ToolmasterChargedWeaponSideOffset = 8.0f;
    private const float ReaperLightningWaterTravelUpOffset = 1.5f;
    private const float Warrior2LightningWaterTravelForwardOffset = 2.0f;

    /// <summary>
    /// At charged swing start, convert every damager under the hero's Charge Slash
    /// objects from the remapped poison presentation to lightning ticks (see
    /// VoltFilamentNailState.ConvertChargedDamagers). Runs here because Nail Arts FSM
    /// setup does not reliably route through the plain-slash sync hooks.
    /// </summary>
    private static void ConvertChargedDamagersForZap()
    {
        if (_hero?.NailImbuement == null)
        {
            return;
        }

        var damagers = new List<DamageEnemies>();
        foreach (DamageEnemies damager in _hero.GetComponentsInChildren<DamageEnemies>(true))
        {
            if (damager != null && IsUnderAnyChargeSlash(damager.transform, _hero.transform))
            {
                damagers.Add(damager);
            }
        }

        int converted = VoltFilamentNailState.ConvertChargedDamagers(damagers, _hero.NailImbuement);
        if (converted > 0)
        {
            Log($"[Dbg] Volt charged FX: converted {converted} charged damager(s) poison->zap");
        }
    }

    private static void SpawnChargedZap(Vector3 direction, string? stateName = null)
    {
        if (_hero == null)
        {
            return;
        }

        ConvertChargedDamagersForZap();

        bool seafarer = Gameplay.SeafarerV1Crest.IsEquipped || Gameplay.SeafarerV2Crest.IsEquipped;
        bool hunter = Gameplay.HunterCrest.IsEquipped
            || Gameplay.HunterCrest2.IsEquipped
            || Gameplay.HunterCrest3.IsEquipped;
        bool wanderer = Gameplay.WandererCrest.IsEquipped;
        bool warrior = Gameplay.WarriorCrest.IsEquipped;
        bool toolmaster = Gameplay.ToolmasterCrest.IsEquipped;
        bool warrior2Slash = warrior
            && stateName != null
            && stateName.IndexOf("Warrior2 Slash", System.StringComparison.OrdinalIgnoreCase) >= 0;
        bool reaper = Gameplay.ReaperCrest.IsEquipped;
        float offset = seafarer
            ? SeafarerChargedWeaponSideOffset
            : hunter
                ? HunterChargedWeaponSideOffset
                : wanderer
                    ? WandererChargedWeaponSideOffset
                    : warrior
                        ? WarriorChargedWeaponSideOffset
                        : toolmaster
                            ? ToolmasterChargedWeaponSideOffset
                            : ChargedWeaponSideOffset;
        Vector3 center = _hero.transform.position + direction * offset;
        VoltSlashFxState.SpawnParryThreadZapAt(center);
        VoltSlashFxState.SpawnRandomZap(center);

        if (reaper)
        {
            // Reaper's charged attack spins around the hero, so the preview 10/24
            // "lightning_water_travel" effect spawns above the hero.
            VoltSlashFxState.SpawnLightningWaterTravelAt(_hero.transform.position + Vector3.up * ReaperLightningWaterTravelUpOffset);
        }

        if (warrior2Slash)
        {
            // Warrior2 Slash gets the same effect, but forward of the hero.
            VoltSlashFxState.SpawnLightningWaterTravelAt(_hero.transform.position + direction * Warrior2LightningWaterTravelForwardOffset);
        }

        if (hunter && _hunterSecondHitAt < 0f)
        {
            _hunterSecondHitAt = Time.realtimeSinceStartup + HunterSecondHitDelay;
            _hunterSecondHitDirection = direction;
            Log("[Dbg] Volt charged FX: scheduled Hunter second-hit zap in 0.2s");
        }

        if (Gameplay.WitchCrest.IsEquipped)
        {
            Vector3 opposite = _hero.transform.position - direction * offset;
            VoltSlashFxState.SpawnParryThreadZapAt(opposite, direction, flipVertical: true);
            Log("[Dbg] Volt charged FX: spawned opposite-side Parry Thread Zap (Witch Crest)");
        }
    }

    private static Vector3 CurrentChargeDirection()
    {
        if (_hero?.cState == null)
        {
            return Vector3.right;
        }

        return _hero.cState.upAttacking
            ? Vector3.up
            : _hero.cState.downAttacking
                ? Vector3.down
                : _hero.cState.facingRight ? Vector3.right : Vector3.left;
    }

    /// <summary>
    /// Keeps every poison charge-slash particle system tinted pale pink while the Volt
    /// remap is presenting Flintslate fire as poison, and restores the authored colours
    /// when it stops applying (native Pollip, Volt unequipped, imbuement expired).
    /// Applied on state transitions from original snapshots, so systems are already
    /// tinted before a charged attack emits - unlike burst-time tinting, which would
    /// miss the first emission. Colour only for the trail systems: crest trail
    /// shapes/lifetimes are preserved by the existing detach fix in
    /// <see cref="FlintstoneFxTweaks.ApplyTo"/>. Exception: the Wanderer poison trail
    /// system emits the poison bubbles themselves, so it is suppressed outright while
    /// active (and restored when the remap stops, for native Pollip).
    /// </summary>
    private static bool IsWandererPoisonBubbleSystem(ParticleSystem ps)
    {
        return ps != null
            && ps.name.IndexOf("Poison Wanderer", System.StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static void SyncChargedTint(bool active)
    {
        if (active == _chargedTintActive)
        {
            return;
        }

        _chargedTintActive = active;
        SuppressedChargeBubbles.RemoveWhere(ps => ps == null);

        // Prune tint snapshots whose system was destroyed while tinted (transitions are
        // rare, so the key collection here is not a per-frame cost).
        var deadTints = new List<ParticleSystem>();
        foreach (ParticleSystem ps in ChargedTints.Keys)
        {
            if (ps == null)
            {
                deadTints.Add(ps!);
            }
        }

        foreach (ParticleSystem ps in deadTints)
        {
            ChargedTints.Remove(ps);
        }
        int suppressedBubbles = 0;
        foreach (Watch w in Watches)
        {
            if (w.Ps == null || !w.IsPoison)
            {
                continue;
            }

            // Wanderer only: the "Poison Wanderer" trail system itself emits the
            // poison bubble particles (no separate bubble-named child system), so
            // suppress the whole system while remapped, like the body-loop bubbles.
            if (IsWandererPoisonBubbleSystem(w.Ps))
            {
                if (active)
                {
                    ParticleSystem.EmissionModule emission = w.Ps.emission;
                    emission.enabled = false;
                    if (w.Ps.GetComponent<ParticleSystemRenderer>() is { } renderer)
                    {
                        renderer.enabled = false;
                    }

                    w.Ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                    w.Ps.Clear();
                    SuppressedChargeBubbles.Add(w.Ps);
                    suppressedBubbles++;
                }
                else if (SuppressedChargeBubbles.Remove(w.Ps))
                {
                    ParticleSystem.EmissionModule emission = w.Ps.emission;
                    emission.enabled = true;
                    if (w.Ps.GetComponent<ParticleSystemRenderer>() is { } renderer)
                    {
                        renderer.enabled = true;
                    }
                }

                continue;
            }

            if (active)
            {
                if (!ChargedTints.TryGetValue(w.Ps, out ChargedTintSnapshot? snapshot))
                {
                    snapshot = new ChargedTintSnapshot
                    {
                        Ps = w.Ps,
                        StartColor = w.Ps.main.startColor,
                        HasColorOverLifetime = w.Ps.colorOverLifetime.enabled,
                        ColorOverLifetimeColor = w.Ps.colorOverLifetime.color,
                    };
                    ChargedTints[w.Ps] = snapshot;
                }

                ParticleSystem.MainModule main = w.Ps.main;
                main.startColor = VoltSlashFxState.MixedToward(
                    snapshot.StartColor, VoltSlashFxState.PinkLightning, 0.85f);
                if (snapshot.HasColorOverLifetime)
                {
                    ParticleSystem.ColorOverLifetimeModule colorOverLifetime = w.Ps.colorOverLifetime;
                    colorOverLifetime.color = VoltSlashFxState.MixedToward(
                        snapshot.ColorOverLifetimeColor, VoltSlashFxState.PinkLightning, 0.85f);
                }
            }
            else if (ChargedTints.TryGetValue(w.Ps, out ChargedTintSnapshot? snapshot))
            {
                ParticleSystem.MainModule main = w.Ps.main;
                main.startColor = snapshot.StartColor;
                if (snapshot.HasColorOverLifetime)
                {
                    ParticleSystem.ColorOverLifetimeModule colorOverLifetime = w.Ps.colorOverLifetime;
                    colorOverLifetime.color = snapshot.ColorOverLifetimeColor;
                }

                ChargedTints.Remove(w.Ps);
            }
        }

        Log($"[Dbg] Volt charged FX: poison charge tint {(active ? "applied" : "restored")}");
        if (suppressedBubbles > 0)
        {
            Log($"[Dbg] Volt charged FX: suppressed {suppressedBubbles} Wanderer poison bubble system(s)");
        }
    }

    /// <summary>
    /// Functional rescan (all builds, hero only, once a second): anything newly
    /// instantiated under the hero's charge-slash objects joins Watches so it gets the
    /// detach fix, not just the debug log. Systems found already emitting start with
    /// WasLive set, so they are fixed from the next burst instead of mid-burst.
    /// </summary>
    private static void RescanWatchesIfDue()
    {
        if (_hero == null || Time.unscaledTime < _nextWatchRescanTime)
        {
            return;
        }

        _nextWatchRescanTime = Time.unscaledTime + WatchRescanInterval;
        Watches.RemoveAll(w => w.Ps == null);

        var known = new HashSet<ParticleSystem>();
        foreach (Watch w in Watches)
        {
            known.Add(w.Ps);
        }

        foreach (ParticleSystem ps in _hero.GetComponentsInChildren<ParticleSystem>(true))
        {
            if (ps == null || known.Contains(ps)
                || !IsUnderAnyChargeSlash(ps.transform, _hero.transform))
            {
                continue;
            }

            var watch = new Watch
            {
                Ps = ps,
                Path = PathOf(ps.transform, _hero.transform),
                WasLive = ps.particleCount > 0,
                IsFlintstone = FlintstoneFxTweaks.IsFlintstoneTransform(ps.transform),
                IsPoison = FlintstoneFxTweaks.IsPoisonTransform(ps.transform),
            };
            Watches.Add(watch);
            known.Add(ps);
            Log($"[Dbg] Watching late-added system '{watch.Path}'");
        }
    }

    /// <summary>
    /// Debug-only: periodically add particle systems that appeared after the Reset snapshot -
    /// first under the hero (relative path, same format as BURST-ALL), then anywhere in the
    /// loaded scenes (full path from the scene root), so a pooled/scene-parented cast burst is
    /// still captured. A system found already emitting is logged immediately as BURST-ALL
    /// (discovered-live) instead of waiting for a rising edge that already happened.
    /// </summary>
    private static void RescanDebugWatchesIfDue()
    {
        if (_hero == null || Time.unscaledTime < _nextDebugRescanTime)
        {
            return;
        }

        _nextDebugRescanTime = Time.unscaledTime + DebugRescanInterval;

        DebugWatches.RemoveAll(w => w.Ps == null);

        var known = new HashSet<ParticleSystem>();
        foreach (DebugWatch w in DebugWatches)
        {
            known.Add(w.Ps);
        }

        foreach (ParticleSystem ps in _hero.GetComponentsInChildren<ParticleSystem>(true))
        {
            AddDebugWatch(ps, PathOf(ps.transform, _hero.transform), known);
        }

        ParticleSystem[] sceneSystems = UnityEngine.Object.FindObjectsByType<ParticleSystem>(
            FindObjectsInactive.Include,
            FindObjectsSortMode.None);
        foreach (ParticleSystem ps in sceneSystems)
        {
            if (ps != null && !known.Contains(ps))
            {
                AddDebugWatch(ps, FullPathOf(ps.transform), known);
            }
        }
    }

    private static void AddDebugWatch(ParticleSystem ps, string path, HashSet<ParticleSystem> known)
    {
        if (ps == null || !known.Add(ps))
        {
            return;
        }

        bool live = ps.particleCount > 0;
        DebugWatches.Add(new DebugWatch { Ps = ps, Path = path, WasLive = live });
        if (live)
        {
            Log($"[Dbg] BURST-ALL '{path}' count={ps.particleCount} (discovered-live)");
        }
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

    private static string PathOf(Transform t, Transform root)
    {
        var parts = new List<string>();
        Transform? cur = t;
        for (int depth = 0; cur != null && cur != root && depth < 64; depth++)
        {
            parts.Add(cur.name);
            cur = cur.parent;
        }

        parts.Reverse();
        return string.Join("/", parts);
    }
}
