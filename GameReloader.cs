using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using ADOFAI.SteamIntegration;
using UnityEngine;

namespace AdofaiModReloader
{
    internal static class GameReloader
    {
        internal const string ReloadInfoPrefKey = "AdofaiModReloader_LastReloadInfo";
        private const string SteamAppId = "977950";
        private const string SteamRungameUri = "steam://rungameid/977950";
        private const string SteamLaunchDialogUri = "steam://launch/977950/Dialog";

        private static bool reloadRequested;

        internal static bool IsReloading
        {
            get { return reloadRequested; }
        }

        internal static void ResetState()
        {
            reloadRequested = false;
        }

        internal static void EnsureSteamAppIdFile()
        {
            try
            {
                string gameRoot = GetGameRootDirectory();
                if (string.IsNullOrWhiteSpace(gameRoot))
                {
                    return;
                }

                string appIdPath = Path.Combine(gameRoot, "steam_appid.txt");
                if (!File.Exists(appIdPath))
                {
                    File.WriteAllText(appIdPath, SteamAppId + Environment.NewLine, new UTF8Encoding(false));
                    Main.Log("steam_appid.txt (977950) 파일을 생성했습니다: " + appIdPath);
                }
            }
            catch (Exception ex)
            {
                Main.LogWarning("steam_appid.txt 생성 중 오류: " + ex.Message);
            }
        }

        internal static bool TryReloadGame(
            List<PendingSwapOperation> pendingSwaps,
            string reloadSummary,
            ReloadLaunchMode launchMode,
            bool ensureSteamAppId,
            out string errorMessage)
        {
            errorMessage = null;

            if (reloadRequested)
            {
                errorMessage = "이미 게임 리로드가 진행 중입니다.";
                return false;
            }

            if (ADOBase.platform != Platform.Windows)
            {
                errorMessage = "자동 게임 리로드는 현재 Windows 환경에서만 지원됩니다.";
                return false;
            }

            if (ensureSteamAppId)
            {
                EnsureSteamAppIdFile();
            }

            string exePath = ResolveGameExecutablePath();
            string gameRoot = GetGameRootDirectory();
            bool useSteamUri = ShouldUseSteamUri(launchMode);

            if (!useSteamUri && (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)))
            {
                errorMessage = "게임 실행 파일(.exe)을 찾을 수 없습니다: " + (exePath ?? "(null)");
                return false;
            }

            reloadRequested = true;

            try
            {
                string summary = string.IsNullOrWhiteSpace(reloadSummary) ? "Manual Reload" : reloadSummary;
                PlayerPrefs.SetString(ReloadInfoPrefKey, summary);
                PlayerPrefs.Save();

                string scriptPath = WriteRelaunchHelperScript(
                    Process.GetCurrentProcess().Id,
                    pendingSwaps,
                    useSteamUri,
                    exePath,
                    gameRoot);

                ProcessStartInfo startInfo = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + scriptPath + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                Process helper = Process.Start(startInfo);
                if (helper == null)
                {
                    throw new InvalidOperationException("재실행 헬퍼 프로세스를 시작하지 못했습니다.");
                }

                Main.Log("게임 리로드를 시작합니다 (" + (useSteamUri ? "Steam URI" : "Direct EXE") + "): " + summary);
                Application.Quit();
                return true;
            }
            catch (Exception ex)
            {
                Main.LogWarning("헬퍼 스크립트 기반 리로드 실패: " + ex.Message);

                // If there are pending locked-file swaps, do not silently skip them.
                if (pendingSwaps != null && pendingSwaps.Count > 0)
                {
                    reloadRequested = false;
                    errorMessage = "잠긴 모드 파일 교체 헬퍼 실행에 실패했습니다: " + ex.Message;
                    return false;
                }

                // Fallback to AutoUpdate-style immediate restart when no swap is needed.
                try
                {
                    if (useSteamUri)
                    {
                        Application.OpenURL(SteamLaunchDialogUri);
                    }
                    else
                    {
                        Process.Start(exePath);
                    }

                    Application.Quit();
                    return true;
                }
                catch (Exception fallbackEx)
                {
                    reloadRequested = false;
                    errorMessage = "게임 리로드에 실패했습니다: " + fallbackEx.Message;
                    return false;
                }
            }
        }

        private static bool ShouldUseSteamUri(ReloadLaunchMode launchMode)
        {
            if (launchMode == ReloadLaunchMode.SteamUri)
            {
                return true;
            }

            if (launchMode == ReloadLaunchMode.DirectExe)
            {
                return false;
            }

            return SteamController.initialized;
        }

        private static string GetGameRootDirectory()
        {
            string dataPath = Application.dataPath;
            if (string.IsNullOrWhiteSpace(dataPath))
            {
                return null;
            }

            DirectoryInfo parent = Directory.GetParent(dataPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return parent != null ? parent.FullName : null;
        }

        private static string ResolveGameExecutablePath()
        {
            string dataPath = Application.dataPath;
            if (!string.IsNullOrWhiteSpace(dataPath) && dataPath.EndsWith("_Data", StringComparison.OrdinalIgnoreCase))
            {
                string candidate = dataPath.Substring(0, dataPath.Length - 5) + ".exe";
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            try
            {
                ProcessModule mainModule = Process.GetCurrentProcess().MainModule;
                if (mainModule != null && File.Exists(mainModule.FileName))
                {
                    return mainModule.FileName;
                }
            }
            catch (Exception)
            {
                // Ignore if MainModule is inaccessible.
            }

            return null;
        }

        private static string WriteRelaunchHelperScript(
            int currentPid,
            List<PendingSwapOperation> pendingSwaps,
            bool useSteamUri,
            string exePath,
            string gameRoot)
        {
            string scriptPath = Path.Combine(
                Path.GetTempPath(),
                "AdofaiModReloader_Relaunch_" + Guid.NewGuid().ToString("N") + ".ps1");

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Continue'");
            sb.AppendLine("$targetPid = " + currentPid);
            sb.AppendLine("for ($i = 0; $i -lt 120; $i++) {");
            sb.AppendLine("    if (-not (Get-Process -Id $targetPid -ErrorAction SilentlyContinue)) { break }");
            sb.AppendLine("    Start-Sleep -Milliseconds 250");
            sb.AppendLine("}");
            sb.AppendLine("Start-Sleep -Milliseconds 500");

            if (pendingSwaps != null && pendingSwaps.Count > 0)
            {
                sb.AppendLine("function Copy-ModDir([string]$src, [string]$dst, [bool]$preserveSettings) {");
                sb.AppendLine("    if (-not (Test-Path -LiteralPath $dst)) { New-Item -ItemType Directory -Path $dst -Force | Out-Null }");
                sb.AppendLine("    Get-ChildItem -LiteralPath $src -Force | ForEach-Object {");
                sb.AppendLine("        $destPath = Join-Path $dst $_.Name");
                sb.AppendLine("        if ($_.PSIsContainer) {");
                sb.AppendLine("            Copy-ModDir $_.FullName $destPath $preserveSettings");
                sb.AppendLine("        } else {");
                sb.AppendLine("            if ($preserveSettings -and $_.Name -ieq 'Settings.xml' -and (Test-Path -LiteralPath $destPath)) { return }");
                sb.AppendLine("            Copy-Item -LiteralPath $_.FullName -Destination $destPath -Force");
                sb.AppendLine("        }");
                sb.AppendLine("    }");
                sb.AppendLine("}");

                for (int i = 0; i < pendingSwaps.Count; i++)
                {
                    PendingSwapOperation op = pendingSwaps[i];
                    if (op == null || string.IsNullOrWhiteSpace(op.SourceDir) || string.IsNullOrWhiteSpace(op.TargetDir))
                    {
                        continue;
                    }

                    string src = EscapePsSingleQuoted(op.SourceDir);
                    string dst = EscapePsSingleQuoted(op.TargetDir);
                    string preserve = op.PreserveSettingsXml ? "$true" : "$false";

                    sb.AppendLine("try {");
                    sb.AppendLine("    if (Test-Path -LiteralPath '" + src + "') {");
                    sb.AppendLine("        Copy-ModDir '" + src + "' '" + dst + "' " + preserve);
                    sb.AppendLine("        Remove-Item -LiteralPath '" + src + "' -Recurse -Force -ErrorAction SilentlyContinue");
                    sb.AppendLine("    }");
                    sb.AppendLine("} catch {}");
                }
            }

            if (useSteamUri)
            {
                sb.AppendLine("try {");
                sb.AppendLine("    Start-Process '" + SteamRungameUri + "'");
                sb.AppendLine("} catch {");
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    sb.AppendLine("    Start-Process -FilePath '" + EscapePsSingleQuoted(exePath) + "' -WorkingDirectory '" + EscapePsSingleQuoted(gameRoot ?? Path.GetDirectoryName(exePath)) + "'");
                }
                sb.AppendLine("}");
            }
            else
            {
                sb.AppendLine("Start-Process -FilePath '" + EscapePsSingleQuoted(exePath) + "' -WorkingDirectory '" + EscapePsSingleQuoted(gameRoot ?? Path.GetDirectoryName(exePath)) + "'");
            }

            sb.AppendLine("Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue");

            // UTF-8 with BOM ensures Windows PowerShell 5.1 parses non-ASCII (Korean) paths properly.
            File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            return scriptPath;
        }

        private static string EscapePsSingleQuoted(string value)
        {
            return string.IsNullOrEmpty(value) ? string.Empty : value.Replace("'", "''");
        }
    }
}
