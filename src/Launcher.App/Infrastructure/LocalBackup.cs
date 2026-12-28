using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PerforceLauncher.App.Infrastructure;

/// <summary>
/// Копии локальных файлов перед операциями, которые их перезаписывают (Get Server Version, Take Theirs, результат слияния):
/// %LocalAppData%\PerforceLauncher\Backups\Проект\дата-время\относительный путь. Вне воркспейса, чтобы не попасть в reconcile.
/// </summary>
public static class LocalBackup
{
    public static string Save(string projectName, string workspaceRoot, IEnumerable<string> files, bool requireAll = true)
    {
        var root = FullPath(workspaceRoot);
        var appData = FullPath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        var invalid = Path.GetInvalidFileNameChars();
        var safeName = string.Concat(projectName.Select(c => invalid.Contains(c) ? '_' : c)).Trim(' ', '.');
        var dir = Path.Combine(appData, "PerforceLauncher", "Backups", safeName.Length == 0 ? "Project" : safeName,
            $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss-fff}_{Guid.NewGuid():N}");
        if (IsChild(root, dir)) throw new IOException("The backup folder must be outside the workspace.");
        var saved = new List<(string Source, long Size, DateTime Written)>();
        foreach (var f in files)
        {
            var source = SourcePath(root, f);
            if (source == null)
            {
                if (!requireAll) continue;
                throw new FileNotFoundException($"Cannot back up the missing local file '{f}'. Check the workspace mapping.", f);
            }
            var target = Path.GetFullPath(Path.Combine(dir, Path.GetRelativePath(root, source)));
            if (!IsChild(dir, target)) throw new IOException("Invalid backup destination.");
            CheckDirectory(Path.GetDirectoryName(target)!, create: true);

            // Не даём редактору менять файл во время копирования. Любая ошибка прерывает замену.
            using var guard = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            File.Copy(source, target, overwrite: false);
            if (new FileInfo(target).Length != guard.Length)
                throw new IOException($"Incomplete backup of '{source}'.");
            saved.Add((source, guard.Length, File.GetLastWriteTimeUtc(source)));
        }
        // Пока копировались последние файлы группы, первые могли измениться.
        foreach (var (source, size, written) in saved)
        {
            var current = new FileInfo(source);
            if (current.Length != size || current.LastWriteTimeUtc != written)
                throw new IOException($"'{source}' changed during backup. Review your edits and try again.");
        }
        return dir;
    }

    // Только подтверждённое отсутствие файла даёт null. Ошибки доступа и неверные пути не скрываем.
    internal static string? SourcePath(string workspaceRoot, string file)
    {
        var root = FullPath(workspaceRoot);
        var source = FullPath(file);
        if (!IsChild(root, source)) throw new IOException($"The file is outside the workspace. Check the mapping for '{file}'.");
        try
        {
            CheckDirectory(Path.GetDirectoryName(source)!, create: false);
            if ((File.GetAttributes(source) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException($"Expected a regular local file. Check the mapping for '{file}'.");
            return source;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            CheckDirectory(root, create: false);
            return null;
        }
    }

    private static bool IsChild(string root, string path) =>
        path.StartsWith(root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string FullPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith("//", StringComparison.Ordinal) ||
            path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            path.Contains('\uFFFD'))
            throw new IOException($"Cannot verify the local path '{path}'. Check the workspace mapping.");
        var full = Path.GetFullPath(path);
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var name in full[Path.GetPathRoot(full)!.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            if (name[^1] is '.' or ' ' || name.IndexOfAny(invalid) >= 0)
                throw new IOException($"Cannot verify the local path '{path}'.");
        return full;
    }

    private static void CheckDirectory(string path, bool create)
    {
        // Создаём по одному уровню: ни один предок не должен уводить копию через ссылку или junction.
        if (Directory.GetParent(path) is { } parent) CheckDirectory(parent.FullName, create);
        if (create) Directory.CreateDirectory(path);
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException($"Cannot back up through a linked or invalid folder '{path}'.");
    }
}
