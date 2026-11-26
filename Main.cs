using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using ADOFAI.SteamIntegration;
using HarmonyLib;
using UnityEngine;
using UnityFileDialog;
using UnityModManagerNet;

namespace AdofaiModReloader
{
    public static class Main
    {
        internal const string ModId = "AdofaiModReloader";

        private static readonly string[] ZipExtensions = { "zip" };
        private static readonly List<PendingSwapOperation> PendingSwaps = new List<PendingSwapOperation>();

        private static Harmony harmony;
        private static UnityModManager.ModEntry currentModEntry;
        private static bool reloadBannerChecked;
        private static string manualPathInput = string.Empty;
        private static string lastStatusMessage = string.Empty;
        private static string lastErrorMessage = string.Empty;
        private static bool showInstalledMods;

        public static bool IsEnabled { get; private set; }
        internal static ModReloaderSettings Settings { get; private set; }
        internal static UnityModManager.ModEntry.ModLogger Logger { get; private set; }
        internal static string ModDirectory { get; private set; }

        public static bool Load(UnityModManager.ModEntry modEntry)
        {
            if (modEntry == null)
            {
                return false;
            }

            currentModEntry = modEntry;
            Logger = modEntry.Logger;
            ModDirectory = modEntry.Path;
            Settings = UnityModManager.ModSettings.Load<ModReloaderSettings>(modEntry)
                ?? new ModReloaderSettings();
            Settings.Sanitize();

            modEntry.OnToggle = OnToggle;
            modEntry.OnGUI = OnGui;
            modEntry.OnSaveGUI = OnSaveGui;
            return true;
        }

        private static bool OnToggle(UnityModManager.ModEntry modEntry, bool enabled)
        {
            try
            {
                if (enabled)
                {
                    return Enable(modEntry);
                }

                Disable();
                return true;
            }
            catch (Exception ex)
            {
                LogError("모드 토글 처리 중 오류가 발생했습니다: " + ex);
                Disable();
                return false;
            }
        }

        private static bool Enable(UnityModManager.ModEntry modEntry)
        {
            if (IsEnabled)
            {
                return true;
            }

            string validationError;
            if (!ValidateRequiredApis(out validationError))
            {
                lastErrorMessage = validationError;
                LogError("필수 게임 API 검증 실패: " + validationError);
                return false;
            }

            try
            {
                GameReloader.ResetState();
                reloadBannerChecked = false;
                lastErrorMessage = string.Empty;

                harmony = new Harmony(modEntry.Info.Id);
                harmony.PatchAll(Assembly.GetExecutingAssembly());

                if (Settings.CreateSteamAppIdFile)
                {
                    GameReloader.EnsureSteamAppIdFile();
                }

                if (Settings.WatchDropFolder)
                {
                    EnsureDropFolderExists();
                }

                ReloaderRuntimeHost.EnsureCreated();
                IsEnabled = true;

                CheckPendingReloadBannerOnce();
                Log("AdofaiModReloader 활성화 완료.");
                return true;
            }
            catch (Exception ex)
            {
                lastErrorMessage = "활성화 실패: " + ex.Message;
                LogError("활성화 중 오류 발생, 롤백합니다: " + ex);
                Disable();
                return false;
            }
        }

        private static void Disable()
        {
            IsEnabled = false;
            ReloaderRuntimeHost.DestroyInstance();
            GameReloader.ResetState();

            if (harmony != null)
            {
                try
                {
                    harmony.UnpatchAll(harmony.Id);
                }
                catch (Exception ex)
                {
                    LogWarning("Harmony 언패치 중 오류: " + ex.Message);
                }

                harmony = null;
            }

            ClearPendingSwaps(deleteStagingDirs: true);
        }

        private static bool ValidateRequiredApis(out string error)
        {
            if (AccessTools.Method(typeof(scnLevelSelect), "Start", Type.EmptyTypes) == null)
            {
                error = "scnLevelSelect.Start() 메서드를 찾을 수 없습니다.";
                return false;
            }

            if (AccessTools.Method(typeof(ZipUtils), "Unzip", new[] { typeof(string), typeof(string) }) == null)
            {
                error = "ZipUtils.Unzip(string, string) 메서드를 찾을 수 없습니다.";
                return false;
            }

            if (AccessTools.Field(typeof(ADOBase), "platform") == null)
            {
                error = "ADOBase.platform 필드를 찾을 수 없습니다.";
                return false;
            }

            if (AccessTools.PropertyGetter(typeof(SteamController), "initialized") == null)
            {
                error = "SteamController.initialized 프로퍼티를 찾을 수 없습니다.";
                return false;
            }

            error = null;
            return true;
        }

        internal static void OnLevelSelectStarted()
        {
            CheckPendingReloadBannerOnce();
            if (IsEnabled)
            {
                ReloaderRuntimeHost.EnsureCreated();
            }
        }

        private static void CheckPendingReloadBannerOnce()
        {
            if (reloadBannerChecked)
            {
                return;
            }

            reloadBannerChecked = true;
            if (PlayerPrefs.HasKey(GameReloader.ReloadInfoPrefKey))
            {
                string info = PlayerPrefs.GetString(GameReloader.ReloadInfoPrefKey, string.Empty);
                PlayerPrefs.DeleteKey(GameReloader.ReloadInfoPrefKey);
                PlayerPrefs.Save();

                if (!string.IsNullOrWhiteSpace(info))
                {
                    lastStatusMessage = "리로드 완료: " + info;
                    Log("게임 리로드 완료 확인: " + info);
                }
            }
        }

        internal static void ApplyDroppedMods(List<string> readyPaths, Dictionary<string, DateTime> failedItems)
        {
            if (readyPaths == null || readyPaths.Count == 0 || !IsEnabled)
            {
                return;
            }

            List<string> appliedSummaries = new List<string>();
            bool anyRequiresRestart = false;

            for (int i = 0; i < readyPaths.Count; i++)
            {
                string path = readyPaths[i];
                ModInstallResult result = ModInstaller.InstallFromPath(path, Settings.PreserveExistingSettingsXml);
                if (result.Success)
                {
                    appliedSummaries.Add(result.GetSummaryLabel());
                    if (result.RequiresRestartToSwap && result.PendingSwap != null)
                    {
                        PendingSwaps.Add(result.PendingSwap);
                        anyRequiresRestart = true;
                    }

                    ConsumeDropItem(path);
                    Log("드롭 폴더 모드 적용 완료: " + result.GetSummaryLabel());
                }
                else
                {
                    MarkDropItemFailed(path, failedItems);
                    lastErrorMessage = Path.GetFileName(path) + " 적용 실패: " + result.ErrorMessage;
                    LogWarning(lastErrorMessage);
                }
            }

            if (appliedSummaries.Count == 0)
            {
                return;
            }

            string summary = string.Join(", ", appliedSummaries.ToArray());
            lastErrorMessage = string.Empty;
            lastStatusMessage = "모드 적용 완료: " + summary;

            if (Settings.AutoReloadAfterInstall || anyRequiresRestart)
            {
                TriggerReload(summary);
            }
        }

        private static void ApplySelectedPaths(string[] paths)
        {
            if (paths == null || paths.Length == 0)
            {
                return;
            }

            List<string> appliedSummaries = new List<string>();
            List<string> errors = new List<string>();
            bool anyRequiresRestart = false;

            for (int i = 0; i < paths.Length; i++)
            {
                string path = paths[i];
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                ModInstallResult result = ModInstaller.InstallFromPath(path, Settings.PreserveExistingSettingsXml);
                if (result.Success)
                {
                    appliedSummaries.Add(result.GetSummaryLabel());
                    if (result.RequiresRestartToSwap && result.PendingSwap != null)
                    {
                        PendingSwaps.Add(result.PendingSwap);
                        anyRequiresRestart = true;
                    }

                    Log("선택한 모드 적용 완료: " + result.GetSummaryLabel());
                }
                else
                {
                    errors.Add(Path.GetFileName(path) + ": " + result.ErrorMessage);
                    LogWarning("모드 적용 실패 (" + path + "): " + result.ErrorMessage);
                }
            }

            if (errors.Count > 0)
            {
                lastErrorMessage = string.Join(" | ", errors.ToArray());
            }
            else
            {
                lastErrorMessage = string.Empty;
            }

            if (appliedSummaries.Count == 0)
            {
                return;
            }

            string summary = string.Join(", ", appliedSummaries.ToArray());
            lastStatusMessage = "모드 적용 완료: " + summary;

            if (Settings.AutoReloadAfterInstall || anyRequiresRestart)
            {
                TriggerReload(summary);
            }
        }

        private static void TriggerReload(string summary)
        {
            List<PendingSwapOperation> swapsToRun = PendingSwaps.Count > 0
                ? new List<PendingSwapOperation>(PendingSwaps)
                : null;

            string reloadError;
            if (!GameReloader.TryReloadGame(
                swapsToRun,
                summary,
                Settings.LaunchMode,
                Settings.CreateSteamAppIdFile,
                out reloadError))
            {
                lastErrorMessage = reloadError;
                LogError(reloadError);
            }
            else
            {
                // Ownership of staging folders has been handed off to the relaunch script.
                PendingSwaps.Clear();
            }
        }

        private static void ConsumeDropItem(string path)
        {
            if (Settings == null || !Settings.DeleteConsumedDropItem)
            {
                return;
            }

            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                else if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch (Exception ex)
            {
                LogWarning("드롭 항목 삭제 실패 (" + path + "): " + ex.Message);
            }
        }

        private static void MarkDropItemFailed(string path, Dictionary<string, DateTime> failedItems)
        {
            if (failedItems == null)
            {
                return;
            }

            try
            {
                if (File.Exists(path))
                {
                    failedItems[path] = File.GetLastWriteTimeUtc(path);
                }
                else if (Directory.Exists(path))
                {
                    DateTime latest = Directory.GetLastWriteTimeUtc(path);
                    string[] allFiles = Directory.GetFiles(path, "*", SearchOption.AllDirectories);
                    for (int i = 0; i < allFiles.Length; i++)
                    {
                        DateTime fw = File.GetLastWriteTimeUtc(allFiles[i]);
                        if (fw > latest)
                        {
                            latest = fw;
                        }
                    }

                    failedItems[path] = latest;
                }
            }
            catch (Exception)
            {
                failedItems[path] = DateTime.UtcNow;
            }
        }

        private static void EnsureDropFolderExists()
        {
            try
            {
                string dropDir = Settings.GetEffectiveDropFolderPath(ModDirectory);
                if (!string.IsNullOrWhiteSpace(dropDir) && !Directory.Exists(dropDir))
                {
                    Directory.CreateDirectory(dropDir);
                }
            }
            catch (Exception ex)
            {
                LogWarning("드롭 폴더 생성 실패: " + ex.Message);
            }
        }

        private static void ClearPendingSwaps(bool deleteStagingDirs)
        {
            if (deleteStagingDirs)
            {
                for (int i = 0; i < PendingSwaps.Count; i++)
                {
                    if (PendingSwaps[i] != null)
                    {
                        ModInstaller.SafeDeleteDirectory(PendingSwaps[i].SourceDir);
                    }
                }
            }

            PendingSwaps.Clear();
        }

        private static void OnGui(UnityModManager.ModEntry modEntry)
        {
            if (Settings == null)
            {
                return;
            }

            GUILayout.Label("<b>ADOFAI Mod Reloader</b> — 인게임에서 모드를 추가/교체하고 즉시 게임을 리로드합니다.");

            if (!string.IsNullOrEmpty(lastStatusMessage))
            {
                GUILayout.Label("<color=#7CFF7C>상태: " + lastStatusMessage + "</color>");
            }

            if (!string.IsNullOrEmpty(lastErrorMessage))
            {
                GUILayout.Label("<color=#FF7070>오류: " + lastErrorMessage + "</color>");
            }

            if (PendingSwaps.Count > 0)
            {
                GUILayout.Label("<color=#FFD466>리로드 대기 중인 교체 모드: " + PendingSwaps.Count + "개</color>");
            }

            GUILayout.Space(6f);

            GUI.enabled = IsEnabled && !GameReloader.IsReloading;

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("ZIP 모드 선택 후 적용", GUILayout.Width(180f), GUILayout.Height(28f)))
            {
                string[] picked = PickModZipFiles();
                ApplySelectedPaths(picked);
            }

            if (GUILayout.Button("폴더 모드 선택 후 적용", GUILayout.Width(180f), GUILayout.Height(28f)))
            {
                string pickedDir = PickModFolder();
                if (!string.IsNullOrWhiteSpace(pickedDir))
                {
                    ApplySelectedPaths(new[] { pickedDir });
                }
            }

            if (GUILayout.Button("지금 게임 리로드", GUILayout.Width(150f), GUILayout.Height(28f)))
            {
                TriggerReload(PendingSwaps.Count > 0 ? "Pending Mod Swap Reload" : "Manual Reload");
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);
            GUILayout.Label("직접 경로 입력 (.zip 파일 또는 Info.json이 있는 모드 폴더):");
            GUILayout.BeginHorizontal();
            manualPathInput = GUILayout.TextField(manualPathInput ?? string.Empty, GUILayout.ExpandWidth(true));
            if (GUILayout.Button("경로로 적용", GUILayout.Width(110f)))
            {
                ApplySelectedPaths(new[] { manualPathInput });
            }
            GUILayout.EndHorizontal();

            GUI.enabled = true;

            GUILayout.Space(10f);
            GUILayout.Label("<b>드롭 폴더 자동 적용</b>");
            string dropDir = Settings.GetEffectiveDropFolderPath(ModDirectory);
            GUILayout.BeginHorizontal();
            GUILayout.Label("감시 폴더: " + dropDir, GUILayout.ExpandWidth(true));
            if (GUILayout.Button("폴더 열기", GUILayout.Width(100f)))
            {
                EnsureDropFolderExists();
                try
                {
                    FileBrowser.Reveal(dropDir);
                }
                catch (Exception ex)
                {
                    lastErrorMessage = "폴더 열기 실패: " + ex.Message;
                }
            }
            GUILayout.EndHorizontal();

            bool watchChanged = GUILayout.Toggle(
                Settings.WatchDropFolder,
                " 드롭 폴더 감시 (.zip 또는 모드 폴더를 넣으면 자동 적용 후 리로드)");
            if (watchChanged != Settings.WatchDropFolder)
            {
                Settings.WatchDropFolder = watchChanged;
                ReloaderRuntimeHost.ClearWatchCache();
                if (watchChanged)
                {
                    EnsureDropFolderExists();
                }
            }

            Settings.AutoReloadAfterInstall = GUILayout.Toggle(
                Settings.AutoReloadAfterInstall,
                " 모드 적용 직후 자동으로 게임 리로드");

            Settings.PreserveExistingSettingsXml = GUILayout.Toggle(
                Settings.PreserveExistingSettingsXml,
                " 기존 모드 덮어쓰기 시 Settings.xml 보존");

            Settings.DeleteConsumedDropItem = GUILayout.Toggle(
                Settings.DeleteConsumedDropItem,
                " 드롭 폴더에서 적용 완료된 항목 자동 삭제 (재시작 루프 방지)");

            Settings.CreateSteamAppIdFile = GUILayout.Toggle(
                Settings.CreateSteamAppIdFile,
                " steam_appid.txt (977950) 자동 생성");

            GUILayout.Space(6f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("재실행 방식:", GUILayout.Width(95f));
            if (GUILayout.Toggle(Settings.LaunchMode == ReloadLaunchMode.Auto, " 자동 (Auto)", GUILayout.Width(110f)))
            {
                Settings.LaunchMode = ReloadLaunchMode.Auto;
            }
            if (GUILayout.Toggle(Settings.LaunchMode == ReloadLaunchMode.DirectExe, " 직접 EXE 실행", GUILayout.Width(120f)))
            {
                Settings.LaunchMode = ReloadLaunchMode.DirectExe;
            }
            if (GUILayout.Toggle(Settings.LaunchMode == ReloadLaunchMode.SteamUri, " Steam URI", GUILayout.Width(110f)))
            {
                Settings.LaunchMode = ReloadLaunchMode.SteamUri;
            }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label(
                "드롭 폴더 확인 주기: " + Settings.DropPollIntervalSeconds.ToString("0.0") + "초",
                GUILayout.Width(180f));
            float polled = GUILayout.HorizontalSlider(Settings.DropPollIntervalSeconds, 0.5f, 5.0f, GUILayout.Width(200f));
            Settings.DropPollIntervalSeconds = Mathf.Round(polled * 2f) * 0.5f;
            GUILayout.EndHorizontal();

            GUILayout.Space(8f);
            showInstalledMods = GUILayout.Toggle(showInstalledMods, " 현재 로드된 모드 목록 보기");
            if (showInstalledMods && UnityModManager.modEntries != null)
            {
                List<UnityModManager.ModEntry> entries = UnityModManager.modEntries;
                for (int i = 0; i < entries.Count; i++)
                {
                    UnityModManager.ModEntry entry = entries[i];
                    if (entry == null || entry.Info == null)
                    {
                        continue;
                    }

                    string state = entry.Enabled ? "ON" : "OFF";
                    GUILayout.Label("  [" + state + "] " + entry.Info.DisplayName + " (" + entry.Info.Id + " v" + entry.Info.Version + ")");
                }
            }
        }

        private static string[] PickModZipFiles()
        {
            try
            {
                string initialDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string downloads = Path.Combine(initialDir, "Downloads");
                if (Directory.Exists(downloads))
                {
                    initialDir = downloads;
                }

                return FileBrowser.PickFiles(
                    initialDir,
                    "ADOFAI Mod ZIP (*.zip)",
                    ZipExtensions,
                    "적용할 모드 ZIP 파일 선택");
            }
            catch (Exception ex)
            {
                lastErrorMessage = "파일 선택 창을 열 수 없습니다: " + ex.Message;
                LogError(lastErrorMessage);
                return null;
            }
        }

        private static string PickModFolder()
        {
            try
            {
                string initialDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string downloads = Path.Combine(initialDir, "Downloads");
                if (Directory.Exists(downloads))
                {
                    initialDir = downloads;
                }

                return FileBrowser.PickFolder(
                    initialDir,
                    "Mod Folder",
                    null,
                    "적용할 모드 폴더 선택 (Info.json 포함)");
            }
            catch (Exception ex)
            {
                lastErrorMessage = "폴더 선택 창을 열 수 없습니다: " + ex.Message;
                LogError(lastErrorMessage);
                return null;
            }
        }

        private static void OnSaveGui(UnityModManager.ModEntry modEntry)
        {
            if (Settings != null)
            {
                Settings.Sanitize();
                Settings.Save(modEntry);
            }
        }

        internal static void Log(string message)
        {
            if (Logger != null)
            {
                Logger.Log(message);
            }
        }

        internal static void LogWarning(string message)
        {
            if (Logger != null)
            {
                Logger.Warning(message);
            }
        }

        internal static void LogError(string message)
        {
            if (Logger != null)
            {
                Logger.Error(message);
            }
        }
    }
}
