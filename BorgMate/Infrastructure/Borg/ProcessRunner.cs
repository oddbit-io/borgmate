using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BorgMate.Infrastructure.Platform;

namespace BorgMate.Infrastructure.Borg;

public static class ProcessRunner
{
    /// <summary>
    ///     Runs a process with argv-style arguments and captures stdout/stderr. On cancellation, kills the
    ///     process tree and races stream reads against a cancellation TCS to avoid blocked pipe reads on macOS.
    /// </summary>
    /// <param name="onKill">Optional callback before process kill, e.g. for WSL pkill cleanup.</param>
    public static Task<BorgResult> RunAsync(
        string fileName,
        IReadOnlyList<string> argumentList,
        IReadOnlyDictionary<string, string>? environment,
        string? workingDirectory,
        Action<string>? onStderrLine,
        CancellationToken ct = default,
        Action<string>? onStdoutLine = null,
        Action<Process>? onKill = null)
    {
        var psi = CreateStartInfo(fileName, environment, workingDirectory);
        foreach (var argument in argumentList)
            psi.ArgumentList.Add(argument);

        return RunCoreAsync(psi, fileName, onStderrLine, ct, onStdoutLine, onKill);
    }

    /// <summary>Runs a process with argv-style arguments — no shell quoting involved.</summary>
    public static Task<BorgResult> RunAsync(
        string fileName,
        IReadOnlyList<string> argumentList,
        CancellationToken ct = default,
        Action<Process>? onKill = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var psi = CreateStartInfo(fileName, environment, null);
        foreach (var argument in argumentList)
            psi.ArgumentList.Add(argument);

        return RunCoreAsync(psi, fileName, null, ct, null, onKill);
    }

    private static ProcessStartInfo CreateStartInfo(
        string fileName,
        IReadOnlyDictionary<string, string>? environment,
        string? workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // Output of external tools is parsed programmatically — pin the C locale
        // so classification never trips over translated messages.
        psi.Environment["LC_ALL"] = "C";
        // wsl.exe writes its own error messages in UTF-16 unless asked for UTF-8.
        if (OperatingSystem.IsWindows())
            psi.Environment["WSL_UTF8"] = "1";

        if (workingDirectory is not null)
            psi.WorkingDirectory = workingDirectory;

        if (environment is not null)
            foreach (var (key, value) in environment)
                psi.Environment[key] = value;

        return psi;
    }

    private static async Task<BorgResult> RunCoreAsync(
        ProcessStartInfo psi,
        string fileName,
        Action<string>? onStderrLine,
        CancellationToken ct,
        Action<string>? onStdoutLine,
        Action<Process>? onKill)
    {
        // Process.Start reports a missing working directory with the same exception as a missing binary.
        if (psi.WorkingDirectory.Length > 0 && !Directory.Exists(psi.WorkingDirectory))
            return new BorgResult(-1, "", $"Working directory '{psi.WorkingDirectory}' is missing.");

        try
        {
            psi.FileName = ExecutableResolver.Resolve(psi.FileName);
            using var process = Process.Start(psi)!;
            // Borg reads [yN] answers from stdin. At end of input it takes the default answer
            // and exits; an inherited console stdin would keep it waiting forever.
            process.StandardInput.Close();
            var cancelledTcs = new TaskCompletionSource();
            await using var reg = ct.Register(() =>
            {
                try
                {
                    onKill?.Invoke(process);
                    process.Kill(true);
                }
                catch
                {
                    /* already exited */
                }

                cancelledTcs.TrySetResult();
            });

            Task<string> stdoutTask;
            if (onStdoutLine is not null)
                stdoutTask = ReadStreamWithCallbackAsync(process.StandardOutput, onStdoutLine, ct);
            else
                stdoutTask = process.StandardOutput.ReadToEndAsync(ct);

            Task<string> stderrTask;
            if (onStderrLine is not null)
                stderrTask = ReadStreamWithCallbackAsync(process.StandardError, onStderrLine, ct);
            else
                stderrTask = process.StandardError.ReadToEndAsync(ct);

            // Race stream reads against cancellation — pipe reads may not finish
            // promptly after process kill on some platforms.
            var readTask = Task.WhenAll(stdoutTask, stderrTask);
            await Task.WhenAny(readTask, cancelledTcs.Task);

            if (ct.IsCancellationRequested)
                return new BorgResult(-1, "", "", true);

            await readTask;
            await process.WaitForExitAsync(ct);

            return new BorgResult(process.ExitCode, stdoutTask.Result, stderrTask.Result);
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            return new BorgResult(-1, "", $"Binary not found: '{fileName}'. Check application settings.");
        }
        catch (OperationCanceledException)
        {
            return new BorgResult(-1, "", "", true);
        }
    }

    /// <summary>
    ///     Reads a stream, splitting on \r and \n, calling back per line.
    ///     Returns the final accumulated text.
    /// </summary>
    private static async Task<string> ReadStreamWithCallbackAsync(
        StreamReader reader, Action<string> onLine, CancellationToken ct)
    {
        var fullOutput = new StringBuilder();
        var current = new StringBuilder();
        var buffer = new char[256];

        while (true)
        {
            var read = await reader.ReadAsync(buffer, ct);
            if (read == 0) break;

            for (var i = 0; i < read; i++)
            {
                var c = buffer[i];
                if (c is '\r' or '\n')
                {
                    if (current.Length > 0)
                    {
                        var line = current.ToString();
                        fullOutput.AppendLine(line);
                        onLine(line);
                        current.Clear();
                    }
                }
                else
                {
                    current.Append(c);
                }
            }
        }

        if (current.Length > 0)
        {
            var line = current.ToString();
            fullOutput.AppendLine(line);
            onLine(line);
        }

        return fullOutput.ToString();
    }
}
