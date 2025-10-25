using System;
using System.IO;
using System.Threading;
using FileSentinel.Configuration;
using FileSentinel.Infrastructure;
using Serilog;
using Serilog.Events;

namespace FileSentinel
{
    internal static class Program
    {
        private static void Main(string[] args)
        {
            var configPath = ResolveConfigurationPath(args);

            try
            {
                var configuration = AppConfiguration.Load(configPath);
                ConfigureLogging(configuration);

                using (var service = new FileProcessingService(configuration, Log.Logger))
                {
                    Log.Information("FileSentinel started. Press Ctrl+C to exit.");

                    var shutdownEvent = new ManualResetEventSlim(false);
                    Console.CancelKeyPress += (sender, eventArgs) =>
                    {
                        Log.Information("Shutdown requested. Stopping service...");
                        shutdownEvent.Set();
                        eventArgs.Cancel = true;
                    };

                    service.Start();
                    shutdownEvent.Wait();
                }

                Log.Information("FileSentinel stopped.");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Fatal error: " + ex);
            }
            finally
            {
                Log.CloseAndFlush();
            }
        }

        private static string ResolveConfigurationPath(string[] args)
        {
            if (args != null && args.Length > 0)
            {
                return Path.GetFullPath(args[0]);
            }

            var baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            return Path.Combine(baseDirectory, "appsettings.json");
        }

        private static void ConfigureLogging(AppConfiguration configuration)
        {
            var logFilePath = Path.GetFullPath(configuration.LogFilePath);
            var directory = Path.GetDirectoryName(logFilePath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Is(LogEventLevel.Information)
                .WriteTo.Console()
                .WriteTo.File(
                    logFilePath,
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 7,
                    shared: true,
                    restrictedToMinimumLevel: LogEventLevel.Information)
                .CreateLogger();
        }
    }
}
