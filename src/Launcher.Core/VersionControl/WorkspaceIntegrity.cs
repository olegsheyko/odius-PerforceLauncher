using System.Security.Cryptography;
using PerforceLauncher.Core.Models;

namespace PerforceLauncher.Core.VersionControl;

public sealed record WorkspaceDifference(string DepotPath, string LocalPath, int Revision, bool Missing);

public sealed partial class P4VersionControl
{
    public async Task<IReadOnlyList<WorkspaceDifference>> CheckWorkspaceAsync(ProjectProfile profile, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(profile.P4Client) || !Path.IsPathFullyQualified(profile.WorkspaceRoot))
            throw new P4Exception("Refresh the project to load the workspace root first.");

        // Только просмотр. Не добавляем новые файлы и не открываем существующие на редактирование.
        var candidates = await ReadTaggedAsync(profile, ct, ["reconcile", "-n", "-e", "-d", "-I", Scope(profile)], strict: true);
        var paths = candidates.Select(r => Str(r, "depotFile")).Distinct(StringComparer.Ordinal).ToList();
        return await InspectFilesAsync(profile, paths, ct);
    }

    private async Task<List<WorkspaceDifference>> InspectFilesAsync(ProjectProfile profile, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile.WorkspaceRoot));
        if (!Directory.Exists(root)) throw new P4Exception("The workspace folder is missing or inaccessible.");
        var files = new List<WorkspaceDifference>();
        foreach (var group in paths.Chunk(40))
        {
            var rows = await ReadTaggedAsync(profile, ct,
                ["fstat", "-T", "depotFile,clientFile,haveRev,action,headType", .. group.Select(DepotFile)], strict: true);
            var expected = group.ToHashSet(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var depot = Str(row, "depotFile");
                if (!expected.Remove(depot)) throw new P4Exception("The file mapping changed. Scan again.");
                if (Str(row, "action") != "") continue; // Уже открыт в этом воркспейсе.
                if (Str(row, "headType").StartsWith("symlink", StringComparison.OrdinalIgnoreCase))
                    throw new P4Exception($"Review symbolic links in P4V before restoring {depot}.");
                var local = Str(row, "clientFile");
                if (!int.TryParse(Str(row, "haveRev"), out var rev) || rev <= 0 ||
                    !SyncResult.IsLocalFilePath(local))
                    throw new P4Exception($"Cannot verify the last synced revision or local path for {depot}.");
                var path = Path.GetFullPath(local);
                var relative = Path.GetRelativePath(root, path);
                if (Path.IsPathRooted(relative) || relative is "." or ".." || relative.StartsWith(@"..\") || relative.Contains(':'))
                    throw new P4Exception($"File is outside the workspace root. Check the mapping for {depot}.");

                files.Add(new(depot, path, rev, IsMissing(root, relative)));
            }
            if (expected.Count != 0) throw new P4Exception("Perforce could not verify every path. Scan again.");
        }
        return files;
    }

    // File.Exists возвращает false и при ошибке доступа. Ссылки и смена типа пути тоже требуют остановки.
    private static bool IsMissing(string root, string relative)
    {
        for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new P4Exception("Cannot restore through a linked workspace folder.");
        var part = root;
        var names = relative.Split(Path.DirectorySeparatorChar);
        for (var i = 0; i < names.Length; i++)
        {
            part = Path.Combine(part, names[i]);
            try
            {
                var attributes = File.GetAttributes(part);
                if (attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    attributes.HasFlag(FileAttributes.Directory) != (i < names.Length - 1))
                    throw new P4Exception($"Check the file or folder in P4V before restoring {relative}.");
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return true;
            }
        }
        return false;
    }

    public async Task RestoreWorkspaceFilesAsync(ProjectProfile profile, IReadOnlyList<WorkspaceDifference> files,
        Action<IReadOnlyList<string>> backup, CancellationToken ct = default)
    {
        if (files.Count == 0) return;
        async Task VerifyAsync(IReadOnlyList<WorkspaceDifference> expected)
        {
            var current = await InspectFilesAsync(profile, expected.Select(f => f.DepotPath).ToList(), ct);
            if (current.Count != expected.Count || !current.ToHashSet().SetEquals(expected) ||
                current.Select(f => f.LocalPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != current.Count)
                throw new P4Exception("The workspace changed since the scan. Scan again before restoring.");
        }

        ct.ThrowIfCancellationRequested();
        var selected = files.ToArray();
        await VerifyAsync(selected).ConfigureAwait(false);
        var existing = selected.Where(f => !f.Missing).Select(f => f.LocalPath).ToArray();
        // Один вызов сохраняет все копии в одной папке. Размер и время не выявляют замену с теми же атрибутами.
        var original = new Dictionary<string, byte[]>();
        foreach (var path in existing)
        {
            using var file = File.OpenRead(path);
            original.Add(path, await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
        }
        if (existing.Length > 0) await Task.Run(() => backup(existing), ct).ConfigureAwait(false);

        var root = Path.GetFullPath(profile.WorkspaceRoot);
        foreach (var file in selected)
        {
            ct.ThrowIfCancellationRequested();
            await VerifyAsync([file]).ConfigureAwait(false);
            var path = file.LocalPath;
            var folder = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(folder);
            // #have уже указывает на нужную ревизию. Скачиваем отдельно, чтобы p4 не писал поверх живого файла.
            var temp = Path.Combine(folder, $".p4-restore-{Guid.NewGuid():N}.tmp");
            try
            {
                var args = Prefix(profile, tagged: false).Concat(new[] { "-s", "print", "-q", "-o", temp,
                    $"{file.DepotPath}#{file.Revision}" });
                var result = SyncResult.FromOutput(await ProcessRunner.RunAsync(P4Exe(), args, ct: ct));
                if (!result.IsClean || !IsWorkspaceFile(root, temp))
                    throw Wrap(result.Error ?? $"Could not download revision {file.Revision} of {file.DepotPath}.");

                await VerifyAsync([file]).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (file.Missing)
                {
                    File.Move(temp, path, overwrite: false);
                    continue;
                }

                // Закрываем запись во время сверки. Если другой процесс атомарно заменил файл,
                // сохраняем фактически вытесненную версию рядом, пока не убедимся, что у нас есть её копия.
                var expected = original[path];
                using var guard = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (!(await SHA256.HashDataAsync(guard, ct).ConfigureAwait(false)).SequenceEqual(expected))
                    throw new P4Exception($"Local edits changed during restore. Scan again before replacing {path}.");
                var displaced = temp + ".local";
                File.Replace(temp, path, displaced);
                try
                {
                    using var previous = File.OpenRead(displaced);
                    if (!(await SHA256.HashDataAsync(previous).ConfigureAwait(false)).SequenceEqual(expected))
                        throw new IOException("New local edits were detected.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new P4Exception($"The local copy was kept at {displaced}. Review it before continuing. {ex.Message}");
                }
                DeleteTemporaryCopy(displaced);
            }
            finally { DeleteTemporaryCopy(temp); }
        }
    }

    private static void DeleteTemporaryCopy(string path)
    {
        if (!File.Exists(path)) return;
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0) return;
        if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        File.Delete(path);
    }
}
