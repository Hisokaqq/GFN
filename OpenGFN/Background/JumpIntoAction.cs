using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using OpenGFN.Core;

namespace OpenGFN.Background
{
    /// <summary>
    /// Auto-launches a configured game (steam://run/<id>), shortcut (.lnk/.url), or program (.exe)
    /// once OpenGFN finishes initializing the desktop.
    /// Uses ShellExecute (NOT StartClean) so steam:// URIs reach Steam/SalsaSteam with shader caches intact.
    /// </summary>
    internal static class JumpIntoAction
    {
        public static string NormalizeTarget(string rawTarget)
        {
            if (string.IsNullOrWhiteSpace(rawTarget))
                return null;

            string trimmed = rawTarget.Trim();

            // Pure numeric AppID -> steam://run/<AppID>
            bool allDigits = true;
            foreach (char c in trimmed)
            {
                if (!char.IsDigit(c))
                {
                    allDigits = false;
                    break;
                }
            }

            if (allDigits)
                return "steam://run/" + trimmed;

            return trimmed;
        }

        public static bool IsSteamProtocolTarget(string target)
        {
            if (string.IsNullOrWhiteSpace(target))
                return false;

            if (target.StartsWith("steam://", StringComparison.OrdinalIgnoreCase))
                return true;

            if (target.EndsWith(".url", StringComparison.OrdinalIgnoreCase) && File.Exists(target))
            {
                try
                {
                    return File.ReadAllText(target).IndexOf("steam://", StringComparison.OrdinalIgnoreCase) >= 0;
                }
                catch
                {
                    return false;
                }
            }

            return false;
        }

        public static async Task RunIfConfiguredAsync()
        {
            if (!Settings.Current.JumpIntoActionEnabled)
                return;

            string target = NormalizeTarget(Settings.Current.JumpIntoActionTarget);
            if (string.IsNullOrEmpty(target))
            {
                Logger.Warn("Jump Into Action is enabled, but no target is configured.");
                return;
            }

            try
            {
                if (IsSteamProtocolTarget(target))
                {
                    int waitSeconds = Settings.Current.Steam64Enabled ? 5 : 2;
                    Logger.Info($"Jump Into Action: waiting {waitSeconds}s before launching {target}...");
                    await Task.Delay(TimeSpan.FromSeconds(waitSeconds));

                    Process.Start(new ProcessStartInfo
                    {
                        FileName = target,
                        UseShellExecute = true
                    });
                    Logger.Success($"Jump Into Action launched: {target}");
                    return;
                }

                if (!File.Exists(target))
                {
                    Logger.Warn($"Jump Into Action file not found: {target}");
                    return;
                }

                var psi = new ProcessStartInfo
                {
                    FileName = target,
                    UseShellExecute = true
                };

                string ext = Path.GetExtension(target);
                if (!ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".url", StringComparison.OrdinalIgnoreCase))
                {
                    string dir = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(dir))
                        psi.WorkingDirectory = dir;
                }

                Process.Start(psi);
                Logger.Success($"Jump Into Action launched: {target}");
            }
            catch (Exception ex)
            {
                Logger.Error($"Jump Into Action failed: {ex.Message}");
            }
        }
    }
}
