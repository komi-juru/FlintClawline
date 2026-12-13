using System.Collections.Generic;
using UnityEngine;

namespace Silksong.FlintTweaks.Patches;

/// <summary>
/// Extends the Flintslate ("_flintstone") fire and Pollip Pouch ("poison") charge-attack
/// particles so they outlive the slash object that spawns them.
///
/// Why this is needed: the charge slash particles only emit for ~0.28s, but the slash
/// GameObject is disabled as soon as the animation ends. Because the particle systems are
/// children of that object, every surviving particle is destroyed mid-flight
/// (confirmed at runtime: ~28 particles were still alive when the parent was disabled).
/// The same bug affects Pollip Pouch's poison effect, which also gets cut off for
/// Seafarer/Wanderer crests.
///
/// Fix: when a fire/poison particle burst starts, detach that system from its parent
/// (switching to world simulation space) and scale up its lifetime and maxParticles. A runner
/// MonoBehaviour re-parents it back once the burst has finished.
///
/// Multipliers are resolved per crest, because each crest has its own particle set with
/// different baseline lifetimes.
/// </summary>
internal static class FlintstoneFxTweaks
{
    /// <summary>Snapshot of a particle system's original settings, used to undo our changes.</summary>
    internal sealed class ParticleSnapshot
    {
        public ParticleSystem Ps = null!;
        public Transform? OriginalParent;
        public Vector3 OriginalLocalPosition;
        public Quaternion OriginalLocalRotation;
        public Vector3 OriginalLocalScale;
        public ParticleSystemSimulationSpace OriginalSpace;
        public ParticleSystem.MinMaxCurve OriginalLifetime;
        public int OriginalMaxParticles;

        /// <summary>The lifetime multiplier that was applied, so the runner knows how long to wait.</summary>
        public float AppliedLifetimeMultiplier = 1f;
    }

    /// <summary>
    /// Per-crest tuning values. A value of <see cref="UseDefault"/> (0) means "follow the
    /// [FireEffect.Default] section", so only the crests that actually differ need a number.
    /// </summary>
    internal sealed class CrestSettings
    {
        /// <summary>Sentinel meaning "inherit the default value".</summary>
        public const float UseDefault = 0f;

        public float LifetimeMultiplier = UseDefault;
        public float MaxParticlesMultiplier = UseDefault;

        public bool HasLifetimeOverride => LifetimeMultiplier > 0f;

        public bool HasMaxParticlesOverride => MaxParticlesMultiplier > 0f;
    }

    /// <summary>
    /// Known crests, keyed by the object name the game uses under the hero's attack hierarchy
    /// (e.g. "Charge Slash Seafarer"). These names are what the config file exposes.
    /// </summary>
    internal static readonly string[] CrestNames =
    {
        "Basic",
        "Seafarer",
        "Scythe",       // Reaper crest
        "Wanderer",
        "Warrior",
        "Warrior Rage",
        "Witch",
        "Shaman",
        "Toolmaster",   // Architect crest
    };

    private static readonly Dictionary<string, CrestSettings> Settings = new();

    public static bool Enabled { get; set; }
    public static float DefaultLifetimeMultiplier { get; set; } = 3f;
    public static float DefaultMaxParticlesMultiplier { get; set; } = 1.5f;

    public static void Reset(HeroController hero)
    {
        // New hero instance: drop pristine snapshots keyed by the old hero's systems
        // (destroyed-object keys would otherwise accumulate for the whole session).
        Pristines.Clear();
    }

    public static void SetCrestSettings(string crest, CrestSettings settings)
    {
        Settings[crest] = settings;
    }

    /// <summary>
    /// Checks whether any ancestor is a Flintslate effect object.
    ///
    /// Note the two spellings: most crests use "_flintstone", but the Wanderer crest's objects
    /// are misspelled "_flintsone" in the game data. Both must be accepted, otherwise the
    /// Wanderer fire never gets extended.
    /// </summary>
    internal static bool IsFlintstoneTransform(Transform start)
    {
        for (Transform? t = start; t != null; t = t.parent)
        {
            string name = t.name;
            if (name.IndexOf("_flintstone", System.StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("_flintsone", System.StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Pollip Pouch (poison) uses a similar hierarchy. The exact object name is not
    /// documented, but it contains "poison" or "pollip" in the ancestor chain. We check
    /// both so the same detach fix that keeps fire alive also keeps poison alive for
    /// Seafarer/Wanderer.
    /// </summary>
    internal static bool IsPoisonTransform(Transform start)
    {
        for (Transform? t = start; t != null; t = t.parent)
        {
            string name = t.name;
            // Common patterns: "_poison", "poison", "pollip", "_pollip", "poison_pouch"
            if (name.IndexOf("poison", System.StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("pollip", System.StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True for any imbuement-driven charge fx that suffers the same early-cull bug:
    /// fire (Flintslate) and poison (Pollip Pouch). Salt doesn't need it but is harmless
    /// to include.
    /// </summary>
    internal static bool IsImbuementTransform(Transform start)
    {
        return IsFlintstoneTransform(start) || IsPoisonTransform(start);
    }

    public static bool TryGetCrestSettings(string crest, out CrestSettings? settings)
    {
        return Settings.TryGetValue(crest, out settings);
    }

    /// <summary>
    /// Resolves the effective settings for a particle system: per-crest values where they are
    /// set, defaults everywhere else.
    /// </summary>
    private static CrestSettings ResolveSettings(ParticleSystem ps, out string crest)
    {
        string? found = FindCrestName(ps);
        crest = found ?? "Unknown";

        var effective = new CrestSettings
        {
            LifetimeMultiplier = DefaultLifetimeMultiplier,
            MaxParticlesMultiplier = DefaultMaxParticlesMultiplier,
        };

        if (found == null || !Settings.TryGetValue(found, out CrestSettings? over) || over == null)
        {
            return effective;
        }

        if (over.HasLifetimeOverride)
        {
            effective.LifetimeMultiplier = over.LifetimeMultiplier;
        }

        if (over.HasMaxParticlesOverride)
        {
            effective.MaxParticlesMultiplier = over.MaxParticlesMultiplier;
        }

        return effective;
    }

    /// <summary>Walks up the hierarchy to find the "Charge Slash &lt;crest&gt;" ancestor.</summary>
    private static string? FindCrestName(ParticleSystem ps)
    {
        const string prefix = "Charge Slash ";
        for (Transform? t = ps.transform; t != null; t = t.parent)
        {
            string name = t.name;
            if (name.StartsWith(prefix, System.StringComparison.OrdinalIgnoreCase))
            {
                return name.Substring(prefix.Length);
            }
        }

        return null;
    }

    /// <summary>
    /// Applies the tweak to a single particle system. Called when a fresh burst is detected.
    /// </summary>
    public static void ApplyTo(ParticleSystem ps)
    {
        if (!Enabled || ps == null)
        {
            return;
        }

        // Only handle fire or poison imbuement particles - plain charge fx are left alone.
        if (!IsImbuementTransform(ps.transform))
        {
            return;
        }

        CrestSettings settings = ResolveSettings(ps, out _);
        if (settings.LifetimeMultiplier <= 1f)
        {
            return;
        }

        // A system may still be parked from the previous slash (the crest's emitters can run
        // longer than the gap between attacks). Release the old entry first, otherwise the
        // restore would put it back with stale data and the new particles would keep the
        // original lifetime.
        if (FlintstoneFxRunner.IsTracked(ps))
        {
            FlintstoneFxRunner.ReleaseNow(ps);
        }

        Apply(ps, settings);
    }

    /// <summary>Pristine values captured the first time a system is seen.</summary>
    private sealed class Pristine
    {
        public ParticleSystem.MinMaxCurve Lifetime;
        public int MaxParticles;
        public ParticleSystemSimulationSpace SimulationSpace;
    }

    private static readonly Dictionary<ParticleSystem, Pristine> Pristines = new();

    private static Pristine PristineOf(ParticleSystem ps)
    {
        if (Pristines.TryGetValue(ps, out Pristine? existing) && existing != null)
        {
            return existing;
        }

        ParticleSystem.MainModule main = ps.main;
        var fresh = new Pristine
        {
            Lifetime = main.startLifetime,
            MaxParticles = main.maxParticles,
            SimulationSpace = main.simulationSpace,
        };

        Pristines[ps] = fresh;
        return fresh;
    }

    private static void Apply(ParticleSystem ps, CrestSettings settings)
    {
        ParticleSystem.MainModule main = ps.main;

        // Always scale from the pristine values. A system can be re-applied on the next slash
        // while it is still parked from the previous one, and scaling the already-scaled
        // lifetime would compound the multiplier.
        Pristine pristine = PristineOf(ps);

        var snapshot = new ParticleSnapshot
        {
            Ps = ps,
            OriginalParent = ps.transform.parent,
            OriginalLocalPosition = ps.transform.localPosition,
            OriginalLocalRotation = ps.transform.localRotation,
            OriginalLocalScale = ps.transform.localScale,
            OriginalSpace = pristine.SimulationSpace,
            OriginalLifetime = pristine.Lifetime,
            OriginalMaxParticles = pristine.MaxParticles,
            AppliedLifetimeMultiplier = settings.LifetimeMultiplier,
        };

        // Scale the lifetime range, keeping the min/max relationship intact.
        if (settings.LifetimeMultiplier > 1f)
        {
            float min = pristine.Lifetime.constantMin;
            float max = pristine.Lifetime.constantMax;
            if (min > max)
            {
                (min, max) = (max, min);
            }

            main.startLifetime = new ParticleSystem.MinMaxCurve(
                Mathf.Max(0.01f, min * settings.LifetimeMultiplier),
                Mathf.Max(0.01f, max * settings.LifetimeMultiplier));
        }

        if (settings.MaxParticlesMultiplier > 1f)
        {
            main.maxParticles = Mathf.Max(
                pristine.MaxParticles,
                Mathf.CeilToInt(pristine.MaxParticles * settings.MaxParticlesMultiplier));
        }

        // Detach: the slash object is disabled when the animation ends, which would kill
        // the particles we just extended. A parentless system has nothing to detach from,
        // but it is still tracked below so the scaled lifetime/maxParticles above are
        // restored by the runner instead of leaking for the life of the system.
        if (snapshot.OriginalParent != null)
        {
            // World space keeps the particles where they are instead of snapping along with the hero
            // once the parent transform stops being updated.
            main.simulationSpace = ParticleSystemSimulationSpace.World;

            // Park them under a holder that stays active.
            Transform holder = FlintstoneFxRunner.GetOrCreateHolder();
            ps.transform.SetParent(holder, worldPositionStays: true);
        }
        else
        {
            // Ensure the runner instance exists so Track below can register the snapshot.
            FlintstoneFxRunner.GetOrCreateHolder();
        }

        FlintstoneFxRunner.Track(snapshot);
    }

    /// <summary>Puts a particle system back exactly as the game had it.</summary>
    internal static void Restore(ParticleSnapshot snapshot)
    {
        ParticleSystem ps = snapshot.Ps;
        if (ps == null)
        {
            return;
        }

        ParticleSystem.MainModule main = ps.main;
        main.startLifetime = snapshot.OriginalLifetime;
        main.maxParticles = snapshot.OriginalMaxParticles;
        main.simulationSpace = snapshot.OriginalSpace;

        if (snapshot.OriginalParent == null)
        {
            return;
        }

        ps.transform.SetParent(snapshot.OriginalParent, worldPositionStays: false);
        ps.transform.localPosition = snapshot.OriginalLocalPosition;
        ps.transform.localRotation = snapshot.OriginalLocalRotation;
        ps.transform.localScale = snapshot.OriginalLocalScale;
    }
}
