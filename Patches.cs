using HarmonyLib;

namespace AdofaiModReloader
{
    [HarmonyPatch(typeof(scnLevelSelect), "Start")]
    internal static class LevelSelectStartPatch
    {
        private static void Postfix()
        {
            if (!Main.IsEnabled)
            {
                return;
            }

            Main.OnLevelSelectStarted();
        }
    }
}
