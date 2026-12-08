// =============================================================================
// CTR.App — Legacy file migration (the CTR rename, 2026-12-08)
// =============================================================================
// Runs FIRST in OnStartup, before anything reads settings. Moves what earlier
// builds left on this computer under the old brand (Compat.LegacyNames) to the
// CTR locations:
//
//   %APPDATA%\<old>\Revit        → %APPDATA%\CTR\Revit        (every tool's settings,
//                                  logs, caches; the Usage\ and BugReports\ folders of
//                                  the removed usage / bug-report tools come along unused)
//   Documents\<old> Drafts       → Documents\CTR Drafts
//   Addins\<ver>\<old>\ family_browser_config.json, the local-settings sidecar and
//                                  admin.unlock → this add-in's folder (copied; the installer
//                                  does the same on upgrade and deletes the old folder)
//
// A folder moves whole when the CTR one doesn't exist yet; otherwise missing
// files are copied across and the old folder is deleted only when every file
// made it. Nothing here throws; what it did is appended to
// %APPDATA%\CTR\Revit\Migration.log.
//
// NOT touched: %LOCALAPPDATA%\<old>\Revit (licence lease) and
// %LOCALAPPDATA%\<old>.App.msalcache.bin (sign-in cache). CT-R has no sign-in
// since 2026-12-08, and CTR Framing's own sign-in helper still uses both.
// =============================================================================

using System.IO;
using System.Reflection;
using CTR.Core.Compat;

namespace CTR.App.Application;

internal static class LegacyFileMigration
{
    private const string Folder = "CTR";

    public static void Run()
    {
        var log = new List<string>();
        try
        {
            string appData   = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

            MoveTree(Path.Combine(appData, LegacyNames.Folder, "Revit"), Path.Combine(appData, Folder, "Revit"), log);
            // The add-in's scratch shared parameter file is regenerated on demand (fixed GUIDs).
            TryDelete(Path.Combine(appData, Folder, "Revit", LegacyNames.SharedParameterFile), log);
            DeleteIfEmpty(Path.Combine(appData, LegacyNames.Folder));

            if (!string.IsNullOrEmpty(documents))
                MoveTree(Path.Combine(documents, LegacyNames.DraftsFolder), Path.Combine(documents, "CTR Drafts"), log);

            string? addinDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string? addinsRoot = addinDir == null ? null : Path.GetDirectoryName(addinDir);
            if (addinDir != null && addinsRoot != null)
            {
                string oldDir = Path.Combine(addinsRoot, LegacyNames.Folder);
                if (!string.Equals(Path.GetFullPath(oldDir), Path.GetFullPath(addinDir), StringComparison.OrdinalIgnoreCase))
                {
                    CopyIfMissing(Path.Combine(oldDir, "family_browser_config.json"),
                                  Path.Combine(addinDir, "family_browser_config.json"), log);
                    CopyIfMissing(Path.Combine(oldDir, LegacyNames.LocalSettingsFile),
                                  Path.Combine(addinDir, "ctr_local_settings.json"), log);
                    CopyIfMissing(Path.Combine(oldDir, "admin.unlock"),
                                  Path.Combine(addinDir, "admin.unlock"), log);
                }
            }
        }
        catch (Exception ex)
        {
            log.Add("migration stopped: " + ex.Message);
        }

        if (log.Count == 0) return;
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Folder, "Revit");
            Directory.CreateDirectory(dir);
            File.AppendAllLines(Path.Combine(dir, "Migration.log"),
                log.Select(l => $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {l}"));
        }
        catch { /* logging is best effort */ }
    }

    /// <summary>Move <paramref name="from"/> to <paramref name="to"/>, or merge into an existing one.</summary>
    private static void MoveTree(string from, string to, List<string> log)
    {
        try
        {
            if (!Directory.Exists(from)) return;
            if (!Directory.Exists(to))
            {
                string? parent = Path.GetDirectoryName(to);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                try
                {
                    Directory.Move(from, to);
                    log.Add($"moved {from} → {to}");
                    return;
                }
                catch (IOException)
                {
                    // Another volume or a locked file: fall through to the copy.
                }
            }

            bool complete = true;
            int copied = 0;
            foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                string target = Path.Combine(to, Path.GetRelativePath(from, file));
                try
                {
                    if (!File.Exists(target))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Copy(file, target);
                        copied++;
                    }
                }
                catch
                {
                    complete = false;
                }
            }
            log.Add($"merged {copied} file(s) from {from} into {to}" + (complete ? "" : " (some could not be copied; old folder kept)"));
            if (complete)
            {
                try { Directory.Delete(from, recursive: true); }
                catch { log.Add($"could not delete {from}"); }
            }
        }
        catch (Exception ex)
        {
            log.Add($"could not move {from}: {ex.Message}");
        }
    }

    private static void CopyIfMissing(string from, string to, List<string> log)
    {
        try
        {
            if (!File.Exists(from) || File.Exists(to)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from, to);
            log.Add($"copied {from} → {to}");
        }
        catch (Exception ex)
        {
            log.Add($"could not copy {from}: {ex.Message}");
        }
    }

    private static void TryDelete(string path, List<string> log)
    {
        try
        {
            if (!File.Exists(path)) return;
            File.Delete(path);
            log.Add($"deleted {path}");
        }
        catch { /* harmless leftover */ }
    }

    private static void DeleteIfEmpty(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch { /* leave it */ }
    }
}
