using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityModManagerNet;

namespace AdofaiModReloader
{
    [Serializable]
    internal sealed class ModManifestDto
    {
        public string Id = string.Empty;
        public string DisplayName = string.Empty;
        public string Version = string.Empty;
        public string AssemblyName = string.Empty;
        public string EntryMethod = string.Empty;
    }

    internal sealed class PendingSwapOperation
    {
        public string ModId { get; set; }
        public string SourceDir { get; set; }
        public string TargetDir { get; set; }
        public bool PreserveSettingsXml { get; set; }
    }

    internal sealed class ModInstallResult
    {
        public bool Success { get; set; }
        public string ModId { get; set; }
        public string DisplayName { get; set; }
        public string Version { get; set; }
        public bool RequiresRestartToSwap { get; set; }
        public PendingSwapOperation PendingSwap { get; set; }
        public string ErrorMessage { get; set; }

        public string GetSummaryLabel()
        {
            string name = string.IsNullOrWhiteSpace(DisplayName) ? ModId : DisplayName;
            return string.IsNullOrWhiteSpace(Version) ? name : (name + " v" + Version);
        }
    }

    internal static class ModInstaller
    {
        private const string ManifestFileName = "Info.json";
        private const string SettingsFileName = "Settings.xml";
        private const int MaxManifestSearchDepth = 2;

        internal static ModInstallResult InstallFromPath(string sourcePath, bool preserveSettingsXml)
        {
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                return Fail("경로가 비어 있습니다.");
            }

            string normalizedSource;
            try
            {
                normalizedSource = Path.GetFullPath(sourcePath.Trim().Trim('"'));
            }
            catch (Exception ex)
            {
                return Fail("유효하지 않은 경로입니다: " + ex.Message);
            }

            if (File.Exists(normalizedSource))
            {
                if (!normalizedSource.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    return Fail("지원하지 않는 파일 형식입니다. .zip 파일 또는 모드 폴더를 선택하세요.");
                }

                return InstallFromZip(normalizedSource, preserveSettingsXml);
            }

            if (Directory.Exists(normalizedSource))
            {
                return InstallFromDirectory(normalizedSource, preserveSettingsXml);
            }

            return Fail("지정한 파일 또는 폴더를 찾을 수 없습니다: " + normalizedSource);
        }

        private static ModInstallResult InstallFromZip(string zipPath, bool preserveSettingsXml)
        {
            string tempExtractDir = CreateTempDir("AdofaiModReloader_Extract_");
            try
            {
                ZipUtils.Unzip(zipPath, tempExtractDir);
                return InstallFromExtractedOrSourceDirectory(tempExtractDir, preserveSettingsXml, isTempDirectory: true);
            }
            catch (Exception ex)
            {
                SafeDeleteDirectory(tempExtractDir);
                return Fail("ZIP 압축 해제에 실패했습니다: " + ex.Message);
            }
        }

        private static ModInstallResult InstallFromDirectory(string directoryPath, bool preserveSettingsXml)
        {
            return InstallFromExtractedOrSourceDirectory(directoryPath, preserveSettingsXml, isTempDirectory: false);
        }

        private static ModInstallResult InstallFromExtractedOrSourceDirectory(
            string rootDir,
            bool preserveSettingsXml,
            bool isTempDirectory)
        {
            bool keepTempDirForSwap = false;
            string stagingDir = null;

            try
            {
                string modRootDir;
                string locateError;
                if (!TryFindModRootDirectory(rootDir, out modRootDir, out locateError))
                {
                    return Fail(locateError);
                }

                string manifestPath = Path.Combine(modRootDir, ManifestFileName);
                ModManifestDto manifest;
                string manifestError;
                if (!TryReadManifest(manifestPath, out manifest, out manifestError))
                {
                    return Fail(manifestError);
                }

                string modsPath = UnityModManager.modsPath;
                if (string.IsNullOrWhiteSpace(modsPath))
                {
                    return Fail("UnityModManager.modsPath를 확인할 수 없습니다.");
                }

                string fullModsPath = Path.GetFullPath(modsPath);
                string targetDir = Path.GetFullPath(Path.Combine(fullModsPath, manifest.Id));
                if (!IsSubPathOf(targetDir, fullModsPath))
                {
                    return Fail("모드 Id가 Mods 폴더 외부를 가리킵니다: " + manifest.Id);
                }

                if (string.Equals(Path.GetFullPath(modRootDir), targetDir, StringComparison.OrdinalIgnoreCase))
                {
                    return Fail("이미 Mods 폴더에 설치된 동일한 경로입니다: " + targetDir);
                }

                bool mustStageForExitSwap = ShouldDeferSwapOnExit(manifest.Id, targetDir);
                if (!mustStageForExitSwap)
                {
                    try
                    {
                        CopyDirectoryRecursive(modRootDir, targetDir, preserveSettingsXml);
                        return new ModInstallResult
                        {
                            Success = true,
                            ModId = manifest.Id,
                            DisplayName = manifest.DisplayName,
                            Version = manifest.Version,
                            RequiresRestartToSwap = false
                        };
                    }
                    catch (IOException)
                    {
                        mustStageForExitSwap = true;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        mustStageForExitSwap = true;
                    }
                }

                // Target files are currently loaded or locked: stage them cleanly for swap right after exit.
                stagingDir = CreateTempDir("AdofaiModReloader_PendingSwap_" + manifest.Id + "_");
                CopyDirectoryRecursive(modRootDir, stagingDir, preserveSettingsXml: false);
                keepTempDirForSwap = true;

                return new ModInstallResult
                {
                    Success = true,
                    ModId = manifest.Id,
                    DisplayName = manifest.DisplayName,
                    Version = manifest.Version,
                    RequiresRestartToSwap = true,
                    PendingSwap = new PendingSwapOperation
                    {
                        ModId = manifest.Id,
                        SourceDir = stagingDir,
                        TargetDir = targetDir,
                        PreserveSettingsXml = preserveSettingsXml
                    }
                };
            }
            catch (Exception ex)
            {
                if (!keepTempDirForSwap && stagingDir != null)
                {
                    SafeDeleteDirectory(stagingDir);
                }

                return Fail("모드 설치 중 오류가 발생했습니다: " + ex.Message);
            }
            finally
            {
                if (isTempDirectory)
                {
                    SafeDeleteDirectory(rootDir);
                }
            }
        }

        private static bool ShouldDeferSwapOnExit(string modId, string targetDir)
        {
            if (!Directory.Exists(targetDir))
            {
                return false;
            }

            if (string.Equals(modId, Main.ModId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            List<UnityModManager.ModEntry> entries = UnityModManager.modEntries;
            if (entries != null)
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    UnityModManager.ModEntry entry = entries[i];
                    if (entry != null
                        && entry.Info != null
                        && string.Equals(entry.Info.Id, modId, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool TryFindModRootDirectory(string rootDir, out string modRootDir, out string error)
        {
            modRootDir = null;
            error = null;

            string current = rootDir;
            for (int depth = 0; depth <= MaxManifestSearchDepth; depth++)
            {
                if (File.Exists(Path.Combine(current, ManifestFileName)))
                {
                    modRootDir = current;
                    return true;
                }

                string[] files = Directory.GetFiles(current);
                string[] subDirs = Directory.GetDirectories(current);

                // Ignore macOS metadata folder if present in downloaded archives.
                List<string> candidateDirs = new List<string>(subDirs.Length);
                for (int i = 0; i < subDirs.Length; i++)
                {
                    string dirName = Path.GetFileName(subDirs[i]);
                    if (!string.Equals(dirName, "__MACOSX", StringComparison.OrdinalIgnoreCase))
                    {
                        candidateDirs.Add(subDirs[i]);
                    }
                }

                if (files.Length == 0 && candidateDirs.Count == 1)
                {
                    current = candidateDirs[0];
                    continue;
                }

                List<string> dirsWithManifest = new List<string>();
                for (int i = 0; i < candidateDirs.Count; i++)
                {
                    if (File.Exists(Path.Combine(candidateDirs[i], ManifestFileName)))
                    {
                        dirsWithManifest.Add(candidateDirs[i]);
                    }
                }

                if (dirsWithManifest.Count == 1)
                {
                    modRootDir = dirsWithManifest[0];
                    return true;
                }

                if (dirsWithManifest.Count > 1)
                {
                    error = "압축/폴더 안에 Info.json이 여러 개 포함되어 있어 모드를 특정할 수 없습니다.";
                    return false;
                }

                break;
            }

            error = "Info.json을 찾을 수 없습니다. 올바른 UnityModManager 모드인지 확인하세요.";
            return false;
        }

        private static bool TryReadManifest(string manifestPath, out ModManifestDto manifest, out string error)
        {
            manifest = null;
            error = null;

            string json;
            try
            {
                json = File.ReadAllText(manifestPath);
            }
            catch (Exception ex)
            {
                error = "Info.json을 읽을 수 없습니다: " + ex.Message;
                return false;
            }

            try
            {
                manifest = JsonUtility.FromJson<ModManifestDto>(json);
            }
            catch (Exception ex)
            {
                error = "Info.json 파싱에 실패했습니다: " + ex.Message;
                return false;
            }

            if (manifest == null || string.IsNullOrWhiteSpace(manifest.Id))
            {
                error = "Info.json에 유효한 Id 필드가 없습니다.";
                return false;
            }

            manifest.Id = manifest.Id.Trim();
            if (!IsSafeModId(manifest.Id))
            {
                error = "Info.json의 Id에 허용되지 않는 문자가 포함되어 있습니다: " + manifest.Id;
                return false;
            }

            if (!string.IsNullOrWhiteSpace(manifest.AssemblyName))
            {
                string dllPath = Path.Combine(Path.GetDirectoryName(manifestPath), manifest.AssemblyName.Trim());
                if (!File.Exists(dllPath))
                {
                    error = "Info.json에 지정된 AssemblyName 파일을 찾을 수 없습니다: " + manifest.AssemblyName;
                    return false;
                }
            }

            return true;
        }

        private static bool IsSafeModId(string modId)
        {
            if (string.IsNullOrWhiteSpace(modId) || modId == "." || modId == ".." || modId.Contains(".."))
            {
                return false;
            }

            char[] invalid = Path.GetInvalidFileNameChars();
            for (int i = 0; i < modId.Length; i++)
            {
                char c = modId[i];
                if (c == '/' || c == '\\' || Array.IndexOf(invalid, c) >= 0)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsSubPathOf(string candidatePath, string basePath)
        {
            string normalizedBase = basePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            string normalizedCandidate = candidatePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return normalizedCandidate.StartsWith(normalizedBase, StringComparison.OrdinalIgnoreCase);
        }

        private static void CopyDirectoryRecursive(string sourceDir, string targetDir, bool preserveSettingsXml)
        {
            Directory.CreateDirectory(targetDir);

            string[] files = Directory.GetFiles(sourceDir);
            for (int i = 0; i < files.Length; i++)
            {
                string sourceFile = files[i];
                string fileName = Path.GetFileName(sourceFile);
                string destFile = Path.Combine(targetDir, fileName);

                if (preserveSettingsXml
                    && string.Equals(fileName, SettingsFileName, StringComparison.OrdinalIgnoreCase)
                    && File.Exists(destFile))
                {
                    continue;
                }

                File.Copy(sourceFile, destFile, overwrite: true);
            }

            string[] subDirs = Directory.GetDirectories(sourceDir);
            for (int i = 0; i < subDirs.Length; i++)
            {
                string subDir = subDirs[i];
                string dirName = Path.GetFileName(subDir);
                if (string.Equals(dirName, "__MACOSX", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                CopyDirectoryRecursive(subDir, Path.Combine(targetDir, dirName), preserveSettingsXml);
            }
        }

        private static string CreateTempDir(string prefix)
        {
            string path = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        internal static void SafeDeleteDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                return;
            }

            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (Exception)
            {
                // Best-effort cleanup.
            }
        }

        private static ModInstallResult Fail(string message)
        {
            return new ModInstallResult
            {
                Success = false,
                ErrorMessage = message
            };
        }
    }
}
