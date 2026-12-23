using System;
using System.Collections.Generic;

namespace BorgMate.Infrastructure.Borg;

public record BorgResult(int ExitCode, string StandardOutput, string StandardError, bool WasCancelled = false)
{
    private const int FailedStartExitCode = -1;
    private const int MaxErrorMessageLines = 8;
    private const int FirstWarningExitCode = 100;
    private const int LastWarningExitCode = 127;

    /// <summary>Set when the requested program never started.</summary>
    public ProcessStartError? StartError { get; private init; }

    public bool Success => ExitCode == 0;

    /// <summary>
    ///     True when Borg reached the normal end of the operation but reported warnings
    ///     (exit code 1 or 100-127); the operation's effect, such as a created archive, persists.
    /// </summary>
    public bool HasWarnings => ExitCode is (int)BorgModernExitCode.Warning
        or (>= FirstWarningExitCode and <= LastWarningExitCode);

    /// <summary>True when a Borg command finished its operation, with or without warnings.</summary>
    public bool Completed => Success || HasWarnings;

    public BorgModernExitCode? ErrorCode => Success || WasCancelled
        ? null
        : BorgModernExitCodeMapper.TryMap(ExitCode) ?? (HasWarnings ? BorgModernExitCode.Warning : null);

    /// <summary>
    ///     User-friendly error message from the modern exit code, with stderr diagnostic detail preserved.
    /// </summary>
    public string ErrorMessage => BorgErrorMessages.GetMessage(ErrorCode, ExitCode, ExtractErrorMessage(DiagnosticOutput));

    /// <summary>Failure diagnostics, including wsl.exe host errors written to stdout.</summary>
    public string DiagnosticOutput => ExitCode < 0 && string.IsNullOrWhiteSpace(StandardError)
        ? StandardOutput
        : StandardError;

    /// <summary>Creates the result of a program that never started, with a localized message naming the subject.</summary>
    /// <param name="subject">The working directory or the program the error is about.</param>
    /// <param name="diagnostics">Output of the failed step, shown below the message.</param>
    public static BorgResult FailedStart(ProcessStartError error, string subject, string diagnostics = "")
    {
        var message = string.Format(Strings.Get($"Error.ProcessStart.{error}"), subject);
        var details = string.IsNullOrWhiteSpace(diagnostics) ? message : $"{message}\n{diagnostics}";
        return new BorgResult(FailedStartExitCode, "", details) { StartError = error };
    }

    private static string ExtractErrorMessage(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
            return string.Empty;

        var diagnosticLines = new List<string>();
        var fallbackLines = new List<string>();

        foreach (var rawLine in stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            fallbackLines.Add(line);
            if (!IsBorgProgressNoise(line))
                diagnosticLines.Add(line);
        }

        var lines = diagnosticLines.Count > 0 ? diagnosticLines : fallbackLines;
        return string.Join(Environment.NewLine, TakeLast(lines, MaxErrorMessageLines));
    }

    private static bool IsBorgProgressNoise(string line)
    {
        return line.StartsWith("Initializing cache transaction:", StringComparison.Ordinal)
               || IsCreateProgressLine(line);
    }

    private static bool IsCreateProgressLine(string line)
    {
        var padded = $" {line} ";
        return padded.Contains(" O ", StringComparison.Ordinal)
               && padded.Contains(" N ", StringComparison.Ordinal)
               && (padded.Contains(" C ", StringComparison.Ordinal)
                   || padded.Contains(" D ", StringComparison.Ordinal)
                   || padded.Contains(" U ", StringComparison.Ordinal));
    }

    private static IEnumerable<string> TakeLast(IReadOnlyList<string> lines, int count)
    {
        var start = Math.Max(0, lines.Count - count);
        for (var i = start; i < lines.Count; i++)
            yield return lines[i];
    }
}
