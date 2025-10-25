# FileSentinel

FileSentinel is a .NET Framework 4.6 console application that monitors multiple folders and executes configured commands whenever new files are detected. It also processes any files that already exist when the service starts.

## Features

- Monitors multiple directories using `FileSystemWatcher`.
- Processes files that already exist on startup and enqueues new arrivals for a dedicated worker thread by default.
- Waits until files are fully written before executing associated commands, re-queueing files that are still changing.
- Externalised configuration through `appsettings.json`.
- Structured logging via Serilog to the console and a rolling log file.

## Configuration

Update `src/FileSentinel/appsettings.json` to match your environment:

```json
{
  "LogFilePath": "logs/filesentinel.log",
  "MaxConcurrentCommands": 1,
  "FileReadyRetryDelayMilliseconds": 1000,
  "MaxFileReadyAttempts": 60,
  "WatchTargets": [
    {
      "Directory": "C:/Input",
      "Filter": "*.*",
      "Command": "C:/Scripts/process.cmd",
      "Arguments": "\"{filePath}\"",
      "IncludeSubdirectories": false
    }
  ]
}
```

- `LogFilePath`: Location of the log file. The directory will be created if it does not exist.
- `MaxConcurrentCommands`: Maximum number of concurrent worker threads that execute commands (default `1`).
- `FileReadyRetryDelayMilliseconds`: Delay between checks when waiting for a file to be ready.
- `MaxFileReadyAttempts`: Maximum number of attempts to check file readiness (set to 0 to wait indefinitely).
- `WatchTargets`: Directories to monitor.
  - `Directory`: Folder to watch.
  - `Filter`: File mask (for example `*.txt`).
  - `Command`: Script or executable to invoke when a file is ready.
  - `Arguments`: Optional command arguments. Use `{filePath}` placeholder to inject the full file path.
  - `IncludeSubdirectories`: When `true`, subdirectories will also be monitored.

## Building

Open `FileSentinel.csproj` in Visual Studio 2015 or later with the .NET Framework 4.6 targeting pack installed, then build the solution.

## Running

```powershell
FileSentinel.exe [optional-path-to-appsettings.json]
```

Press `Ctrl+C` to stop the watcher service.
