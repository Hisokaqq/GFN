using System;
using System.IO;

namespace OpenGFN.Core
{
    internal static class Logger
    {
        private static readonly object SyncLock = new object();
        private static string _logFilePath;

        public static void Initialize(string baseDirectory)
        {
            string logDir = Path.Combine(baseDirectory, "Logs");
            Directory.CreateDirectory(logDir);
            _logFilePath = Path.Combine(logDir, "gfn-unchained.log");
        }

        public static string LogFilePath => _logFilePath;

        public static void WriteSessionHeader(string version)
        {
            if (string.IsNullOrEmpty(_logFilePath))
                return;

            string header = $"{Environment.NewLine}--- GFN Unchained v{version} session started at {DateTime.Now:yyyy-MM-dd HH:mm:ss} ---{Environment.NewLine}";
            lock (SyncLock)
            {
                try
                {
                    File.AppendAllText(_logFilePath, header);
                }
                catch
                {
                }
            }
        }

        public static void Info(string message) => Write("INFO", message, ConsoleColor.Gray);
        public static void Success(string message) => Write("OK", message, ConsoleColor.Green);
        public static void Warn(string message) => Write("WARN", message, ConsoleColor.Yellow);
        public static void Error(string message) => Write("ERR", message, ConsoleColor.Red);

        private static void Write(string level, string message, ConsoleColor color)
        {
            string line = $"[{DateTime.Now:HH:mm:ss}] [{level}] {message}";
            lock (SyncLock)
            {
                ConsoleColor prev = Console.ForegroundColor;
                Console.ForegroundColor = color;
                Console.WriteLine(line);
                Console.ForegroundColor = prev;

                if (!string.IsNullOrEmpty(_logFilePath))
                {
                    try
                    {
                        File.AppendAllText(_logFilePath, line + Environment.NewLine);
                    }
                    catch
                    {
                        // Ignore file write errors when log is locked.
                    }
                }
            }
        }
    }
}
