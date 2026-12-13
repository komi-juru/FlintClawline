using System.Collections.Generic;
using UnityEngine;

namespace Silksong.FlintTweaks.Patches;

/// <summary>
/// Owns a persistent, always-active holder object that detached Flintslate fire particles are
/// parked under. The hero's slash object gets disabled as soon as the animation ends, so the
/// particles need a parent that survives that. Each detached system is re-parented back to its
/// original slot once its burst has finished.
/// </summary>
internal sealed class FlintstoneFxRunner : MonoBehaviour
{
    private const string HolderName = "FlintTweaks_FireFxHolder";

    private static FlintstoneFxRunner? _instance;
    private static Transform? _holder;

    private readonly List<Tracked> _tracked = new();

    private sealed class Tracked
    {
        public FlintstoneFxTweaks.ParticleSnapshot Snapshot = null!;
        public float Elapsed;
    }

    internal static Transform GetOrCreateHolder()
    {
        if (_holder != null)
        {
            return _holder;
        }

        var go = new GameObject(HolderName);
        DontDestroyOnLoad(go);
        _holder = go.transform;
        _instance = go.AddComponent<FlintstoneFxRunner>();
        return _holder;
    }

    internal static bool IsTracked(ParticleSystem ps)
    {
        if (_instance == null)
        {
            return false;
        }

        foreach (Tracked t in _instance._tracked)
        {
            if (t.Snapshot.Ps == ps)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Releases a system early so the next slash can re-apply the multiplier to it. Called when
    /// a fresh burst is detected on a system we were still holding. The parked snapshot is
    /// restored first: dropping the entry without restoring would make the next Apply capture
    /// the holder as the system's "original" parent and orphan it there permanently.
    /// </summary>
    internal static void ReleaseNow(ParticleSystem ps)
    {
        if (_instance == null)
        {
            return;
        }

        for (int i = _instance._tracked.Count - 1; i >= 0; i--)
        {
            if (_instance._tracked[i].Snapshot.Ps == ps)
            {
                FlintstoneFxTweaks.Restore(_instance._tracked[i].Snapshot);
                _instance._tracked.RemoveAt(i);
            }
        }
    }

    internal static void Track(FlintstoneFxTweaks.ParticleSnapshot snapshot)
    {
        if (_instance == null)
        {
            return;
        }

        // The same system can fire again before the previous burst finished. Refresh the
        // tracking entry with the new snapshot and restart the timer instead of ignoring it,
        // otherwise the restore would use stale parent information.
        for (int i = 0; i < _instance._tracked.Count; i++)
        {
            Tracked existing = _instance._tracked[i];
            if (existing.Snapshot.Ps == snapshot.Ps)
            {
                _instance._tracked[i] = new Tracked { Snapshot = snapshot };
                return;
            }
        }

        _instance._tracked.Add(new Tracked { Snapshot = snapshot });
    }

    private void Update()
    {
        for (int i = _tracked.Count - 1; i >= 0; i--)
        {
            Tracked t = _tracked[i];
            ParticleSystem ps = t.Snapshot.Ps;

            if (ps == null)
            {
                _tracked.RemoveAt(i);
                continue;
            }

            t.Elapsed += Time.deltaTime;

            // Overlapping bursts: while particles from a later swing are still alive, hold
            // the deadline open so we never restore (re-parent + reset lifetime) mid-burst.
            if (ps.particleCount > 0)
            {
                t.Elapsed = 0f;
                continue;
            }

            // Wait until well past the extended lifetime before restoring. Checking IsAlive
            // alone is unreliable: the particle count briefly hits zero between bursts, and
            // restoring at that moment would put the system back under the slash object just
            // as it gets disabled.
            float extended = Mathf.Max(
                t.Snapshot.OriginalLifetime.constantMax,
                t.Snapshot.OriginalLifetime.constantMin) * t.Snapshot.AppliedLifetimeMultiplier;

            // Extra headroom for the emitter itself, then a small margin.
            float deadline = extended + ps.main.duration + 0.5f;

            if (t.Elapsed > deadline)
            {
                FlintstoneFxTweaks.Restore(t.Snapshot);
                _tracked.RemoveAt(i);
            }
        }
    }
}
