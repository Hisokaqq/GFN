using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using OpenGFN.Core;
using OpenGFN.Steam;

namespace OpenGFN.Recovery
{
    internal static class RecoveryMode
    {
        public static Task ShowAsync(string baseDirectory)
        {
            while (true)
            {
                Console.WriteLine();
                Console.WriteLine("=== GFN Unchained Recovery Console ===");
                Console.WriteLine("1. Reset settings.json");
                Console.WriteLine("2. Clear registry backups");
                Console.WriteLine("3. Clear desktop shortcut backups");
                Console.WriteLine("4. Launch cmd.exe");
                Console.WriteLine("5. Launch PowerShell (pwsh / powershell.exe)");
                Console.WriteLine("6. Continue normal startup");
                Console.WriteLine("0. Exit");
                Console.Write("Select option: ");

                string choice = Console.ReadLine()?.Trim();
                switch (choice)
                {
                    case "1":
                        DeleteFileIfExists(Path.Combine(baseDirectory, "settings.json"));
                        Logger.Success("settings.json deleted.");
                        break;
                    case "2":
                        DeleteDirIfExists(Path.Combine(baseDirectory, "RegistryBackups"));
                        Logger.Success("RegistryBackups cleared.");
                        break;
                    case "3":
                        DeleteDirIfExists(Path.Combine(baseDirectory, "DesktopShortcuts"));
                        Logger.Success("DesktopShortcuts cleared.");
                        break;
                    case "4":
                        SteamDetach.StartClean(new ProcessStartInfo { FileName = "cmd.exe" });
                        break;
                    case "5":
                        SteamDetach.StartClean(new ProcessStartInfo { FileName = "powershell.exe" });
                        break;
                    case "6":
                        return Task.CompletedTask;
                    case "0":
                        Environment.Exit(0);
                        break;
                    default:
                        Console.WriteLine("Invalid choice.");
                        break;
                }
            }
        }

        private static void DeleteFileIfExists(string path)
        {
            if (File.Exists(path))
                File.Delete(path);
        }

        private static void DeleteDirIfExists(string path)
        {
            if (Directory.Exists(path))
                Directory.Delete(path, true);
        }
    }
}
