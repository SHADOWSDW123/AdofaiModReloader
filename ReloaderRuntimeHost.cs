using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace AdofaiModReloader
{
    internal sealed class ReloaderRuntimeHost : MonoBehaviour
    {
        private sealed class CandidateState
        {
            public long Size;
            public DateTime LastWriteUtc;
            public int StableTicks;
        }

        private static ReloaderRuntimeHost instance;

        private readonly Dictionary<string, CandidateState> candidates =
            new Dictionary<string, CandidateState>(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, DateTime> failedItems =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        private float nextPollTime;

        internal static void EnsureCreated()
        {
            if (instance != null)
            {
                return;
            }

            GameObject go = new GameObject("AdofaiModReloader_RuntimeHost");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<ReloaderRuntimeHost>();
        }

        internal static void DestroyInstance()
        {
            if (instance == null)
            {
                return;
            }

            ReloaderRuntimeHost existing = instance;
            instance = null;
            if (existing != null && existing.gameObject != null)
            {
                Destroy(existing.gameObject);
            }
        }

        internal static void ClearWatchCache()
        {
            if (instance != null)
            {
                instance.candidates.Clear();
                instance.failedItems.Clear();
            }
        }

        private void Update()
        {
            if (!Main.IsEnabled || GameReloader.IsReloading)
            {
                return;
            }

            ModReloaderSettings settings = Main.Settings;
            if (settings == null || !settings.WatchDropFolder)
            {
                return;
            }

            if (Time.unscaledTime < nextPollTime)
            {
                return;
            }

            nextPollTime = Time.unscaledTime + settings.DropPollIntervalSeconds;
            PollDropFolder(settings);
        }

        private void PollDropFolder(ModReloaderSettings settings)
        {
            string dropDir = settings.GetEffectiveDropFolderPath(Main.ModDirectory);
            if (string.IsNullOrWhiteSpace(dropDir) || !Directory.Exists(dropDir))
            {
                return;
            }

            HashSet<string> seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<string> readyPaths = new List<string>();

            try
            {
                string[] zipFiles = Directory.GetFiles(dropDir, "*.zip");
                for (int i = 0; i < zipFiles.Length; i++)
                {
                    string filePath = zipFiles[i];
                    seenPaths.Add(filePath);
                    if (CheckFileReady(filePath))
                    {
                        readyPaths.Add(filePath);
                    }
                }

                string[] subDirs = Directory.GetDirectories(dropDir);
                for (int i = 0; i < subDirs.Length; i++)
                {
                    string dirPath = subDirs[i];
                    string dirName = Path.GetFileName(dirPath);
                    if (string.IsNullOrEmpty(dirName) || dirName.StartsWith("_", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    seenPaths.Add(dirPath);
                    if (CheckDirectoryReady(dirPath))
                    {
                        readyPaths.Add(dirPath);
                    }
                }
            }
            catch (Exception ex)
            {
                Main.LogWarning("드롭 폴더 스캔 중 오류: " + ex.Message);
                return;
            }

            PruneRemovedCandidates(seenPaths);

            if (readyPaths.Count > 0)
            {
                Main.ApplyDroppedMods(readyPaths, failedItems);
            }
        }

        private bool CheckFileReady(string filePath)
        {
            FileInfo info;
            try
            {
                info = new FileInfo(filePath);
                if (!info.Exists || info.Length == 0)
                {
                    return false;
                }
            }
            catch (Exception)
            {
                return false;
            }

            DateTime failedWriteUtc;
            if (failedItems.TryGetValue(filePath, out failedWriteUtc) && failedWriteUtc == info.LastWriteTimeUtc)
            {
                return false;
            }

            CandidateState state;
            if (!candidates.TryGetValue(filePath, out state))
            {
                candidates[filePath] = new CandidateState
                {
                    Size = info.Length,
                    LastWriteUtc = info.LastWriteTimeUtc,
                    StableTicks = 0
                };
                return false;
            }

            if (state.Size == info.Length && state.LastWriteUtc == info.LastWriteTimeUtc)
            {
                state.StableTicks++;
            }
            else
            {
                state.Size = info.Length;
                state.LastWriteUtc = info.LastWriteTimeUtc;
                state.StableTicks = 0;
                return false;
            }

            if (state.StableTicks < 1)
            {
                return false;
            }

            return CanOpenFileExclusively(filePath);
        }

        private bool CheckDirectoryReady(string dirPath)
        {
            DateTime lastWriteUtc;
            long fileCount;
            try
            {
                DirectoryInfo info = new DirectoryInfo(dirPath);
                if (!info.Exists)
                {
                    return false;
                }

                lastWriteUtc = info.LastWriteTimeUtc;
                string[] allFiles = Directory.GetFiles(dirPath, "*", SearchOption.AllDirectories);
                fileCount = allFiles.Length;
                if (fileCount == 0)
                {
                    return false;
                }

                for (int i = 0; i < allFiles.Length; i++)
                {
                    DateTime fw = File.GetLastWriteTimeUtc(allFiles[i]);
                    if (fw > lastWriteUtc)
                    {
                        lastWriteUtc = fw;
                    }
                }
            }
            catch (Exception)
            {
                return false;
            }

            DateTime failedWriteUtc;
            if (failedItems.TryGetValue(dirPath, out failedWriteUtc) && failedWriteUtc == lastWriteUtc)
            {
                return false;
            }

            CandidateState state;
            if (!candidates.TryGetValue(dirPath, out state))
            {
                candidates[dirPath] = new CandidateState
                {
                    Size = fileCount,
                    LastWriteUtc = lastWriteUtc,
                    StableTicks = 0
                };
                return false;
            }

            if (state.Size == fileCount && state.LastWriteUtc == lastWriteUtc)
            {
                state.StableTicks++;
            }
            else
            {
                state.Size = fileCount;
                state.LastWriteUtc = lastWriteUtc;
                state.StableTicks = 0;
                return false;
            }

            return state.StableTicks >= 1;
        }

        private void PruneRemovedCandidates(HashSet<string> seenPaths)
        {
            if (candidates.Count > 0)
            {
                List<string> stale = null;
                foreach (string key in candidates.Keys)
                {
                    if (!seenPaths.Contains(key))
                    {
                        if (stale == null)
                        {
                            stale = new List<string>();
                        }

                        stale.Add(key);
                    }
                }

                if (stale != null)
                {
                    for (int i = 0; i < stale.Count; i++)
                    {
                        candidates.Remove(stale[i]);
                    }
                }
            }

            if (failedItems.Count > 0)
            {
                List<string> staleFailed = null;
                foreach (string key in failedItems.Keys)
                {
                    if (!seenPaths.Contains(key))
                    {
                        if (staleFailed == null)
                        {
                            staleFailed = new List<string>();
                        }

                        staleFailed.Add(key);
                    }
                }

                if (staleFailed != null)
                {
                    for (int i = 0; i < staleFailed.Count; i++)
                    {
                        failedItems.Remove(staleFailed[i]);
                    }
                }
            }
        }

        private static bool CanOpenFileExclusively(string filePath)
        {
            try
            {
                using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    return fs.Length > 0;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
