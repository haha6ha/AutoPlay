using System.Reflection;
using HarmonyLib;
using IPA;
using IPALogger = IPA.Logging.Logger;

namespace AutoPlay
{
    [Plugin(RuntimeOptions.SingleStartInit)]
    public class Plugin
    {
        public static Plugin Instance { get; private set; }
        public static IPALogger Log { get; private set; }
        public const string HarmonyId = "com.autoplay.beatsaber";
        private Harmony _harmony;

        [Init]
        public void Init(IPALogger logger)
        {
            Instance = this;
            Log = logger;
            Log.Info("AutoPlay initialized.");
        }

        [OnStart]
        public void OnApplicationStart()
        {
            try
            {
                _harmony = new Harmony(HarmonyId);
                _harmony.PatchAll(Assembly.GetExecutingAssembly());
                Log.Info("AutoPlay Harmony patches applied successfully.");
            }
            catch (System.Exception ex)
            {
                Log.Error($"AutoPlay Harmony patching failed: {ex}");
            }
        }

        [OnExit]
        public void OnApplicationQuit()
        {
            try
            {
                _harmony?.UnpatchSelf();
            }
            catch (System.Exception ex)
            {
                Log.Error($"AutoPlay Harmony unpatching failed: {ex}");
            }
        }
    }
}
