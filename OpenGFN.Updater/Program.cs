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
        private const string ReleaseUrl =
            "https://github.com/Hisokaqq/GFN/releases/latest/download/GFNUnchained.exe";

        static async Task Main(string[] args)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls13;

            string baseDir = Directory.Exists(@"I:\")
                ? @"I:\Apps\GFNUnchained"
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GFNUnchained");

            Directory.CreateDirectory(baseDir);
            string targetExe = Path.Combine(baseDir, "GFNUnchained.exe");
            string tempExe = targetExe + ".tmp";

            Console.WriteLine("GFN Unchained Updater - Checking for latest release...");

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
                Console.WriteLine("Updated GFNUnchained.exe.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Update check failed ({ex.Message}).");
                if (!File.Exists(targetExe))
                {
                    Console.WriteLine("No cached GFNUnchained.exe found. Press any key to exit.");
                    Console.ReadKey(true);
                    return;
                }
                Console.WriteLine("Launching cached GFNUnchained.exe...");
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
