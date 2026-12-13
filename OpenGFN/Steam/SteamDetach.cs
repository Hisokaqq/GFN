using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using OpenGFN.Core;

namespace OpenGFN.Steam
{
    internal static class SteamDetach
    {
        /// <summary>
        /// Cleans Steam-injected variables and Steam PATH entries from a child ProcessStartInfo
        /// WITHOUT mutating OpenGFN's own process environment (preserving shader caches if Steam is restarted).
        /// </summary>
        public static void ApplyCleanEnvironment(ProcessStartInfo psi)
        {
            if (psi == null)
                throw new ArgumentNullException(nameof(psi));

            psi.UseShellExecute = false;

            StringDictionary env = psi.EnvironmentVariables;
            var toRemove = new List<string>();
            string pathKey = null;

            foreach (string key in env.Keys)
            {
                if (string.IsNullOrEmpty(key))
                    continue;

                if (key.Equals("PATH", StringComparison.OrdinalIgnoreCase))
                {
                    pathKey = key;
                    continue;
                }

                string value = env[key] ?? string.Empty;
                if (IsSteamVariable(key) || ValuePointsAtSteam(value))
                {
                    toRemove.Add(key);
                }
            }

            foreach (string key in toRemove)
            {
                env.Remove(key);
            }

            if (pathKey != null)
            {
                env[pathKey] = CleanPathValue(env[pathKey]);
            }
        }

        public static string CleanPathValue(string rawPath)
        {
            if (string.IsNullOrEmpty(rawPath))
                return string.Empty;

            string[] kept = rawPath
                .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(entry => !ValuePointsAtSteam(entry))
                .ToArray();

            return string.Join(";", kept);
        }

        public static bool IsSteamVariable(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;

            string upper = name.ToUpperInvariant();
            return upper.Contains("STEAM") ||
                   upper.Contains("VALVE") ||
                   upper.Equals("LD_PRELOAD", StringComparison.Ordinal) ||
                   upper.StartsWith("PRESSURE_VESSEL", StringComparison.Ordinal) ||
                   upper.StartsWith("FOSSILIZE_", StringComparison.Ordinal) ||
                   upper.StartsWith("MESA_", StringComparison.Ordinal) ||
                   upper.StartsWith("AMD_VK_", StringComparison.Ordinal) ||
                   upper.StartsWith("__GL_SHADER_", StringComparison.Ordinal) ||
                   upper.StartsWith("DXVK_STATE_CACHE", StringComparison.Ordinal) ||
                   upper.StartsWith("SDL_GAMECONTROLLER_", StringComparison.Ordinal) ||
                   upper.StartsWith("FPS_BROWSER_", StringComparison.Ordinal);
        }

        public static bool ValuePointsAtSteam(string value)
        {
            if (string.IsNullOrEmpty(value))
                return false;

            return value.IndexOf("\\steam", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   value.IndexOf("/steam", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   value.IndexOf("\\.steam", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   value.IndexOf("/.steam", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   value.IndexOf("\\valve", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   value.IndexOf("/valve", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Attempts to free loaded Steam Overlay renderer DLLs from the current process
        /// before launching desktop utilities.
        /// </summary>
        public static void DisarmOverlay()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            string[] overlayModules =
            {
                "GameOverlayRenderer64.dll",
                "GameOverlayRenderer.dll"
            };

            foreach (string moduleName in overlayModules)
            {
                try
                {
                    IntPtr handle = NativeMethods.GetModuleHandle(moduleName);
                    if (handle != IntPtr.Zero)
                    {
                        NativeMethods.FreeLibrary(handle);
                        Logger.Info($"Detached overlay module: {moduleName}");
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Could not detach {moduleName}: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Starts a child process with Steam environment variables and Steam PATH entries stripped.
        /// </summary>
        public static Process StartClean(ProcessStartInfo psi)
        {
            ApplyCleanEnvironment(psi);
            return Process.Start(psi);
        }
    }
}
