using System;
using System.IO;
using UnityModManagerNet;

namespace AdofaiModReloader
{
    public enum ReloadLaunchMode
    {
        Auto = 0,
        DirectExe = 1,
        SteamUri = 2
    }

    public class ModReloaderSettings : UnityModManager.ModSettings
    {
        public bool AutoReloadAfterInstall = true;
        public bool WatchDropFolder = true;
        public string CustomDropFolderPath = string.Empty;
        public bool PreserveExistingSettingsXml = true;
        public bool CreateSteamAppIdFile = true;
        public bool DeleteConsumedDropItem = true;
        public ReloadLaunchMode LaunchMode = ReloadLaunchMode.Auto;
        public float DropPollIntervalSeconds = 1.0f;

        public override void Save(UnityModManager.ModEntry modEntry)
        {
            Sanitize();
            Save(this, modEntry);
        }

        public void Sanitize()
        {
            if (CustomDropFolderPath == null)
            {
                CustomDropFolderPath = string.Empty;
            }
            else
            {
                CustomDropFolderPath = CustomDropFolderPath.Trim();
            }

            if (!Enum.IsDefined(typeof(ReloadLaunchMode), LaunchMode))
            {
                LaunchMode = ReloadLaunchMode.Auto;
            }

            if (float.IsNaN(DropPollIntervalSeconds) || float.IsInfinity(DropPollIntervalSeconds))
            {
                DropPollIntervalSeconds = 1.0f;
            }
            else if (DropPollIntervalSeconds < 0.5f)
            {
                DropPollIntervalSeconds = 0.5f;
            }
            else if (DropPollIntervalSeconds > 10.0f)
            {
                DropPollIntervalSeconds = 10.0f;
            }
        }

        public string GetEffectiveDropFolderPath(string modDirectory)
        {
            if (!string.IsNullOrWhiteSpace(CustomDropFolderPath))
            {
                try
                {
                    return Path.GetFullPath(CustomDropFolderPath);
                }
                catch (Exception)
                {
                    // Fall back to default path if custom path is malformed.
                }
            }

            string baseDir = !string.IsNullOrWhiteSpace(modDirectory)
                ? modDirectory
                : Path.Combine(UnityModManager.modsPath, Main.ModId);
            return Path.Combine(baseDir, "Drop");
        }
    }
}
