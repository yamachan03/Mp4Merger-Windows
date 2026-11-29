using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Mp4Merger.Core
{
    /// ffmpeg runs as a separate process, so quitting the app does not stop it:
    /// an abandoned re-encode would keep writing gigabytes into the temp folder.
    /// Long-running tools are launched through here so they can be stopped on quit.
    public static class ChildProcesses
    {
        private static readonly object Gate = new();
        private static readonly HashSet<Process> Running = new();

        /// `process.Start()`, remembering the process until it exits.
        public static void Start(Process process)
        {
            lock (Gate) { Running.Add(process); }
            try
            {
                process.Start();
            }
            catch
            {
                lock (Gate) { Running.Remove(process); }
                throw;
            }
        }

        public static void Forget(Process process)
        {
            lock (Gate) { Running.Remove(process); }
        }

        public static void TerminateAll()
        {
            Process[] processes;
            lock (Gate) { processes = new Process[Running.Count]; Running.CopyTo(processes); }

            foreach (var process in processes)
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch { /* already gone */ }
            }
            lock (Gate) { Running.Clear(); }
        }
    }

    /// A tool that did not finish in the time allowed for it. Used for the short
    /// calls (probing, verifying, testing an encoder), where a plain wall-clock
    /// limit is simpler than watching for progress: they have none to report.
    public sealed class ToolTimedOutException : Exception
    {
        public string Tool { get; }
        public TimeSpan Limit { get; }

        public ToolTimedOutException(string tool, TimeSpan limit)
            : base($"{tool} did not finish within {limit.TotalSeconds:F0} seconds.")
        {
            Tool = tool;
            Limit = limit;
        }
    }

    public sealed class ProcessResult
    {
        public int ExitCode { get; init; }
        public string StdOut { get; init; } = "";
        public string StdErr { get; init; } = "";
    }

    /// Collects stderr lines up to a character cap, keeping both the head
    /// (ffmpeg banner and stream headers) and the tail (the actual failure)
    /// when a long or badly damaged run exceeds the limit.
    ///
    /// Keeping only the head used to let periodic status lines or repeated
    /// frame warnings fill the cap and silently discard the real error at the end.
    public sealed class BoundedLogBuffer
    {
        private const string OmissionMarker = "... (middle omitted) ...";
        private readonly int _limit;
        private readonly int _headLimit;
        private readonly int _tailLimit;
        private readonly StringBuilder _head = new();
        private readonly Queue<string> _tail = new();
        private int _tailLength;
        private bool _overflowed;

        public BoundedLogBuffer(int limit)
        {
            _limit = Math.Max(limit, 0);
            _headLimit = Math.Min(_limit / 4, 64_000);
            _tailLimit = Math.Max(_limit - _headLimit, 0);
        }

        public void AppendLine(string line)
        {
            if (_limit <= 0) return;

            int lineLen = line.Length + Environment.NewLine.Length;
            if (!_overflowed)
            {
                if (_head.Length + lineLen <= _limit)
                {
                    _head.AppendLine(line);
                    return;
                }

                // First overflow: keep the leading `_headLimit` chars in `_head`
                // and seed `_tail` with whatever fell past it, plus this line.
                _overflowed = true;
                if (_head.Length > _headLimit)
                {
                    string spilled = _head.ToString(_headLimit, _head.Length - _headLimit);
                    _head.Length = _headLimit;
                    foreach (string part in spilled.Split('\n'))
                    {
                        string trimmed = part.TrimEnd('\r');
                        if (trimmed.Length > 0) EnqueueTail(trimmed);
                    }
                }
            }

            EnqueueTail(line);
        }

        private void EnqueueTail(string line)
        {
            if (_tailLimit <= 0) return;

            if (line.Length + Environment.NewLine.Length > _tailLimit)
            {
                line = line.Substring(line.Length - Math.Max(_tailLimit - Environment.NewLine.Length, 0));
            }

            _tail.Enqueue(line);
            _tailLength += line.Length + Environment.NewLine.Length;

            while (_tailLength > _tailLimit && _tail.Count > 1)
            {
                string dropped = _tail.Dequeue();
                _tailLength -= dropped.Length + Environment.NewLine.Length;
            }
        }

        public override string ToString()
        {
            if (!_overflowed) return _head.ToString();

            var sb = new StringBuilder(_head.Length + _tailLength + OmissionMarker.Length + 8);
            sb.Append(_head);
            if (sb.Length > 0 && sb[sb.Length - 1] != '\n') sb.AppendLine();
            sb.AppendLine(OmissionMarker);
            foreach (string line in _tail) sb.AppendLine(line);
            return sb.ToString();
        }
    }

    public static class ProcessRunner
    {
        /// How long to wait for a killed process to actually go away.
        private static readonly TimeSpan KillGrace = TimeSpan.FromSeconds(30);


        /// Runs a tool to completion without blocking the caller's thread.
        /// Arguments are passed as a list, so paths never need quoting and a
        /// file name can never be read as an option.
        public static async Task<ProcessResult> CaptureAsync(
            string executable,
            IEnumerable<string> arguments,
            CancellationToken cancellationToken,
            Action<string>? onStdErrLine = null,
            Action<string>? onStdOutLine = null,
            int stdErrLimit = 256_000,
            string? workingDirectory = null,
            TimeSpan? timeout = null,
            int stdOutLimit = int.MaxValue)
        {
            // A tool with nothing to report cannot be watched for progress, so
            // the short calls get a plain limit instead. Without one, a frozen
            // ffprobe hangs the app exactly as a frozen ffmpeg used to.
            using var limit = timeout is { } span
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : null;
            limit?.CancelAfter(timeout!.Value);
            var token = limit?.Token ?? cancellationToken;

            using var process = new Process();
            process.StartInfo.FileName = executable;
            foreach (string argument in arguments) process.StartInfo.ArgumentList.Add(argument);
            if (!string.IsNullOrEmpty(workingDirectory)) process.StartInfo.WorkingDirectory = workingDirectory;
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.CreateNoWindow = true;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardError = true;
            process.StartInfo.RedirectStandardInput = true;
            process.EnableRaisingEvents = true;

            bool exited = false;
            var stdout = new StringBuilder();
            var stderr = new BoundedLogBuffer(stdErrLimit);
            var outDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var errDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            // These handlers run on a reader thread, where nothing is waiting to
            // catch anything they throw: an exception here takes the whole app
            // down. A progress callback marshalling to the UI thread does throw
            // once the window has gone away, which is reachable by quitting
            // mid-run, so the line handlers are never allowed to escape.
            void Deliver(Action<string>? handler, string line)
            {
                try { handler?.Invoke(line); } catch { }
            }

            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null) { outDone.TrySetResult(true); return; }
                if (stdOutLimit > 0 && stdout.Length < stdOutLimit) stdout.AppendLine(e.Data);
                Deliver(onStdOutLine, e.Data);
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) { errDone.TrySetResult(true); return; }
                // Keep both the opening banner and the final error even on long damage logs.
                stderr.AppendLine(e.Data);
                Deliver(onStdErrLine, e.Data);
            };

            ChildProcesses.Start(process);
            try
            {
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                // ffmpeg reads stdin for interactive keys; closing it stops it
                // consuming the parent's console input.
                try { process.StandardInput.Close(); } catch { }

                var exit = process.WaitForExitAsync(CancellationToken.None);
                using (token.Register(() =>
                {
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                }))
                {
                    if (token.CanBeCanceled)
                    {
                        var cancelled = new TaskCompletionSource<bool>(
                            TaskCreationOptions.RunContinuationsAsynchronously);
                        using (token.Register(() => cancelled.TrySetResult(true)))
                        {
                            await Task.WhenAny(exit, cancelled.Task).ConfigureAwait(false);
                        }

                        // Killed, but a process wedged inside a driver call may not
                        // die. Waiting on it without a limit would hang the app just
                        // as the frozen run it was killed for did.
                        if (!exit.IsCompleted)
                        {
                            await Task.WhenAny(exit, Task.Delay(KillGrace)).ConfigureAwait(false);
                            if (!exit.IsCompleted)
                            {
                                Debug.WriteLine(
                                    $"{Path.GetFileName(executable)} did not die within " +
                                    $"{KillGrace.TotalSeconds:F0}s of being killed; giving up on it.");
                            }
                        }
                    }
                    else
                    {
                        await exit.ConfigureAwait(false);
                    }
                }

                exited = exit.IsCompleted;

                // Let the redirected readers drain before reading the buffers.
                await Task.WhenAny(Task.WhenAll(outDone.Task, errDone.Task), Task.Delay(2000)).ConfigureAwait(false);
            }
            finally
            {
                ChildProcesses.Forget(process);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // A run that finished cleanly keeps its result even if the limit
            // expired in the moment between the two.
            if (limit?.IsCancellationRequested == true && !(exited && process.ExitCode == 0))
            {
                throw new ToolTimedOutException(Path.GetFileName(executable), timeout!.Value);
            }

            return new ProcessResult
            {
                ExitCode = process.ExitCode,
                StdOut = stdout.ToString(),
                StdErr = stderr.ToString()
            };
        }
    }
}
