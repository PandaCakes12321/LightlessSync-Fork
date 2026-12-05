using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace LightlessSync.FileCache;

internal sealed class ExternalCompactionExecutor : ICompactionExecutor, IDisposable
{
    private static readonly TimeSpan _disposeConnectTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly Encoding _pipeEncoding = new UTF8Encoding(false);
    private static readonly TimeSpan _workerConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _workerExitTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _workerResponseTimeout = TimeSpan.FromSeconds(30);

    private readonly ILogger<ExternalCompactionExecutor> _logger;
    private readonly ICompactorContext _context;
    private Worker? _worker;
    private int _disposeState;
    private int _unavailableState;
    private readonly Lock _sync = new();

    private sealed record Worker(Process Process, string PipeName);

    public ExternalCompactionExecutor(ILogger<ExternalCompactionExecutor> logger, ICompactorContext context)
    {
        _logger = logger;
        _context = context;
    }

    public async ValueTask<FileCompactionResult> CompactAsync(string filePath, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new FileCompactionResult(FileCompactionStatus.Missing);

        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposeState) != 0 || Volatile.Read(ref _unavailableState) != 0)
            return FileCompactionResult.Unavailable;

        Worker? worker = null;
        try
        {
            if (!EnsureWorkerRunning(token, out worker))
                return FileCompactionResult.Unavailable;

            var request = new CompactionWorkerRequest
            {
                Command = CompactionWorkerCommand.Compact,
                Path = filePath
            };

            CompactionWorkerResponse? response = await SendRequestAsync(worker, request, token).ConfigureAwait(false);
            if (response is null)
            {
                DisableWorker(worker.Process, filePath);
                return FileCompactionResult.Unavailable;
            }

            if (response.Success)
                return response.Result;

            _logger.LogWarning("Compactor worker rejected {file}: {error}", filePath, response.Error ?? "unknown error");
            return FileCompactionResult.Unavailable;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (worker is not null)
                StopWorker(worker.Process);
            throw;
        }
        catch (Exception ex)
        {
            DisableWorker(worker?.Process, filePath, ex);
            return FileCompactionResult.Unavailable;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;

        lock (_sync)
        {
            if (_worker is not { } worker)
                return;

            _logger.LogTrace("Disposing ExternalCompactionExecutor");

            try
            {
                TrySendShutdownRequest(worker.PipeName);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "External compactor shutdown request failed during dispose.");
            }

            try
            {
                StopWorker(worker.Process);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "External compactor could not be terminated cleanly during dispose.");
            }
        }
    }

    private bool EnsureWorkerRunning(CancellationToken token, [NotNullWhen(true)] out Worker? worker)
    {
        worker = null;
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposeState) != 0 || Volatile.Read(ref _unavailableState) != 0)
            return false;

        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposeState) != 0 || Volatile.Read(ref _unavailableState) != 0)
                return false;

            if (_worker is { Process.HasExited: false })
            {
                worker = _worker;
                return true;
            }

            _worker?.Process.Dispose();
            _worker = null;

            string workerPath = ResolveWorkerPath();
            if (!File.Exists(workerPath))
            {
                Volatile.Write(ref _unavailableState, 1);
                _logger.LogWarning("Compactor worker was not found at {path}; new files will remain uncompressed", workerPath);
                return false;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = workerPath,
                WorkingDirectory = Path.GetDirectoryName(workerPath)!,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            ConfigureRuntimeEnvironment(startInfo);
            string pipeName = $"LightlessCompactor-v2-{Environment.ProcessId}-{Guid.NewGuid():N}";
            startInfo.ArgumentList.Add("--pipe");
            startInfo.ArgumentList.Add(pipeName);
            startInfo.ArgumentList.Add("--parent");
            startInfo.ArgumentList.Add(Environment.ProcessId.ToString());
            if (_context.IsWine)
                startInfo.ArgumentList.Add("--wine");

            var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                process.Dispose();
                Volatile.Write(ref _unavailableState, 1);
                _logger.LogWarning("Compactor worker could not be started; new files will remain uncompressed");
                return false;
            }

            _ = DrainAsync(process.StandardOutput, "stdout");
            _ = DrainAsync(process.StandardError, "stderr");

            worker = new Worker(process, pipeName);
            _worker = worker;
            _logger.LogDebug("Started compactor worker from {path}", workerPath);
            return true;
        }
    }

    private async Task<CompactionWorkerResponse?> SendRequestAsync(
        Worker worker,
        CompactionWorkerRequest request,
        CancellationToken token)
    {
        using var pipe = new NamedPipeClientStream(".", worker.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        try
        {
            await pipe.ConnectAsync((int)_workerConnectTimeout.TotalMilliseconds, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Compactor pipe connection failed.");
            return null;
        }

        using var writer = new StreamWriter(pipe, _pipeEncoding, leaveOpen: true);
        string payload = JsonSerializer.Serialize(request);
        await writer.WriteLineAsync(payload.AsMemory(), token).ConfigureAwait(false);
        await writer.FlushAsync(token).ConfigureAwait(false);

        using var reader = new StreamReader(pipe, _pipeEncoding, bufferSize: 128, leaveOpen: true);
        using var responseTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        responseTimeout.CancelAfter(_workerResponseTimeout);

        string? line;
        try
        {
            line = await reader.ReadLineAsync(responseTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            _logger.LogWarning("Compactor pipe timed out waiting for response.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(line))
            return null;

        try
        {
            return JsonSerializer.Deserialize<CompactionWorkerResponse>(line);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to parse compactor response.");
            return null;
        }
    }

    private static void TrySendShutdownRequest(string pipeName)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.Asynchronous);

        try
        {
            pipe.Connect((int)_disposeConnectTimeout.TotalMilliseconds);
        }
        catch
        {
            return;
        }

        using var writer = new StreamWriter(pipe, _pipeEncoding, leaveOpen: true);
        writer.WriteLine(JsonSerializer.Serialize(new CompactionWorkerRequest
        {
            Command = CompactionWorkerCommand.Shutdown
        }));
        writer.Flush();
    }

    private string ResolveWorkerPath()
    {
        string exeName = OperatingSystem.IsWindows() || _context.IsWine
            ? "LightlessCompactorWorker.exe"
            : "LightlessCompactorWorker";
        return Path.Combine(_context.InstallationDirectory, "CompactorWorker", exeName);
    }

    private static void ConfigureRuntimeEnvironment(ProcessStartInfo startInfo)
    {
        var runtimeDirectory = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        string? dotnetRoot = runtimeDirectory.Parent?.Parent?.Parent?.FullName;
        if (string.IsNullOrWhiteSpace(dotnetRoot)
            || !Directory.Exists(Path.Combine(dotnetRoot, "host", "fxr")))
        {
            return;
        }

        startInfo.Environment["DOTNET_ROOT"] = dotnetRoot;
        startInfo.Environment["DOTNET_ROOT_X64"] = dotnetRoot;
        startInfo.Environment["DOTNET_ROLL_FORWARD_TO_PRERELEASE"] = "1";
    }

    private void DisableWorker(Process? workerProcess, string filePath, Exception? exception = null)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_worker?.Process, workerProcess)
                || Interlocked.Exchange(ref _unavailableState, 1) != 0)
            {
                return;
            }

            if (workerProcess is not null)
                StopWorker(workerProcess);
        }

        if (exception is null)
        {
            _logger.LogWarning(
                "Compactor worker did not become available for {file}; file compaction is disabled until Lightless restarts",
                filePath);
        }
        else
        {
            _logger.LogWarning(
                exception,
                "External compactor failed for {file}; file compaction is disabled until Lightless restarts",
                filePath);
        }
    }

    private void StopWorker(Process workerProcess)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_worker?.Process, workerProcess))
                return;

            _worker = null;
            try
            {
                TerminateWorker(workerProcess);
            }
            finally
            {
                workerProcess.Dispose();
            }
        }
    }

    private async Task DrainAsync(StreamReader reader, string label)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                if (_logger.IsEnabled(LogLevel.Trace))
                    _logger.LogTrace("Compactor {label}: {line}", label, line);
            }
        }
        catch
        {
            // ignore
        }
    }

    private static void TerminateWorker(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        if (!process.WaitForExit((int)_workerExitTimeout.TotalMilliseconds))
            throw new TimeoutException("The compactor worker did not terminate");
    }

}
