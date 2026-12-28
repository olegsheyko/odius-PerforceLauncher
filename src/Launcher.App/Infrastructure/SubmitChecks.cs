using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PerforceLauncher.Core.Launching;
using PerforceLauncher.Core.Models;
using PerforceLauncher.Core.Services;

namespace PerforceLauncher.App.Infrastructure;

public sealed record ReviewItem(string Name, string Reason);

/// <summary>Предупреждения перед Submit о кириллице в путях, сгенерированных и больших файлах.</summary>
public static class SubmitChecks
{
    public const string CyrillicPath = "Cyrillic path";
    public const long LargeFileBytes = 100L * 1024 * 1024;
    private static readonly string[] GeneratedFolders = { "Intermediate", "Saved", "Binaries", "DerivedDataCache", ".vs" };
    private static readonly string[] JunkExtensions = { ".log", ".tmp", ".bak", ".orig", ".rej" };

    /// <summary>Сначала выводим проблемы с именами, чтобы их было видно и в сокращённом списке.</summary>
    public static IReadOnlyList<ReviewItem> Evaluate(string workspaceRoot, IEnumerable<OpenedFile> files)
    {
        var nameIssues = new List<ReviewItem>();
        var issues = new List<ReviewItem>();
        foreach (var f in files)
        {
            var rel = ProfilePaths.ToRelative(workspaceRoot, f.LocalPath).Replace('\\', '/');
            if (f.IsIgnored) issues.Add(new(rel, $"Tracked despite ignore rule {f.IgnoredBy}"));
            if (f.Action.Contains("delete", StringComparison.OrdinalIgnoreCase)) continue;

            // Корень Windows и имя самого депо не входят в имена файлов и папок в репозитории.
            var path = f.DepotPath;
            if (string.IsNullOrWhiteSpace(path))
                path = Path.IsPathRooted(rel) ? Path.GetFileName(rel) : rel;
            var depotEnd = path.StartsWith("//", StringComparison.Ordinal) ? path.IndexOf('/', 2) : -1;
            if (Translator.HasCyrillic(path[(depotEnd + 1)..]))
                nameIssues.Add(new(path, CyrillicPath));

            // Уже отслеживаемый файл под .p4ignore всё равно попадёт в депо с этим именем.
            if (f.IsIgnored) continue;
            var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var folder = parts.Take(Math.Max(0, parts.Length - 1)).FirstOrDefault(p => GeneratedFolders.Contains(p, StringComparer.OrdinalIgnoreCase));
            if (folder != null)
                issues.Add(new(rel, $"Generated folder ({folder})"));
            else if (JunkExtensions.Contains(Path.GetExtension(rel), StringComparer.OrdinalIgnoreCase))
                issues.Add(new(rel, "Log or temporary file"));

            try
            {
                if (File.Exists(f.LocalPath) && new FileInfo(f.LocalPath).Length is var size and >= LargeFileBytes)
                    issues.Add(new(rel, $"Large file ({size / 1024 / 1024} MB)"));
            }
            catch (IOException) { /* файл недоступен — размер не критичен для предупреждения */ }
        }
        issues.InsertRange(0, nameIssues);
        return issues;
    }
}
