using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace LightlessSync.Platform
{
    /// <summary> runs foreground Unix commands, commands must not daemonize or leave their process group </summary>
    public interface IUnixCommandRunner
    {
        /// <summary>
        /// runs an executable with literal arguments; workingDirectory is a process path
        /// cancellation and timeout throw after bounded shutdown; UnixCommandTerminationException means shutdown was not confirmed
        /// </summary>
        /// <param name="executable"> absolute Unix executable or a name found in the standard Unix search path </param>
        /// <param name="arguments"> literal arguments, without shell quoting </param>
        /// <param name="workingDirectory"> absolute process directory, or null for the Unix root </param>
        /// <param name="timeout"> execution limit after launch; null uses 60 seconds, InfiniteTimeSpan disables the execution limit </param>
        /// <param name="token"> requests shutdown of the command's Unix process group </param>
        /// <returns> captured output and the Unix exit status, including nonzero command failures </returns>
        UnixCommandResult Run(string executable, IReadOnlyList<string> arguments, string? workingDirectory = null,
            TimeSpan? timeout = null, CancellationToken token = default);
    }

    public sealed class UnixCommandTerminationException(string handoffDirectory)
        : IOException($"Unix command termination was not confirmed; it may still be running. Handoff retained at {handoffDirectory}")
    {
        public string HandoffDirectory { get; } = handoffDirectory;
    }

    public readonly record struct UnixCommandResult(int ExitCode, string StandardOutput, string StandardError)
    {
        public bool Success => ExitCode == 0;

        public void EnsureSuccess()
        {
            if (!Success)
                throw new IOException($"Unix command failed with exit code {ExitCode}: {StandardError.Trim()}");
        }
    }

    /// <summary>
    /// Utility methods for running Unix processes natively or under Wine.
    /// </summary>
    public sealed class UnixCommandRunner(IPlatformPaths paths) : IUnixCommandRunner
    {
        private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);
        private static readonly UTF8Encoding ScriptEncoding = new(false, true);

        /// <summary>
        /// Run a command via /bin/sh shell.
        /// Output is captured via temp files since Wine's pipe redirection
        /// does not work for native Unix binaries.
        /// Pass Timeout.InfiniteTimeSpan to rely solely on the cancellation token after startup.
        /// </summary>
        public UnixCommandResult Run(string executable, IReadOnlyList<string> arguments, string? workingDirectory = null,
            TimeSpan? timeout = null, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (!paths.SupportsUnix)
                throw new PlatformNotSupportedException("Unix commands require Linux or Wine");
            ArgumentException.ThrowIfNullOrWhiteSpace(executable);
            if (executable.StartsWith('-'))
                throw new ArgumentException("An executable cannot start with an option prefix", nameof(executable));
            ArgumentNullException.ThrowIfNull(arguments);
            TimeSpan limit = timeout ?? TimeSpan.FromSeconds(60);
            if (limit != Timeout.InfiniteTimeSpan && limit <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(timeout));

            string command = Quote(executable);
            foreach (string argument in arguments)
                command += " " + Quote(argument);
            string directory = workingDirectory is null ? "/" : paths.ToUnixPath(workingDirectory);
            string shell = paths.ToProcessPath(paths.HostPlatform == OSPlatform.OSX ? "/bin/bash" : "/bin/sh");
            DirectoryInfo handoff = Directory.CreateTempSubdirectory("lightless-unix-");
            bool safeToDelete = true;
            try
            {
                string unixDirectory = paths.ToUnixPath(handoff.FullName);
                string controlPath = Path.Combine(handoff.FullName, "control.sh");
                File.WriteAllText(Path.Combine(handoff.FullName, "command.sh"),
                    $"#!/bin/sh\ncd {Quote(directory)} || exit 125\nexec {command}\n", ScriptEncoding);
                // Write the exit code to a file ourselves. Wine's Process.ExitCode is unreliable
                // for native Unix children, but the Unix shell always knows $?.
                File.WriteAllText(controlPath, CreateControlScript(unixDirectory, paths.HostPlatform), ScriptEncoding);

                ProcessStartInfo start = new(shell)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = handoff.FullName,
                };
                start.ArgumentList.Add(unixDirectory + "/control.sh");
                using Process process = new() { StartInfo = start };
                token.ThrowIfCancellationRequested();

                // This will return `false` for non-PE executables (aka, Unix ones, like ELF).
                //
                // In this chunk of Wine code:
                //     https://github.com/wine-mirror/wine/blob/415a275e3844c252ad385b46023095e9401ca234/dlls/ntdll/unix/process.c#L764
                // if the binary isn't DOS/PE (`MZ` header), attempt a native fork_and_exec; if that succeeds,
                // it (1) nulls out the handle ptr, (2) returns a zeroed info struct, and (3) returns *success*.
                //
                // Then in .NET land:
                //     https://github.com/dotnet/runtime/blob/60629d14374c56f1cb51819049ad1fa529307f8d/src/libraries/System.Diagnostics.Process/src/System/Diagnostics/Process.Windows.cs#L651
                // if the ptr is null (bool IsInvalid => handle == IntPtr.Zero), Process.Start returns `false`.
                //
                // This is still safe for us. We read the file outputs directly, below.
                _ = process.Start();

                safeToDelete = false;

                Stopwatch elapsed = Stopwatch.StartNew();
                string completed = Path.Combine(handoff.FullName, "completed");
                string ready = Path.Combine(handoff.FullName, "ready");
                bool startupConfirmed = false;
                while (!File.Exists(completed))
                {
                    TimeSpan runTime = elapsed.Elapsed;
                    if (!startupConfirmed && runTime >= ShutdownTimeout)
                        startupConfirmed = File.Exists(ready);
                    bool startupFailed = !startupConfirmed && runTime >= ShutdownTimeout;
                    if (token.IsCancellationRequested || startupFailed || (limit != Timeout.InfiniteTimeSpan && runTime >= limit))
                    {
                        // Request cancellation through the supervisor. It stops the Unix process group
                        // and confirms shutdown before we remove the handoff files.
                        File.WriteAllText(Path.Combine(handoff.FullName, "cancel"), string.Empty);
                        Stopwatch shutdown = Stopwatch.StartNew();
                        while (!File.Exists(completed) && shutdown.Elapsed < ShutdownTimeout)
                            Thread.Sleep(25);
                        safeToDelete = File.Exists(completed);
                        if (!safeToDelete)
                            throw new UnixCommandTerminationException(handoff.FullName);
                        token.ThrowIfCancellationRequested();
                        throw new TimeoutException("Unix command timed out");
                    }

                    // Read completion from the handoff files. Wine's process handle does not reliably
                    // describe the lifetime of native Unix children.
                    token.WaitHandle.WaitOne(GetPollDelay(elapsed.Elapsed, limit));
                }

                safeToDelete = true;
                token.ThrowIfCancellationRequested();
                if (limit != Timeout.InfiniteTimeSpan && elapsed.Elapsed >= limit)
                    throw new TimeoutException("Unix command timed out");
                string status = File.ReadAllText(Path.Combine(handoff.FullName, "status")).Trim();
                if (!int.TryParse(status, NumberStyles.None, CultureInfo.InvariantCulture, out int exitCode)
                    || exitCode > 255)
                    throw new IOException("Unix command supervisor returned an invalid exit status");
                return new UnixCommandResult(exitCode,
                    File.ReadAllText(Path.Combine(handoff.FullName, "stdout")),
                    File.ReadAllText(Path.Combine(handoff.FullName, "stderr")));
            }
            finally
            {
                if (safeToDelete)
                {
                    try { handoff.Delete(recursive: true); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        internal static TimeSpan GetPollDelay(TimeSpan elapsed, TimeSpan limit)
        {
            TimeSpan delay = TimeSpan.FromMilliseconds(elapsed < TimeSpan.FromSeconds(1) ? 25 : 250);
            if (limit != Timeout.InfiniteTimeSpan && limit - elapsed < delay)
                return limit > elapsed ? limit - elapsed : TimeSpan.Zero;
            return delay;
        }

        /// <summary>
        /// Single-quote a string for safe use in shell commands.
        /// </summary>
        internal static string Quote(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Contains('\0'))
                throw new ArgumentException("Unix arguments cannot contain a null character", nameof(value));
            return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        }

        /// <summary>
        /// Create the supervisor script and ensure standard Unix paths are in PATH.
        /// </summary>
        internal static string CreateControlScript(string unixDirectory, OSPlatform hostPlatform)
        {
            bool mac = hostPlatform == OSPlatform.OSX;
            string setup = mac ? "set -m\n" : string.Empty;
            string tools = mac ? "chmod kill sleep" : "chmod kill sleep setsid";
            string launch = mac ? "/bin/sh" : "setsid /bin/sh";

            // the supervisor remains outside the command's process group so it can stop the whole group
            return "#!/bin/sh\n" +
                "PATH=\"${PATH:+$PATH:}/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin\"\nexport PATH\n" +
                "LC_ALL=C\nexport LC_ALL\numask 077\n" +
                $"cd {Quote(unixDirectory)} || exit 125\n" +
                "finish() { printf '%s' \"$1\" >status; : >completed; }\n" +
                ": >stdout\n: >stderr\n" +
                $"for tool in {tools}; do\n" +
                "  if ! command -v \"$tool\" >/dev/null 2>&1; then\n" +
                "    printf 'Required Unix tool is missing: %s\\n' \"$tool\" >stderr\n" +
                "    finish 125\n    exit 125\n  fi\ndone\n" +
                "chmod 700 . || { printf 'Could not restrict Unix command directory permissions\\n' >stderr; finish 125; exit 125; }\n" +
                setup + ": >ready\n" +
                $"{launch} command.sh >stdout 2>stderr &\nchild=$!\n" +
                "( while [ ! -f cancel ]; do sleep 0.1; done\n" +
                "  while :; do kill -s KILL -- -\"$child\" 2>/dev/null; sleep 0.1; done\n) &\nwatcher=$!\n" +
                "wait \"$child\"\nstatus=$?\n" +
                "while kill -s 0 -- -\"$child\" 2>/dev/null; do sleep 0.1; done\n" +
                "kill \"$watcher\" 2>/dev/null\nwait \"$watcher\" 2>/dev/null\n" +
                "finish \"$status\"\n";
        }
    }
}
