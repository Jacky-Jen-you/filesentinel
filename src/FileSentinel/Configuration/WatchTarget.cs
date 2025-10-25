using System;
using System.IO;
using System.Runtime.Serialization;

namespace FileSentinel.Configuration
{
    [DataContract]
    public class WatchTarget
    {
        [DataMember]
        public string Directory { get; set; }

        [DataMember]
        public string Filter { get; set; }

        [DataMember]
        public string Command { get; set; }

        [DataMember]
        public string Arguments { get; set; }

        [DataMember]
        public bool IncludeSubdirectories { get; set; }

        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(Directory))
            {
                throw new InvalidOperationException("Watch target directory must be provided.");
            }

            if (!System.IO.Directory.Exists(Directory))
            {
                throw new DirectoryNotFoundException("Configured directory does not exist: " + Directory);
            }

            if (string.IsNullOrWhiteSpace(Command))
            {
                throw new InvalidOperationException("Command must be provided for watch target: " + Directory);
            }

            if (string.IsNullOrWhiteSpace(Filter))
            {
                Filter = "*.*";
            }
        }
    }
}
