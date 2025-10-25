using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using FileSentinel.Configuration;
using Serilog;

namespace FileSentinel.Infrastructure
{
    public class FileProcessingService : IDisposable
    {
        private readonly AppConfiguration _configuration;
        private readonly ILogger _logger;
        private readonly ConcurrentDictionary<string, byte> _scheduledFiles = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentQueue<FileTask> _queue = new ConcurrentQueue<FileTask>();
        private readonly CancellationTokenSource _cancellationTokenSource = new CancellationTokenSource();
        private readonly AutoResetEvent _queueSignal = new AutoResetEvent(false);
        private readonly List<FileSystemWatcher> _watchers = new List<FileSystemWatcher>();
        private readonly List<Thread> _workers = new List<Thread>();
        private readonly object _startLock = new object();
        private bool _started;
        private bool _disposed;
        private WaitHandle[] _waitHandles;

        public FileProcessingService(AppConfiguration configuration, ILogger logger)
        {
            _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public void Start()
        {
            lock (_startLock)
            {
                if (_started)
                {
                    return;
                }

                _logger.Information("Starting file processing service.");

                foreach (var target in _configuration.WatchTargets)
                {
                    RegisterExistingFiles(target);
                    StartWatcher(target);
                }

                _waitHandles = new WaitHandle[] { _cancellationTokenSource.Token.WaitHandle, _queueSignal };

                var workerCount = Math.Max(1, _configuration.MaxConcurrentCommands);
                for (var i = 0; i < workerCount; i++)
                {
                    var thread = new Thread(WorkerLoop)
                    {
                        IsBackground = true,
                        Name = $"FileSentinel-Worker-{i + 1}"
                    };

                    _workers.Add(thread);
                    thread.Start();
                }

                _started = true;
            }
        }

        private void RegisterExistingFiles(WatchTarget target)
        {
            var directory = new DirectoryInfo(target.Directory);
            var files = directory.GetFiles(target.Filter ?? "*.*", target.IncludeSubdirectories ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
                .OrderBy(f => f.CreationTimeUtc);

            foreach (var file in files)
            {
                QueueFile(target, file.FullName);
            }
        }

        private void StartWatcher(WatchTarget target)
        {
            var watcher = new FileSystemWatcher(target.Directory, target.Filter ?? "*.*")
            {
                IncludeSubdirectories = target.IncludeSubdirectories,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size,
                EnableRaisingEvents = true
            };

            watcher.Created += (s, e) => QueueFile(target, e.FullPath);
            watcher.Changed += (s, e) => QueueFile(target, e.FullPath);
            watcher.Renamed += (s, e) => QueueFile(target, e.FullPath);
            watcher.Error += (s, e) => _logger.Error(e.GetException(), "File system watcher error for {Directory}", target.Directory);

            _watchers.Add(watcher);
            _logger.Information("Watcher started for directory '{Directory}' with filter '{Filter}'.", target.Directory, target.Filter ?? "*.*");
        }

        private void QueueFile(WatchTarget target, string path)
        {
            if (_disposed || string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            var fullPath = Path.GetFullPath(path);

            if (!_scheduledFiles.TryAdd(fullPath, 0))
            {
                return;
            }

            _logger.Information("Queued file '{FilePath}' for readiness checks.", fullPath);
            EnqueueTask(new FileTask(target, fullPath));
        }

        private void EnqueueTask(FileTask task)
        {
            _queue.Enqueue(task);
            _queueSignal.Set();
        }

        private void WorkerLoop()
        {
            try
            {
                while (!_cancellationTokenSource.IsCancellationRequested)
                {
                    if (!TryGetNextTask(out var task))
                    {
                        if (_cancellationTokenSource.IsCancellationRequested)
                        {
                            break;
                        }

                        continue;
                    }

                    if (!WaitForScheduledTime(task))
                    {
                        continue;
                    }

                    var result = TryProcessFile(task);
                    switch (result)
                    {
                        case ProcessingResult.Completed:
                            _scheduledFiles.TryRemove(task.Path, out _);
                            break;
                        case ProcessingResult.Retry:
                            task.NotBeforeUtc = DateTime.UtcNow.AddMilliseconds(_configuration.FileReadyRetryDelayMilliseconds);
                            EnqueueTask(task);
                            break;
                        case ProcessingResult.Failed:
                            _scheduledFiles.TryRemove(task.Path, out _);
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Worker loop terminated unexpectedly.");
            }
        }

        private bool TryGetNextTask(out FileTask task)
        {
            task = null;

            while (!_cancellationTokenSource.IsCancellationRequested)
            {
                if (_queue.TryDequeue(out task))
                {
                    return true;
                }

                var signaled = WaitHandle.WaitAny(_waitHandles);
                if (signaled == 0)
                {
                    return false;
                }
            }

            return false;
        }

        private bool WaitForScheduledTime(FileTask task)
        {
            while (!_cancellationTokenSource.IsCancellationRequested)
            {
                var now = DateTime.UtcNow;
                if (task.NotBeforeUtc <= now)
                {
                    return true;
                }

                var wait = task.NotBeforeUtc - now;
                if (wait <= TimeSpan.Zero)
                {
                    return true;
                }

                if (_queue.IsEmpty)
                {
                    var signaled = WaitHandle.WaitAny(_waitHandles, wait);
                    if (signaled == 0)
                    {
                        return false;
                    }

                    if (signaled == 1)
                    {
                        EnqueueTask(task);
                        return false;
                    }
                }
                else
                {
                    EnqueueTask(task);
                    return false;
                }
            }

            return false;
        }

        private ProcessingResult TryProcessFile(FileTask task)
        {
            task.AttemptCount++;

            if (!File.Exists(task.Path))
            {
                _logger.Warning("File '{FilePath}' no longer exists. Skipping.", task.Path);
                return ProcessingResult.Failed;
            }

            long currentSize;
            try
            {
                currentSize = new FileInfo(task.Path).Length;
            }
            catch (IOException ex)
            {
                _logger.Information(ex, "Unable to read file info for '{FilePath}'. Will retry.", task.Path);
                return EvaluateRetry(task);
            }
            catch (UnauthorizedAccessException ex)
            {
                _logger.Information(ex, "Access denied while reading '{FilePath}'. Will retry.", task.Path);
                return EvaluateRetry(task);
            }

            var hasStableSize = task.LastObservedSize.HasValue && task.LastObservedSize.Value == currentSize;

            if (hasStableSize && TryOpenExclusive(task.Path))
            {
                ExecuteCommand(task);
                return ProcessingResult.Completed;
            }

            if (!hasStableSize)
            {
                if (task.LastObservedSize.HasValue)
                {
                    _logger.Information("File '{FilePath}' size changed from {PreviousSize} to {CurrentSize}. Waiting for stability.", task.Path, task.LastObservedSize.Value, currentSize);
                }
                else
                {
                    _logger.Information("File '{FilePath}' detected with size {CurrentSize}. Waiting for stability.", task.Path, currentSize);
                }
            }
            else
            {
                if (!File.Exists(task.Path))
                {
                    _logger.Warning("File '{FilePath}' disappeared before processing could begin.", task.Path);
                    return ProcessingResult.Failed;
                }

                _logger.Information("File '{FilePath}' is not yet accessible. It will be requeued.", task.Path);
            }

            task.LastObservedSize = currentSize;
            return EvaluateRetry(task);
        }

        private ProcessingResult EvaluateRetry(FileTask task)
        {
            if (_configuration.MaxFileReadyAttempts > 0 && task.AttemptCount >= _configuration.MaxFileReadyAttempts)
            {
                _logger.Error("File '{FilePath}' did not become ready after {Attempts} attempts.", task.Path, task.AttemptCount);
                return ProcessingResult.Failed;
            }

            return ProcessingResult.Retry;
        }

        private static bool TryOpenExclusive(string path)
        {
            try
            {
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    return true;
                }
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        private void ExecuteCommand(FileTask fileTask)
        {
            var arguments = fileTask.Target.Arguments ?? string.Empty;
            arguments = arguments.Replace("{filePath}", fileTask.Path);

            var startInfo = new ProcessStartInfo
            {
                FileName = fileTask.Target.Command,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(fileTask.Path) ?? fileTask.Target.Directory
            };

            _logger.Information("Executing command '{Command}' with arguments '{Arguments}' for file '{FilePath}'.", startInfo.FileName, startInfo.Arguments, fileTask.Path);

            using (var process = new Process { StartInfo = startInfo })
            {
                process.OutputDataReceived += (s, e) =>
                {
                    if (e.Data != null)
                    {
                        _logger.Information("[STDOUT] {Output}", e.Data);
                    }
                };

                process.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data != null)
                    {
                        _logger.Error("[STDERR] {ErrorOutput}", e.Data);
                    }
                };

                try
                {
                    if (!process.Start())
                    {
                        _logger.Error("Failed to start process for file '{FilePath}'.", fileTask.Path);
                        return;
                    }

                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    process.WaitForExit();

                    _logger.Information("Command completed for file '{FilePath}' with exit code {ExitCode}.", fileTask.Path, process.ExitCode);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "Error executing command for file '{FilePath}'.", fileTask.Path);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            foreach (var watcher in _watchers)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }

            _cancellationTokenSource.Cancel();
            _queueSignal.Set();

            foreach (var worker in _workers)
            {
                if (worker == Thread.CurrentThread)
                {
                    continue;
                }

                worker.Join(TimeSpan.FromSeconds(5));
            }

            _queueSignal.Dispose();
            _cancellationTokenSource.Dispose();
        }

        private enum ProcessingResult
        {
            Completed,
            Retry,
            Failed
        }

        private class FileTask
        {
            public FileTask(WatchTarget target, string path)
            {
                Target = target;
                Path = path;
                NotBeforeUtc = DateTime.UtcNow;
            }

            public WatchTarget Target { get; }
            public string Path { get; }
            public long? LastObservedSize { get; set; }
            public int AttemptCount { get; set; }
            public DateTime NotBeforeUtc { get; set; }
        }
    }
}
