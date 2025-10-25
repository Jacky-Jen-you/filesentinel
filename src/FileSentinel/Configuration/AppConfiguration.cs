using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace FileSentinel.Configuration
{
    [DataContract]
    public class AppConfiguration
    {
        [DataMember]
        public string LogFilePath { get; set; }

        [DataMember]
        public int MaxConcurrentCommands { get; set; }

        [DataMember]
        public int FileReadyRetryDelayMilliseconds { get; set; }

        [DataMember]
        public int MaxFileReadyAttempts { get; set; }

        [DataMember]
        public List<WatchTarget> WatchTargets { get; set; }

        public static AppConfiguration Load(string path)
        {
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("Configuration file not found", path);
            }

            using (var stream = File.OpenRead(path))
            {
                var serializer = new DataContractJsonSerializer(typeof(AppConfiguration));
                var configuration = serializer.ReadObject(stream) as AppConfiguration;
                if (configuration == null)
                {
                    throw new SerializationException("Unable to deserialize configuration file.");
                }

                configuration.Validate();
                return configuration;
            }
        }

        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(LogFilePath))
            {
                throw new InvalidOperationException("LogFilePath must be provided.");
            }

            if (MaxConcurrentCommands <= 0)
            {
                throw new InvalidOperationException("MaxConcurrentCommands must be greater than zero.");
            }

            if (FileReadyRetryDelayMilliseconds <= 0)
            {
                throw new InvalidOperationException("FileReadyRetryDelayMilliseconds must be greater than zero.");
            }

            if (MaxFileReadyAttempts < 0)
            {
                throw new InvalidOperationException("MaxFileReadyAttempts cannot be negative.");
            }

            if (WatchTargets == null || WatchTargets.Count == 0)
            {
                throw new InvalidOperationException("At least one watch target must be configured.");
            }

            foreach (var target in WatchTargets)
            {
                target.Validate();
            }
        }
    }
}
