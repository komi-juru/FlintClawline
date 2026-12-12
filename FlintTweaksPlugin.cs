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

    private void Awake()
    {
        LogParticles = Config.Bind("Debug", "LogParticles", false);

        DefaultLifetimeMultiplier = Config.Bind(DefaultSection, "LifetimeMultiplier", 1.1f);

        DefaultMaxParticlesMultiplier = Config.Bind(DefaultSection, "MaxParticlesMultiplier", 1f);

        FlintstoneFxTweaks.DefaultLifetimeMultiplier = DefaultLifetimeMultiplier.Value;
        FlintstoneFxTweaks.DefaultMaxParticlesMultiplier = DefaultMaxParticlesMultiplier.Value;

        BindPerCrestSettings();

        FlintstoneFxTweaks.Enabled = AnyCrestEnabled();

        // The watcher also drives the debug log, so keep it running whenever logging is on even
        // if every multiplier is still at 1.
        ChargeSlashFxWatcher.Enabled = FlintstoneFxTweaks.Enabled || LogParticles.Value;
        ChargeSlashFxWatcher.DebugLog = LogParticles.Value;
        ChargeSlashFxWatcher.Init(Logger);
        ClawlineFlintslateState.Init(Logger, LogParticles.Value);

        if (!FlintstoneFxTweaks.Enabled)
        {
            Logger.LogWarning(
                "All multipliers are 1, so the fire tweak is inactive. "
                + "Set LifetimeMultiplier above 1 in the config to enable it.");
        }

        _harmony = Harmony.CreateAndPatchAll(typeof(ClawlineFlintslatePatch).Assembly, Id);
        Logger.LogInfo($"Plugin {Name} ({Id}) has loaded!");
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
