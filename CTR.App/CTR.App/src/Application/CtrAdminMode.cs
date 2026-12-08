// =============================================================================
// CTR.App — Admin Mode Detection
// =============================================================================
// Admin mode unlocks the Schema Viewer's "edit defaults" features. Detection
// is two-factor:
//   1) The unlock file must exist in the CTR deploy folder.
//   2) The file must contain the AdminToken string (anywhere in the file).
//
// Two-factor stops accidental admin activation from an empty admin.unlock
// dropped by mistake. Distribute the file with the token line inside it.
//
// Unlock file:  %APPDATA%\Autodesk\Revit\Addins\<ver>\CTR\admin.unlock
// File contents (recommended):
//     CT | Revit Admin Unlock
//     Token: CTR-ADMIN-7F9A3E2B-4D8C-4615-9CF0-A5E2D4F8B1C9
//
// IMPORTANT: This file MUST NOT be bundled with installers or distros. It
// is hand-distributed by the CT | Revit owner to a small group of admins.
//   - The Inno Setup script has an explicit [Files] manifest — admin.unlock
//     is not on it and never will be.
//   - The MSBuild deploy target copies only from $(TargetDir); admin.unlock
//     lives in %APPDATA% (not the build output) so it never gets picked up.
//   - The .gitignore tree in the CTR.App repo should also exclude
//     admin.unlock as defence in depth.
//
// To rotate the token (e.g. after losing track of who has admin.unlock files
// in the wild): change AdminToken below, rebuild, and redistribute new
// admin.unlock files to the people who should still have access. Old files
// stop working as soon as users update the .dll.
// =============================================================================

using System;
using System.IO;
using System.Reflection;

namespace CTR.App.Application;

public static class CtrAdminMode
{
    public const string UnlockFileName = "admin.unlock";

    /// <summary>
    /// Required token. Must appear (case-sensitive) somewhere in the
    /// admin.unlock file's contents. Change here to rotate.
    /// </summary>
    public const string AdminToken = "CTR-ADMIN-7F9A3E2B-4D8C-4615-9CF0-A5E2D4F8B1C9";

    /// <summary>
    /// True when an <c>admin.unlock</c> file exists next to the deployed
    /// CTR.App.dll AND its contents contain <see cref="AdminToken"/>.
    /// Cheap — a stat + small read, safe to call from dialog constructors.
    /// </summary>
    public static bool IsUnlocked
    {
        get
        {
            try
            {
                string path = UnlockFilePath;
                if (!File.Exists(path)) return false;

                // 4 KB cap is plenty — the file is meant to hold a token,
                // not a payload. Anything larger is suspicious.
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                int len = (int)Math.Min(fs.Length, 4096);
                byte[] buf = new byte[len];
                int read = 0;
                while (read < len)
                {
                    int n = fs.Read(buf, read, len - read);
                    if (n <= 0) break;
                    read += n;
                }
                string contents = System.Text.Encoding.UTF8.GetString(buf, 0, read);
                return contents.Contains(AdminToken, StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>Full path to the expected unlock file location.</summary>
    public static string UnlockFilePath
    {
        get
        {
            string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)
                      ?? Environment.CurrentDirectory;
            return Path.Combine(dir, UnlockFileName);
        }
    }
}
