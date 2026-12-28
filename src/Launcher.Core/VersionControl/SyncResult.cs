using System.Text.RegularExpressions;

namespace PerforceLauncher.Core.VersionControl;

/// <summary>
/// Результат sync. При ошибке Remaining содержит примеры из sync -n для той же цели.
/// null означает, что результат неизвестен. Пустой список требует явного ответа «up-to-date».
/// </summary>
public sealed record SyncResult(IReadOnlyList<string> WritableNotUpdated, string? Error = null,
    IReadOnlyList<string>? Remaining = null)
{
    public static readonly SyncResult Clean = new(Array.Empty<string>());
    public bool IsClean => Error == null && WritableNotUpdated.Count == 0;

    // Safe Sync сообщает об отказах SyncNotSafe* через info: даже при коде выхода 0.
    private static readonly Regex LocalConflict = new(
        @"^(?:info\d*:\s*)?(?://[^#\r\n]+(?:#(?:[0-9]+|none))? - )?can't " +
        @"(?:clobber writable|overwrite existing|(?:update|replace|delete) modified) file(?: (?<path>.*))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // У p4 -s даже штатное сообщение об актуальном воркспейсе может иметь префикс error:.
    private static bool UpToDate(string text) => Regex.IsMatch(text.Trim(),
        @"^(?:(?:info\d*|error|warning):\s*)?(?://.* - )?file\(s\) up-to-date\.?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static IEnumerable<string> Diagnostics(ProcessResult run)
    {
        var messages = run.StdErr.Concat(run.StdOut.Where(l =>
            l.StartsWith("error:", StringComparison.OrdinalIgnoreCase) ||
            l.StartsWith("warning:", StringComparison.OrdinalIgnoreCase) ||
            (l.Contains("can't ", StringComparison.OrdinalIgnoreCase) && LocalConflict.IsMatch(l)) ||
            (run.ExitCode == 0 && l.StartsWith("exit:") && l.Trim() != "exit: 0")));
        return messages.Select(l => Regex.Replace(l.TrimStart(), @"^(error|warning|info\d*):\s*", "", RegexOptions.IgnoreCase))
            .Where(l => !string.IsNullOrWhiteSpace(l) && !UpToDate(l));
    }

    public static SyncResult FromOutput(ProcessResult run)
    {
        var messages = Diagnostics(run).Distinct().ToList();
        if (messages.Count == 0)
        {
            if (run.ExitCode == 0) return Clean;
            messages.Add($"p4 sync exited with code {run.ExitCode}.");
            messages.AddRange(run.StdOut.Where(l => !Regex.IsMatch(l, @"^(info\d*|exit):")).TakeLast(5));
        }

        // При смешанных ошибках не предлагаем принудительно заменять даже часть файлов.
        var writable = new List<string>();
        foreach (var message in messages)
        {
            var path = LocalConflict.Match(message).Groups["path"].Value;
            if (!IsLocalFilePath(path)) return new([], string.Join(Environment.NewLine, messages));
            writable.Add(path);
        }
        return new(writable.Distinct().ToArray());
    }

    // В аргументе sync -f даже три точки в середине имени считаются шаблоном Perforce.
    internal static bool IsLocalFilePath(string path)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0])
            || path.Contains('\uFFFD') || path.Contains("...") || path.Any(char.IsControl)) return false;
        var invalid = Path.GetInvalidFileNameChars();
        return path[3..].Replace('/', '\\').Split('\\').All(name =>
            name.Length > 0 && name.IndexOfAny(invalid) < 0 && !name.EndsWith('.') && !name.EndsWith(' ') &&
            !Regex.IsMatch(name, @"^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)", RegexOptions.IgnoreCase));
    }

    public static IReadOnlyList<string>? ReadPreview(ProcessResult run)
    {
        if (run.ExitCode != 0 || Diagnostics(run).Any()) return null;
        var files = run.StdOut.Select(l => Regex.Replace(l, @"^info\d*:\s*", ""))
            .Where(l => l.StartsWith("//", StringComparison.Ordinal) && Regex.IsMatch(l, @"#\d+ - ")).ToList();
        if (files.Count > 0) return files;
        var status = run.StdOut.Concat(run.StdErr).Where(l => !string.IsNullOrWhiteSpace(l) && l.Trim() != "exit: 0").ToList();
        return status.Count > 0 && status.All(UpToDate) ? Array.Empty<string>() : null;
    }
}
