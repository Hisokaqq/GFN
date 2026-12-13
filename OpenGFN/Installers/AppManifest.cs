using System.Collections.Generic;
using System.Runtime.Serialization;

namespace OpenGFN.Installers
{
    [DataContract]
    internal sealed class AppEntry
    {
        [DataMember(Name = "name")]
        public string Name { get; set; }

        [DataMember(Name = "fileExtension")]
        public string FileExtension { get; set; }

        [DataMember(Name = "exeName")]
        public string ExeName { get; set; }

        [DataMember(Name = "run")]
        public string Run { get; set; }

        [DataMember(Name = "url")]
        public string Url { get; set; }

        [DataMember(Name = "version")]
        public string Version { get; set; }
    }

    [DataContract]
    internal sealed class SilentAppEntry
    {
        [DataMember(Name = "name")]
        public string Name { get; set; }

        [DataMember(Name = "fileExtension")]
        public string FileExtension { get; set; }

        [DataMember(Name = "fileName")]
        public string FileName { get; set; }

        [DataMember(Name = "archive")]
        public string Archive { get; set; }

        [DataMember(Name = "run")]
        public string Run { get; set; }

        [DataMember(Name = "url")]
        public string Url { get; set; }

        [DataMember(Name = "version")]
        public string Version { get; set; }
    }

    [DataContract]
    internal sealed class DesktopShellEntry
    {
        [DataMember(Name = "name")]
        public string Name { get; set; }

        [DataMember(Name = "exeName")]
        public string ExeName { get; set; }

        [DataMember(Name = "run")]
        public string Run { get; set; }

        [DataMember(Name = "url")]
        public string Url { get; set; }
    }

    [DataContract]
    internal sealed class GameSavesConfig
    {
        [DataMember(Name = "paths")]
        public List<string> Paths { get; set; } = new List<string>();
    }

    [DataContract]
    internal sealed class RegistryEntry
    {
        [DataMember(Name = "key")]
        public string Key { get; set; }

        [DataMember(Name = "file")]
        public string File { get; set; }
    }

    [DataContract]
    internal sealed class RegistryBackupConfig
    {
        [DataMember(Name = "backupIntervalSeconds")]
        public int BackupIntervalSeconds { get; set; } = 5;

        [DataMember(Name = "registryKeys")]
        public List<RegistryEntry> RegistryKeys { get; set; } = new List<RegistryEntry>();
    }
}
