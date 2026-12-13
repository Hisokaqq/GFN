using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using OpenGFN.Core;
using OpenGFN.Steam;

namespace OpenGFN.Persistence
{
    /// <summary>
    /// Provides persistent Antigravity / Gemini support on GeForce NOW:
    /// 1. Redirects %USERPROFILE%\.gemini -> I:\Apps\GFNUnchained\Gemini via NTFS directory junction (mklink /J)
    ///    so conversations, brain artifacts, and CLI settings persist across VMs.
    /// 2. Injects optional GEMINI_API_KEY (saved in settings.json on I:\) into the current process and
    ///    user HKCU\Environment on boot and whenever updated in SettingsForm.
    /// </summary>
    internal static class GeminiPersistenceManager
    {
        public const string GeminiApiKeyEnvVar = "GEMINI_API_KEY";

        public static string GetPersistedGeminiDir(string baseDirectory)
        {
            return Path.Combine(baseDirectory, "Gemini");
        }

        public static string GetGeminiLinkPath(string userProfileOverride = null)
        {
            string profile = !string.IsNullOrWhiteSpace(userProfileOverride)
                ? userProfileOverride
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            if (string.IsNullOrWhiteSpace(profile))
                profile = Environment.GetEnvironmentVariable("USERPROFILE");

            if (string.IsNullOrWhiteSpace(profile))
                return null;

            return Path.Combine(profile, ".gemini");
        }

        public static bool IsGeminiJunctionActive(string userProfileOverride = null)
        {
            string linkPath = GetGeminiLinkPath(userProfileOverride);
            if (string.IsNullOrWhiteSpace(linkPath) || !Directory.Exists(linkPath))
                return false;

            try
            {
                FileAttributes attrs = File.GetAttributes(linkPath);
                return (attrs & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                return false;
            }
        }

        public static string FindAntigravityCliExe(string baseDirectory)
        {
            if (!string.IsNullOrWhiteSpace(baseDirectory))
            {
                string portableDirect = Path.Combine(baseDirectory, "PortableApps", "agy.exe");
                if (File.Exists(portableDirect))
                    return portableDirect;

                string portableSub = Path.Combine(baseDirectory, "PortableApps", "Antigravity CLI", "agy.exe");
                if (File.Exists(portableSub))
                    return portableSub;
            }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                string defaultBin = Path.Combine(localAppData, "agy", "bin", "agy.exe");
                if (File.Exists(defaultBin))
                    return defaultBin;
            }

            return null;
        }

        /// <summary>
        /// Creates I:\Apps\GFNUnchained\Gemini, preserves any existing non-junction %USERPROFILE%\.gemini
        /// contents into it, and links %USERPROFILE%\.gemini -> persistedDir via mklink /J.
        /// </summary>
        public static bool SetupGeminiJunction(string baseDirectory, string userProfileOverride = null)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
                return false;

            string persistedDir = GetPersistedGeminiDir(baseDirectory);
            Directory.CreateDirectory(persistedDir);

            string linkPath = GetGeminiLinkPath(userProfileOverride);
            if (string.IsNullOrWhiteSpace(linkPath))
            {
                Logger.Warn("Could not resolve %USERPROFILE% for .gemini junction.");
                return false;
            }

            try
            {
                GameSavesManager.PersistExistingContentsIfNotJunction(linkPath, persistedDir);

                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    return true;

                string parent = Path.GetDirectoryName(linkPath);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                if (Directory.Exists(linkPath))
                {
                    FileAttributes attrs = File.GetAttributes(linkPath);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        Logger.Info($"Gemini persistence junction already active: {linkPath} -> {persistedDir}");
                        return true;
                    }

                    RunHiddenCmd($"/c rmdir /s /q \"{linkPath}\"");
                }

                RunHiddenCmd($"/c mklink /J \"{linkPath}\" \"{persistedDir}\"");

                if (IsGeminiJunctionActive(userProfileOverride))
                {
                    Logger.Success($"Gemini persistence junction active: {linkPath} -> {persistedDir}");
                    return true;
                }

                Logger.Warn($"Gemini junction verification failed for '{linkPath}' -> '{persistedDir}'.");
                return false;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not link Gemini directory '{linkPath}': {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Sets or clears GEMINI_API_KEY in both the current process environment and Windows HKCU\Environment,
        /// broadcasting WM_SETTINGCHANGE so newly opened shells and apps see it immediately.
        /// </summary>
        public static void ApplyGeminiApiKey(string apiKey)
        {
            string trimmed = (apiKey ?? string.Empty).Trim();
            bool hasKey = trimmed.Length > 0;

            Environment.SetEnvironmentVariable(GeminiApiKeyEnvVar, hasKey ? trimmed : null);

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            try
            {
                using (RegistryKey envKey = Registry.CurrentUser.CreateSubKey("Environment"))
                {
                    if (envKey != null)
                    {
                        if (hasKey)
                        {
                            envKey.SetValue(GeminiApiKeyEnvVar, trimmed, RegistryValueKind.String);
                        }
                        else if (envKey.GetValue(GeminiApiKeyEnvVar) != null)
                        {
                            envKey.DeleteValue(GeminiApiKeyEnvVar, throwOnMissingValue: false);
                        }

                        envKey.Flush();
                    }
                }

                NativeMethods.BroadcastEnvironmentChange();

                if (hasKey)
                    Logger.Info("Injected GEMINI_API_KEY into HKCU\\Environment.");
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not update HKCU\\Environment\\{GeminiApiKeyEnvVar}: {ex.Message}");
            }
        }

        private static void RunHiddenCmd(string args)
        {
            using (Process p = SteamDetach.StartClean(new ProcessStartInfo("cmd.exe", args)
            {
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            }))
            {
                p?.WaitForExit(5000);
            }
        }
    }
}
