namespace PerforceLauncher.Core.Launching;

/// <summary>Папка для очистки, её размер и последствия удаления.</summary>
public sealed record CleanupItem(string Id, string Title, string Description, string Path, long Bytes, int Files, bool Recommended)
{
    public bool Exists => Files > 0 || Bytes > 0;
    internal IReadOnlyList<string> PluginFolders { get; init; } = Array.Empty<string>();
}

public sealed record CleanupResult(long FreedBytes, IReadOnlyList<string> Failures);

/// <summary>
/// Очистка по списку папок проекта Unreal. Автосохранения и резервные копии нельзя восстановить сборкой.
/// </summary>
public static class CleanupScanner
{
    private sealed record Spec(string Id, string Title, string Description, string RelativePath, bool Recommended);

    private static readonly Spec[] Specs =
    {
        new("intermediate", "Intermediate", "Temporary build files. Unreal recreates them on the next build (the first build will be slow).", "Intermediate", true),
        new("ddc", "DerivedDataCache", "Local asset cache. It rebuilds itself, but the first editor start will be slow.", "DerivedDataCache", false),
        new("logs", "Saved\\Logs", "Editor logs.", @"Saved\Logs", true),
        new("crashes", "Saved\\Crashes", "Crash reports.", @"Saved\Crashes", true),
        new("autosaves", "Saved\\Autosaves", "These may be the only copies of unsaved maps and assets. Deleting them is permanent.", @"Saved\Autosaves", false),
        new("backup", "Saved\\Backup", "Earlier versions of assets saved by Unreal. A rebuild cannot restore them.", @"Saved\Backup", false),
        new("binaries", "Binaries", "Compiled project DLLs. The project must be built again after deleting them.", "Binaries", false),
    };

    /// <summary>Папки проекта и (отдельными пунктами) Intermediate/Binaries плагинов проекта с размерами.</summary>
    public static IReadOnlyList<CleanupItem> Scan(string uprojectPath)
    {
        var root = ProjectRoot(uprojectPath);
        var items = new List<CleanupItem>();
        foreach (var spec in Specs)
        {
            var dir = Path.Combine(root, spec.RelativePath);
            var (bytes, files) = IsInside(root, dir) ? Measure(dir) : (0L, 0);
            items.Add(new CleanupItem(spec.Id, spec.Title, spec.Description, dir, bytes, files, spec.Recommended));
        }

        // Плагины проекта: Intermediate и Binaries каждого плагина считаем одним пунктом (их десятки).
        foreach (var (id, title, sub, desc, rec) in new[]
                 {
                     ("plugin-intermediate", "Plugins\\*\\Intermediate", "Intermediate", "Temporary build files of the project plugins. A build recreates them.", true),
                     ("plugin-binaries", "Plugins\\*\\Binaries", "Binaries", "Some plugins ship without source. You may need to reinstall them to recover their DLLs.", false),
                 })
        {
            long bytes = 0; var files = 0;
            var dirs = new List<string>();
            var pluginsDir = Path.Combine(root, "Plugins");
            foreach (var d in PluginFolders(root, pluginsDir, sub))
            {
                var (b, f) = Measure(d);
                if (f == 0) continue;
                bytes += b; files += f; dirs.Add(d);
            }
            // Не удаляем папки плагинов, появившиеся после замера.
            items.Add(new CleanupItem(id, title, desc, pluginsDir, bytes, files, rec) { PluginFolders = dirs });
        }
        return items;
    }

    /// <summary>Удаляет выбранные пункты. Возвращает освобождённые байты и список того, что не удалось (файл занят и т.п.).</summary>
    public static CleanupResult Delete(string uprojectPath, IEnumerable<CleanupItem> items, Action<string>? progress = null)
    {
        var root = ProjectRoot(uprojectPath);
        if (!IsInside(root, uprojectPath) || !File.Exists(uprojectPath))
            return new CleanupResult(0, new[] { "The project file is missing or linked. Check the project path before cleaning up." });
        long freed = 0;
        var failures = new List<string>();
        foreach (var item in items)
        {
            if (!item.Exists) continue;
            progress?.Invoke(item.Title);
            var spec = Specs.FirstOrDefault(s => s.Id == item.Id);
            if (spec == null && item.Id is not ("plugin-intermediate" or "plugin-binaries")) continue;
            var expected = Path.Combine(root, spec?.RelativePath ?? "Plugins");
            if (!string.Equals(item.Path, expected, StringComparison.OrdinalIgnoreCase))
            {
                failures.Add($"{item.Title}: The project path changed. Measure again.");
                continue;
            }
            var targets = spec == null ? item.PluginFolders : new[] { expected };
            foreach (var dir in targets)
            {
                try
                {
                    if (spec == null)
                    {
                        var name = item.Id == "plugin-intermediate" ? "Intermediate" : "Binaries";
                        if (!IsInside(expected, dir) || !Path.GetFileName(dir).Equals(name, StringComparison.OrdinalIgnoreCase) ||
                            !HasPluginDescriptor(Path.GetDirectoryName(dir)!))
                            throw new IOException("The plugin folder changed. Measure again.");
                    }
                    DeleteFolder(root, new DirectoryInfo(dir), ref freed);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failures.Add($"{Path.GetRelativePath(root, dir)}: {ex.Message}");
                }
            }
        }
        return new CleanupResult(freed, failures);
    }

    private static string ProjectRoot(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\.\", StringComparison.Ordinal) || !Path.GetExtension(path).Equals(".uproject", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a project file before cleaning up.");
        return Path.GetDirectoryName(Path.GetFullPath(path))!;
    }

    public static bool IsInside(string root, string path)
    {
        if (!Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(path)) return false;
        var prefix = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || full.Length <= prefix.Length) return false;

        // Проверяем и предков проекта, и промежуточные каталоги вроде Saved или Plugins.
        var current = Path.GetPathRoot(full)!;
        try
        {
            foreach (var part in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                if (part[^1] is '.' or ' ' || part.Contains(':')) return false;
                current = Path.Combine(current, part);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool HasPluginDescriptor(string dir) =>
        Directory.EnumerateFiles(dir, "*.uplugin").Any(f => (File.GetAttributes(f) & FileAttributes.ReparsePoint) == 0);

    private static IEnumerable<string> PluginFolders(string root, string start, string name, int depth = 0)
    {
        if (!IsInside(root, start)) yield break;
        string[] subs;
        try { subs = Directory.GetDirectories(start); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { subs = Array.Empty<string>(); }
        foreach (var dir in subs)
        {
            if (Path.GetFileName(dir).ToLowerInvariant() is
                "content" or "config" or "source" or "resources" or "saved" or "intermediate" or "binaries") continue;
            if (!IsInside(root, dir)) continue;
            bool plugin;
            try { plugin = HasPluginDescriptor(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (plugin)
            {
                var target = Path.Combine(dir, name);
                if (IsInside(root, target)) yield return target;
            }
            else if (depth < 3)
                foreach (var child in PluginFolders(root, dir, name, depth + 1)) yield return child;
        }
    }

    private static void DeleteFolder(string root, DirectoryInfo dir, ref long freed)
    {
        // Не удаляем ссылки внутри выбранного дерева и не идём по ним.
        if (!IsInside(root, dir.FullName))
            throw new IOException("Linked or inaccessible folder. Check the project and measure again.");
        foreach (var entry in dir.EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Skipped a linked file or folder ({entry.Name}).");
            if (entry is DirectoryInfo sub) DeleteFolder(root, sub, ref freed);
            else
            {
                var size = ((FileInfo)entry).Length;
                entry.Delete();
                freed += size;
            }
        }
        dir.Delete();
    }

    private static (long Bytes, int Files) Measure(string dir)
    {
        long bytes = 0; var files = 0;
        if (!Directory.Exists(dir)) return (0, 0);
        try
        {
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                try { bytes += f.Length; files++; } catch { /* файл исчез во время подсчёта */ }
            }
        }
        catch { /* папка недоступна: считаем пустой */ }
        return (bytes, files);
    }
}
