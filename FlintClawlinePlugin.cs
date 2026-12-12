using BepInEx;
using HarmonyLib;
using Silksong.FlintClawline.Patches;

namespace Silksong.FlintClawline;

[BepInAutoPlugin(id: "io.github.komi-juru.flintclawline")]
public partial class FlintClawlinePlugin : BaseUnityPlugin
{
    private Harmony? _harmony;

    private void Awake()
    {
        _harmony = Harmony.CreateAndPatchAll(typeof(ClawlineFlintslatePatch).Assembly, Id);
        Logger.LogInfo($"Plugin {Name} ({Id}) has loaded!");
    }

    private void OnDestroy()
    {
        _harmony?.UnpatchSelf();
    }
}
