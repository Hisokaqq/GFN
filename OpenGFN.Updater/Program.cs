using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace OpenGFN.Updater
{
    internal static class Program
    {
        // GitHub Releases latest OpenGFN.exe asset URL for Hisokaqq/GFN.
        private const string ReleaseUrl =
            "https://github.com/Hisokaqq/GFN/releases/latest/download/OpenGFN.exe";

        static async Task Main(string[] args)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls13;

            string baseDir = Directory.Exists(@"I:\")
                ? @"I:\Apps\OpenGFN"
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenGFN");

            Directory.CreateDirectory(baseDir);
            string targetExe = Path.Combine(baseDir, "OpenGFN.exe");
            string tempExe = targetExe + ".tmp";

            Console.WriteLine("OpenGFN Updater - Checking for latest release...");

            try
            {
                using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) })
                {
                    http.DefaultRequestHeaders.CacheControl =
                        new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true, NoStore = true };
                    using (HttpResponseMessage resp = await http.GetAsync(ReleaseUrl, HttpCompletionOption.ResponseHeadersRead))
                    {
                        resp.EnsureSuccessStatusCode();
                        using (Stream input = await resp.Content.ReadAsStreamAsync())
                        using (FileStream output = File.Create(tempExe))
                        {
                            await input.CopyToAsync(output);
                        }
                    }
                }

                if (File.Exists(targetExe))
                    File.Delete(targetExe);
                File.Move(tempExe, targetExe);
                Console.WriteLine("Updated OpenGFN.exe.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Update check failed ({ex.Message}).");
                if (!File.Exists(targetExe))
                {
                    Console.WriteLine("No cached OpenGFN.exe found. Press any key to exit.");
                    Console.ReadKey(true);
                    return;
                }
                Console.WriteLine("Launching cached OpenGFN.exe...");
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = targetExe,
                Arguments = ArgQuoter.JoinArguments(args),
                WorkingDirectory = baseDir,
                UseShellExecute = false
            });
        }
    }
}
