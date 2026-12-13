using System;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using Silksong.FlintTweaks.Patches;

namespace Silksong.FlintTweaks;

[BepInAutoPlugin(id: "silksong.firetweaks")]
public partial class FlintTweaksPlugin : BaseUnityPlugin
{
    private const string DefaultSection = "FireEffect.Default";

    private Harmony? _harmony;

    internal static ConfigEntry<bool>? LogParticles { get; private set; }

    internal static ConfigEntry<float>? DefaultLifetimeMultiplier { get; private set; }

    internal static ConfigEntry<float>? DefaultMaxParticlesMultiplier { get; private set; }

    internal static ConfigEntry<bool>? VoltNailEnabled { get; private set; }

    internal static ConfigEntry<int>? VoltNailDamageTicks { get; private set; }

    private void Awake()
    {
        LogParticles = Config.Bind("Debug", "LogParticles", false);

        // Bound before the FireEffect sections so [VoltFilament.Nail] sits above them
        // in the generated config file (section order follows bind order).
        VoltNailEnabled = Config.Bind(
            "VoltFilament.Nail",
            "Enabled",
            true,
            "While Volt Filament is equipped, present Flintslate's fire like poison (purple) "
            + "and apply lightning ticks to plain nail attacks instead of fire damage.");

        VoltNailDamageTicks = Config.Bind(
            "VoltFilament.Nail",
            "DamageTicks",
            VoltFilamentNailState.DefaultDamageTicks,
            new ConfigDescription(
                "How many times the lightning tag ticks on a nail hit (0 disables it). "
                + "Lower it if plain attacks feel too strong with Volt Filament equipped.",
                new AcceptableValueRange<int>(0, 999)));

        DefaultLifetimeMultiplier = Config.Bind(DefaultSection, "LifetimeMultiplier", 1.1f);

        DefaultMaxParticlesMultiplier = Config.Bind(DefaultSection, "MaxParticlesMultiplier", 1f);

        FlintstoneFxTweaks.DefaultLifetimeMultiplier = DefaultLifetimeMultiplier.Value;
        FlintstoneFxTweaks.DefaultMaxParticlesMultiplier = DefaultMaxParticlesMultiplier.Value;

        BindPerCrestSettings();

        FlintstoneFxTweaks.Enabled = AnyCrestEnabled();

        // The watcher always runs: it drives the debug log, and its Tick also syncs the
        // Volt charged-slash tint/zap conversion. The lifetime-detach tweak itself stays
        // gated by FlintstoneFxTweaks.Enabled inside ApplyTo.
        ChargeSlashFxWatcher.Enabled = true;
        ChargeSlashFxWatcher.DebugLog = LogParticles.Value;
        ChargeSlashFxWatcher.Init(Logger);
        VoltFilamentNailState.Init(Logger);
        VoltCastFxState.Init(Logger);
        VoltBodyFxState.Init(Logger);
        VoltSlashFxState.Init(Logger);
        VoltIdleFxState.Init(Logger);
        VoltHudEquipFxState.Init(Logger);
        FsmDumper.Init(Logger);
        ClawlineFlintslateState.Init(Logger, LogParticles.Value);

        if (!FlintstoneFxTweaks.Enabled)
        {
            Logger.LogWarning(
                "All multipliers are 1, so the fire tweak is inactive. "
                + "Set LifetimeMultiplier above 1 in the config to enable it.");
        }

        _harmony = Harmony.CreateAndPatchAll(typeof(ClawlineFlintslatePatch).Assembly, Id);
        Logger.LogInfo($"Plugin {Name} ({Id}) has loaded!");
        Logger.LogInfo(
            $"Volt Filament nail lightning: enabled={VoltNailEnabled.Value}, "
            + $"ticks={VoltNailDamageTicks.Value}");
        // Always logged (not gated on LogParticles) so a "no BURST-ALL in the log" report can be
        // diagnosed from LogOutput.log alone: if this says False, the cfg edit never took effect.
        Logger.LogInfo(
            $"[Debug] LogParticles={LogParticles.Value} "
            + "(BepInEx/config/silksong.firetweaks.cfg [Debug] LogParticles)");
    }

    /// <summary>
    /// Binds one section per crest. 0 means "use the default", so only crests that differ need
    /// a value.
    /// </summary>
    private void BindPerCrestSettings()
    {
        foreach (string crest in FlintstoneFxTweaks.CrestNames)
        {
            string section = $"FireEffect.{crest}";

            ConfigEntry<float> lifetime = Config.Bind(
                section,
                "LifetimeMultiplier",
                FlintstoneFxTweaks.CrestSettings.UseDefault);

            ConfigEntry<float> maxParticles = Config.Bind(
                section,
                "MaxParticlesMultiplier",
                FlintstoneFxTweaks.CrestSettings.UseDefault);

            FlintstoneFxTweaks.SetCrestSettings(crest, new FlintstoneFxTweaks.CrestSettings
            {
                LifetimeMultiplier = lifetime.Value,
                MaxParticlesMultiplier = maxParticles.Value,
            });
        }
    }

    /// <summary>
    /// True when at least one crest would actually change something. If every multiplier is 1
    /// the whole tweak is skipped.
    /// </summary>
    private static bool AnyCrestEnabled()
    {
        if (FlintstoneFxTweaks.DefaultLifetimeMultiplier > 1f)
        {
            return true;
        }

        foreach (string crest in FlintstoneFxTweaks.CrestNames)
        {
            if (FlintstoneFxTweaks.TryGetCrestSettings(crest, out FlintstoneFxTweaks.CrestSettings? s)
                && s != null
                && s.HasLifetimeOverride
                && s.LifetimeMultiplier > 1f)
            {
                return true;
            }
        }

        return false;
    }

    private void OnDestroy()
    {
        _harmony?.UnpatchSelf();
    }
}
