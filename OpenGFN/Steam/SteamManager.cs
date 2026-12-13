using System;
using System.IO;
using Microsoft.Win32;
using OpenGFN.Core;

namespace OpenGFN.Steam
{
    internal static class SteamManager
    {
        public static string GetSteamExePath()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    string exe = key?.GetValue("SteamExe") as string;
                    if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
                        return exe;
                }
            }
            catch
            {
                // Ignore registry read failure.
            }

            string defaultPath = @"C:\Program Files (x86)\Steam\steam.exe";
            return File.Exists(defaultPath) ? defaultPath : null;
        }

        /// <summary>
        /// Applies user-level Steam Input preference for the next Steam/session launch.
        /// </summary>
        public static void ApplySteamInputPreference(bool enabled)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Valve\Steam"))
                {
                    key?.SetValue("EnableSteamInput", enabled ? 1 : 0, RegistryValueKind.DWord);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to update Steam Input registry preference: {ex.Message}");
            }
        }
    }
}
