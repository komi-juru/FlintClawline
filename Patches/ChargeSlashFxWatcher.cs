using System.Collections.Generic;
using BepInEx.Logging;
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

    private static readonly List<Watch> Watches = new();
    private static ManualLogSource? _log;
    private static HeroController? _hero;

    public static bool Enabled { get; set; }

    /// <summary>Set from [Debug] LogParticles in the config file.</summary>
    public static bool DebugLog { get; set; }

    public static void Init(ManualLogSource log) => _log = log;

    private static bool _initialized;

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

        if (!Enabled || hero == null)
        {
            return;
        }

        ParticleSystem[] all = hero.GetComponentsInChildren<ParticleSystem>(true);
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

    // Kept for backward compat - now delegates to generic check
    private static bool IsUnderFlintstoneChargeSlash(Transform start, Transform heroRoot)
    {
        return IsUnderAnyChargeSlash(start, heroRoot);
    }

    /// <summary>Called every frame; extends the fire when a new burst appears.</summary>
    public static void Tick()
    {
        if (!Enabled || Watches.Count == 0)
        {
            return;
        }

        foreach (Watch w in Watches)
        {
            if (w.Ps == null)
            {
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
