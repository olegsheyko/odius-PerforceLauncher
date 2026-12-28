using System.Security.Cryptography;
using System.Text.Json.Nodes;
using PerforceLauncher.Core.Models;

namespace PerforceLauncher.Core.VersionControl;

/// <summary>Реализация поверх p4 CLI (-G). Каждый вызов явно получает -p/-u/-c из профиля,
/// поэтому профили не влияют друг на друга и не трогают глобальные настройки.</summary>
public sealed partial class P4VersionControl : IVersionControl
{
    private const int MaxNewChanges = 100;
    private readonly Func<string> _p4Path;

    public P4VersionControl(Func<string> p4Path) => _p4Path = p4Path;

    /// <summary>Только абсолютный путь: голое имя Windows искало бы в папке приложения и текущей папке (подмена p4.exe).</summary>
    private string P4Exe()
    {
        var path = _p4Path();
        if (!Path.IsPathRooted(path))
            throw new P4Exception("p4.exe was not found in PATH. Install the Perforce command-line client or set its full path in Settings.");
        return path;
    }

    // ---------- public API ----------

    public async Task<VcsStatus> GetStatusAsync(ProjectProfile profile, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(profile.P4Client))
            throw new P4Exception("Workspace (P4CLIENT) is not set for this profile.");

        var ws = await GetWorkspaceAsync(profile, profile.P4Client, ct);
        var scope = Scope(profile);

        var have = await QueryChangesAsync(profile, ct, "-m1", "-s", "submitted", scope + "#have");
        var latest = await QueryChangesAsync(profile, ct, "-m1", "-s", "submitted", scope);

        long haveCl = have.FirstOrDefault()?.Id ?? 0;
        long latestCl = latest.FirstOrDefault()?.Id ?? haveCl;

        IReadOnlyList<ChangeInfo> news = Array.Empty<ChangeInfo>();
        bool more = false;
        // #have может достичь последнего CL уже после загрузки первого файла этого CL.
        var partial = false;
        if (latestCl > 0 && latestCl >= haveCl)
        {
            // «#have» врёт для changelist'ов, состоящих только из удалений: удалённого файла нет в have-списке,
            // поэтому после sync «have» навсегда застревает на предыдущем CL (а свои коммиты выглядят «новыми»).
            // cstat знает статус каждого CL: have / partial / need.
            HashSet<long>? needed = null;
            try
            {
                var rows = await RunTaggedAsync(profile, ct, "cstat", $"{scope}@>{Math.Max(0, haveCl - 1)}");
                var statuses = rows
                    .Select(r => (Ok: long.TryParse(Str(r, "change"), out var id), Id: id, Status: Str(r, "status")))
                    .Where(x => x.Ok).ToList();
                partial = statuses.Any(x => x.Id == haveCl && x.Status == "partial");
                needed = statuses.Where(x => x.Status != "have" && (x.Id > haveCl || (partial && x.Id == haveCl)))
                    .Select(x => x.Id).ToHashSet();
                if (needed.Count == 0 && statuses.Any(x => x.Id == latestCl && x.Status == "have"))
                    haveCl = latestCl;   // всё синхронизировано
                else if (needed.Count > 0)
                {
                    var firstNeeded = needed.Min();
                    haveCl = Math.Max(haveCl, statuses.Where(x => x.Status == "have" && x.Id < firstNeeded)
                        .Select(x => x.Id).DefaultIfEmpty(haveCl).Max());
                }
                else needed = null;
            }
            catch (P4Exception ex) when (!ex.IsAuthError && ex.Message.Contains("Unknown command", StringComparison.OrdinalIgnoreCase))
            { /* Старый сервер без cstat. Оставшиеся файлы проверим через preview. */ }

            // Например, когда P4V скачал один новый CL поверх неполного старого.
            // Не запрашиваем всю историю cstat, для обнаружения пропуска достаточно одного файла.
            if (!partial && (haveCl == latestCl || needed == null) && !profile.UnfinishedSyncs.Any(x => x.Matches(profile)))
            {
                var remaining = await PreviewTargetAsync(profile, scope, ct, limit: 1);
                if (remaining is { Count: 0 }) haveCl = latestCl;
                partial = haveCl == latestCl && remaining?.Any(line => System.Text.RegularExpressions.Regex.IsMatch(line,
                    @"#\d+ - (?:added|updating|deleted|replacing|refreshing)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) == true;
                if (remaining == null && needed == null && haveCl == latestCl)
                    throw new P4Exception("Could not verify the workspace status. Refresh to try again.");
            }
            if (haveCl < latestCl || (partial && needed?.Contains(haveCl) == true))
            {
                var candidates = await QueryChangesAsync(profile, ct, "-l", "-m", MaxNewChanges.ToString(),
                    "-s", "submitted", $"{scope}@>{(partial ? haveCl - 1 : haveCl)}");
                news = needed == null ? candidates : candidates.Where(c => needed.Contains(c.Id)).ToList();
                more = candidates.Count >= MaxNewChanges;
            }
        }

        return new VcsStatus(haveCl, latestCl, news, more, ws, DateTime.Now) { HasPartialChange = partial };
    }

    public async Task<(string User, string Server)> GetConnectionInfoAsync(ProjectProfile profile, CancellationToken ct = default)
    {
        var info = (await RunTaggedAsync(profile, ct, "info")).FirstOrDefault();
        var server = Str(info, "serverAddress");
        if (server == "") server = Str(info, "port");
        return (Str(info, "userName"), server);
    }

    public async Task<WorkspaceInfo> GetWorkspaceAsync(ProjectProfile profile, string clientName, CancellationToken ct = default)
    {
        CheckToken("Workspace", clientName);
        var rows = await RunTaggedAsync(profile, ct, "client", "-o", clientName);
        var o = rows.FirstOrDefault() ?? throw new P4Exception($"Workspace '{clientName}' not found.");
        // Для несуществующего клиента p4 возвращает шаблон без Update/Access.
        if (Str(o, "Update") == "" && Str(o, "Access") == "")
            throw new P4Exception($"Workspace '{clientName}' does not exist on the server.");
        return ToWorkspace(o, clientName);
    }

    public async Task<IReadOnlyList<WorkspaceInfo>> ListWorkspacesAsync(ProjectProfile profile, CancellationToken ct = default)
    {
        var user = profile.P4User;
        if (string.IsNullOrWhiteSpace(user))
        {
            var info = await RunTaggedAsync(profile, ct, "info");
            user = Str(info.FirstOrDefault(), "userName");
        }
        var rows = await RunTaggedAsync(profile, ct, "clients", "-u", user);
        return rows
            .Select(r => ToWorkspace(r, Str(r, "client")))
            .OrderByDescending(w => w.IsLocalHost)
            .ThenBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public Task<SyncResult> SyncAsync(ProjectProfile profile, IProgress<string>? progress, CancellationToken ct = default) =>
        SyncTargetAsync(profile, Scope(profile), progress, ct);

    public Task<SyncResult> SyncToChangeAsync(ProjectProfile profile, long changeId, IProgress<string>? progress, CancellationToken ct = default) =>
        SyncTargetAsync(profile, $"{Scope(profile)}@{changeId}", progress, ct);

    public async Task ForceSyncFilesAsync(ProjectProfile profile, IReadOnlyList<string> localPaths, long? changeId, IProgress<string>? progress,
        string backupRoot, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (localPaths.Count == 0) return;
        var root = profile.WorkspaceRoot;
        if (string.IsNullOrEmpty(backupRoot) || localPaths.Any(f => !IsWorkspaceFile(root, f)))
            throw new P4Exception("Cannot verify every file and backup in this workspace. Review the paths in P4V before replacing files.");

        var args = Prefix(profile, tagged: false).Concat(new[] { "-s", "sync", "-f" });
        var rev = changeId is { } c ? $"@{c}" : "";
        // Явная замена только одного файла за раз. Во время загрузки предыдущего могли появиться новые правки.
        foreach (var path in localPaths)
        {
            ct.ThrowIfCancellationRequested();
            var copy = Path.Combine(backupRoot, Path.GetRelativePath(root, path));
            if (!IsWorkspaceFile(root, path) || !IsWorkspaceFile(backupRoot, copy))
                throw new P4Exception($"Cannot verify the backup of {path}. Replacement stopped.");
            using (var original = File.OpenRead(path))
            using (var backup = File.OpenRead(copy))
            {
                if (original.Length != backup.Length ||
                    !(await SHA256.HashDataAsync(original, ct).ConfigureAwait(false))
                        .SequenceEqual(await SHA256.HashDataAsync(backup, ct).ConfigureAwait(false)))
                    throw new P4Exception($"Local edits changed after backup. Review {path} and retry.");
            }
            ct.ThrowIfCancellationRequested();
            var run = await ProcessRunner.RunAsync(P4Exe(), args.Append(EscapePath(path) + rev),
                onLine: l => progress?.Report(l), ct: ct);
            var r = SyncResult.FromOutput(run);
            if (r.Error != null) throw Wrap(r.Error);
            if (r.WritableNotUpdated.Count > 0)   // с -f такого быть не должно, но молча не теряем
                throw new P4Exception("Perforce still refused to overwrite: " + string.Join(", ", r.WritableNotUpdated));
            if (run.StdOut.Any(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"#[0-9]+ - is opened\b")))
                throw new P4Exception("Perforce skipped an open file. Review Pending before retrying.");
        }
    }

    private static bool IsWorkspaceFile(string root, string path)
    {
        if (!SyncResult.IsLocalFilePath(path) || string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            return false;
        try
        {
            var file = Path.GetFullPath(path);
            var prefix = Path.GetFullPath(root).TrimEnd('\\') + '\\';
            if (!file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;

            // Проверяем до резервного копирования и повторно перед -f. Junction может вести за пределы проекта.
            var part = file[..3];
            foreach (var name in file[3..].Split('\\'))
            {
                part = Path.Combine(part, name);
                var attributes = File.GetAttributes(part);
                if (attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    (part == file && attributes.HasFlag(FileAttributes.Directory))) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private async Task<SyncResult> SyncTargetAsync(ProjectProfile profile, string target, IProgress<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Первый -s размечает вывод, второй защищает локальные изменения даже при clobber.
        var args = Prefix(profile, tagged: false).Concat(new[] { "-s", "sync", "-s", target });
        var run = await ProcessRunner.RunAsync(P4Exe(), args, onLine: l => progress?.Report(l), ct: ct);
        var result = SyncResult.FromOutput(run);
        if (result.WritableNotUpdated.Any(f => !IsWorkspaceFile(profile.WorkspaceRoot, f)))
            result = new SyncResult([], "Perforce skipped local changes. Cannot verify every file in this workspace. Review the paths in P4V."
                + Environment.NewLine + string.Join(Environment.NewLine, result.WritableNotUpdated));
        if (result.Error == null || IsAuthError(result.Error)) return result;

        // #have может уже показывать последний CL после загрузки только одного его файла.
        progress?.Report("Checking for remaining files…");
        try
        {
            return result with { Remaining = await PreviewTargetAsync(profile, target, ct) };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return result; // Отмена проверки не должна скрыть исходную ошибку.
        }
    }

    private static string SyncSpec(ProjectProfile profile, long? changeId, string? label) =>
        Scope(profile) + (changeId is { } id ? $"@{id}" : label != null ? $"@{label}" : "");

    public Task<IReadOnlyList<string>?> PreviewSyncAsync(ProjectProfile profile, long? changeId, string? label,
        CancellationToken ct = default) => PreviewTargetAsync(profile, SyncSpec(profile, changeId, label), ct);

    private async Task<IReadOnlyList<string>?> PreviewTargetAsync(ProjectProfile profile, string target, CancellationToken ct, int limit = 10)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var args = Prefix(profile, tagged: false).Concat(new[] { "-s", "sync", "-n", "-m", limit.ToString(), target });
            var preview = await ProcessRunner.RunAsync(P4Exe(), args, ct: timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            return SyncResult.ReadPreview(preview);
        }
        catch (Exception ex) when (ex is OperationCanceledException or P4Exception or IOException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    /// <summary>Локальный путь как аргумент p4: символы ревизий/шаблонов экранируются (%40 %23 %2A %25).</summary>
    private static string EscapePath(string path) =>
        path.Replace("%", "%25").Replace("@", "%40").Replace("#", "%23").Replace("*", "%2A");

    // Ответы p4 уже содержат %40, %23, %2A, %25. Повторное экранирование меняет имя файла.
    private static string DepotFile(string path)
    {
        if (!path.StartsWith("//", StringComparison.Ordinal) || path.Contains("...") ||
            path.IndexOfAny(['*', '@', '#', '\uFFFD', '?']) >= 0 || path.Any(char.IsControl))
            throw new P4Exception("Perforce returned an ambiguous file name. Review the paths in P4V.");
        return path;
    }

    public async Task LoginAsync(ProjectProfile profile, string password, CancellationToken ct = default)
    {
        var args = Prefix(profile, tagged: false).Concat(new[] { "login" });
        var res = await ProcessRunner.RunAsync(P4Exe(), args, stdin: password, ct: ct, stdinEncoding: await ServerEncodingAsync(profile, ct));
        if (res.ExitCode != 0)
            throw Wrap(string.Join(Environment.NewLine, res.StdErr.Concat(res.StdOut)));
    }

    public async Task<TimeSpan?> GetTicketRemainingAsync(ProjectProfile profile, CancellationToken ct = default)
    {
        try
        {
            var row = (await RunTaggedAsync(profile, ct, "login", "-s")).FirstOrDefault();
            var seconds = Str(row, "TicketExpiration");
            // Нет поля — тикет без срока (группа с Timeout: unlimited).
            return long.TryParse(seconds, out var s) ? TimeSpan.FromSeconds(s) : TimeSpan.MaxValue;
        }
        catch (P4Exception ex) when (ex.IsAuthError) { return null; }
    }

    public async Task SetActiveWorkspaceAsync(ProjectProfile profile, string clientName, CancellationToken ct = default)
    {
        CheckToken("Workspace", clientName);
        var res = await ProcessRunner.RunAsync(P4Exe(), new[] { "set", $"P4CLIENT={clientName}" }, ct: ct);
        if (res.ExitCode != 0)
            throw Wrap(string.Join(Environment.NewLine, res.StdErr));
    }

    // ---------- history ----------

    public Task<IReadOnlyList<ChangeInfo>> GetHistoryAsync(ProjectProfile profile, int limit, long? beforeChange, CancellationToken ct = default)
    {
        var target = beforeChange is > 1 ? $"{Scope(profile)}@<={beforeChange.Value - 1}" : Scope(profile);
        return QueryChangesAsync(profile, ct, "-l", "-m", Math.Clamp(limit, 1, 500).ToString(), "-s", "submitted", target);
    }

    public async Task<IReadOnlyList<ChangeFile>> GetChangeFilesAsync(ProjectProfile profile, long changeId, CancellationToken ct = default)
    {
        var rows = await RunTaggedAsync(profile, ct, "describe", "-s", changeId.ToString());
        var o = rows.FirstOrDefault();
        var files = new List<ChangeFile>();
        // describe отдаёт плоский объект: depotFile0/action0/rev0/type0, depotFile1/...
        for (var i = 0; o != null; i++)
        {
            var depot = Str(o, "depotFile" + i);
            if (depot == "") break;
            int.TryParse(Str(o, "rev" + i), out var rev);
            files.Add(new ChangeFile(depot, Str(o, "action" + i), rev, Str(o, "type" + i)));
        }
        return files;
    }

    // ---------- P4IGNORE ----------

    public async Task<IReadOnlyDictionary<string, string>> FindIgnoredAsync(ProjectProfile profile, IReadOnlyList<string> localPaths, CancellationToken ct = default)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in localPaths.Chunk(40))
        {
            // p4 ignores -i -v: «<путь> ignored by <файл>:<строка>:<правило>» либо «<путь> not ignored».
            var lines = await RunUntaggedAsync(profile, null, ct, new[] { "ignores", "-i", "-v" }.Concat(chunk).ToArray());
            foreach (var line in lines)
            {
                var m = System.Text.RegularExpressions.Regex.Match(line, @"^(?<path>.+?) ignored by (?<rule>.+)$");
                if (m.Success) result[m.Groups["path"].Value] = m.Groups["rule"].Value;
            }
        }
        return result;
    }

    // ---------- pending changes / submit ----------

    public async Task<IReadOnlyList<CheckedOutFile>> GetCheckedOutAsync(ProjectProfile profile, CancellationToken ct = default)
    {
        // Неполный ответ нельзя считать доказательством, что коллега освободил файл.
        var rows = await ReadTaggedAsync(profile, ct, ["opened", "-a", Scope(profile)], strict: true);
        return rows.Select(o =>
        {
            long.TryParse(Str(o, "change"), out var change);   // "default" -> 0
            int.TryParse(Str(o, "rev"), out var rev);
            return new CheckedOutFile(Str(o, "depotFile"), Str(o, "user"), Str(o, "client"), Str(o, "action"), change,
                Str(o, "type"), rev, o.ContainsKey("ourLock"));
        }).Where(f => f.DepotPath.Length > 0 && f.User.Length > 0).ToList();
    }

    // ---------- resolve / merge ----------

    public async Task<IReadOnlyList<UnresolvedFile>> GetUnresolvedAsync(ProjectProfile profile, CancellationToken ct = default)
    {
        profile = await WithWorkspaceRootAsync(profile, ct);
        // -Ru: только файлы, которым нужен resolve; -Or: данные об интеграции (база и источник слияния).
        var rows = await ReadTaggedAsync(profile, ct, ["fstat", "-Ru", "-Or", Scope(profile)], strict: true);
        var authors = new Dictionary<long, (string User, string Desc)>();
        var result = new List<UnresolvedFile>();
        foreach (var o in rows)
        {
            var depot = Str(o, "depotFile");
            if (depot.Length == 0) continue;
            int.TryParse(Str(o, "haveRev"), out var have);
            int.TryParse(Str(o, "headRev"), out var head);
            long.TryParse(Str(o, "headChange"), out var headChange);
            // После sync данных об интеграции может не быть: база = ревизия, с которой вы начали, «их» = head.
            var baseFile = Str(o, "resolveBaseFile0"); if (baseFile.Length == 0) baseFile = depot;
            int.TryParse(Str(o, "resolveBaseRev0"), out var baseRev); if (baseRev == 0) baseRev = have;
            var fromFile = Str(o, "resolveFromFile0"); if (fromFile.Length == 0) fromFile = depot;
            int.TryParse(Str(o, "resolveEndFromRev0"), out var fromRev); if (fromRev == 0) fromRev = head;
            var kind = Str(o, "resolveAction0"); if (kind.Length == 0) kind = "merge";

            string user = "", desc = "";
            if (headChange > 0)
            {
                if (!authors.TryGetValue(headChange, out var info) && authors.Count < 40)
                {
                    try
                    {
                        var d = (await RunTaggedAsync(profile, ct, "describe", "-s", headChange.ToString())).FirstOrDefault();
                        info = (Str(d, "user"), Str(d, "desc").Trim());
                    }
                    catch (P4Exception) { info = ("", ""); }   // описание вторично: без него resolve всё равно работает
                    authors[headChange] = info;
                }
                (user, desc) = authors.TryGetValue(headChange, out var known) ? known : ("", "");
            }
            result.Add(new UnresolvedFile(depot, ToLocalPath(profile, Str(o, "clientFile"), depot), Str(o, "type"), Str(o, "action"), kind,
                baseFile, baseRev, fromFile, fromRev, have, head, headChange, user, desc));
        }
        return result.OrderBy(f => f.LocalPath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<ResolveOutcome>> ResolveAsync(ProjectProfile profile, IReadOnlyList<UnresolvedFile> files, ResolveMode mode,
        IProgress<string>? progress, CancellationToken ct = default)
    {
        var flag = mode switch { ResolveMode.AcceptTheirs => "-at", ResolveMode.AcceptYours => "-ay", _ => "-am" };
        var output = new List<string>();
        foreach (var chunk in files.Chunk(50))
        {
            var args = Prefix(profile, tagged: false).Concat(new[] { "resolve", flag }.Concat(chunk.Select(f => EscapePath(f.LocalPath))));
            var res = await ProcessRunner.RunAsync(P4Exe(), args, onLine: l => { lock (output) output.Add(l); progress?.Report(l); }, ct: ct);
            // «Пропущено» и конфликты — не ошибка процесса; настоящая ошибка (нет доступа и т.п.) приходит в stderr при пустом результате.
            if (res.ExitCode != 0 && res.StdOut.Count == 0)
                throw Wrap(string.Join(Environment.NewLine, res.StdErr));
        }

        // Что осталось нерешённым — спрашиваем у сервера: вывод resolve на разных версиях p4 отличается.
        var remaining = (await GetUnresolvedAsync(profile, ct)).Select(f => f.DepotPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return files.Select(f =>
        {
            var resolved = !remaining.Contains(f.DepotPath);
            var name = Path.GetFileName(f.LocalPath);
            var line = output.LastOrDefault(l => l.Contains(name, StringComparison.OrdinalIgnoreCase)) ?? "";
            return new ResolveOutcome(f.DepotPath, resolved, resolved ? "" : (line.Length > 0 ? line.Trim() : "Not resolved (conflicting changes)."));
        }).ToList();
    }

    public async Task PrintRevisionAsync(ProjectProfile profile, string depotPath, int rev, string outputFile, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputFile)!);
        await RunUntaggedAsync(profile, null, ct, "print", "-q", "-o", outputFile, $"{DepotFile(depotPath)}#{rev}");
    }

    // ---------- история файла, shelve, блокировки, метки ----------

    public async Task<IReadOnlyList<FileRevision>> GetFileHistoryAsync(ProjectProfile profile, string depotPath, int limit, CancellationToken ct = default)
    {
        var row = (await RunTaggedAsync(profile, ct, "filelog", "-l", "-m", Math.Clamp(limit, 1, 500).ToString(), DepotFile(depotPath))).FirstOrDefault();
        var result = new List<FileRevision>();
        if (row == null) return result;
        // filelog отдаёт одну запись с индексированными полями: rev0, change0, action0, time0, user0...
        for (var i = 0; row.ContainsKey($"rev{i}"); i++)
        {
            int.TryParse(Str(row, $"rev{i}"), out var rev);
            long.TryParse(Str(row, $"change{i}"), out var change);
            long.TryParse(Str(row, $"time{i}"), out var t);
            long.TryParse(Str(row, $"fileSize{i}"), out var size);
            result.Add(new FileRevision(rev, change, Str(row, $"action{i}"), Str(row, $"user{i}"), Str(row, $"client{i}"),
                DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime, Str(row, $"desc{i}"), Str(row, $"type{i}"), size));
        }
        return result;
    }

    public async Task ShelveAsync(ProjectProfile profile, long changeId, IProgress<string>? progress, CancellationToken ct = default)
    {
        foreach (var l in await RunUntaggedAsync(profile, null, ct, "shelve", "-f", "-c", changeId.ToString())) progress?.Report(l);
    }

    public Task DeleteShelfAsync(ProjectProfile profile, long changeId, CancellationToken ct = default) =>
        RunUntaggedAsync(profile, null, ct, "shelve", "-d", "-c", changeId.ToString());

    public async Task<IReadOnlyList<ShelvedChange>> GetShelvesAsync(ProjectProfile profile, CancellationToken ct = default)
    {
        var changes = await QueryChangesAsync(profile, ct, "-l", "-s", "shelved", "-m", "200", Scope(profile));
        return changes.Select(c => new ShelvedChange(c.Id, c.User, c.Client, c.Time, c.Description)).ToList();
    }

    public async Task<IReadOnlyList<ShelvedFile>> GetShelvedFilesAsync(ProjectProfile profile, long changeId, CancellationToken ct = default)
    {
        var row = (await RunTaggedAsync(profile, ct, "describe", "-S", "-s", changeId.ToString())).FirstOrDefault();
        var result = new List<ShelvedFile>();
        if (row == null) return result;
        for (var i = 0; row.ContainsKey($"depotFile{i}"); i++)
        {
            int.TryParse(Str(row, $"rev{i}"), out var rev);
            result.Add(new ShelvedFile(Str(row, $"depotFile{i}"), Str(row, $"action{i}"), rev));
        }
        return result;
    }

    public async Task UnshelveAsync(ProjectProfile profile, long shelvedChange, long targetChange, bool force, IProgress<string>? progress, CancellationToken ct = default)
    {
        var args = new List<string> { "unshelve", "-s", shelvedChange.ToString() };
        if (force) args.Add("-f");
        if (targetChange != 0) { args.Add("-c"); args.Add(targetChange.ToString()); }
        foreach (var l in await RunUntaggedAsync(profile, null, ct, args.ToArray())) progress?.Report(l);
    }

    public async Task LockAsync(ProjectProfile profile, IReadOnlyList<string> depotPaths, CancellationToken ct = default)
    {
        foreach (var chunk in depotPaths.Chunk(50)) await RunUntaggedAsync(profile, null, ct, new[] { "lock" }.Concat(chunk.Select(DepotFile)).ToArray());
    }

    public async Task UnlockAsync(ProjectProfile profile, IReadOnlyList<string> depotPaths, CancellationToken ct = default)
    {
        foreach (var chunk in depotPaths.Chunk(50)) await RunUntaggedAsync(profile, null, ct, new[] { "unlock" }.Concat(chunk.Select(DepotFile)).ToArray());
    }

    public async Task<IReadOnlyList<LabelInfo>> GetLabelsAsync(ProjectProfile profile, int limit, CancellationToken ct = default)
    {
        var rows = await RunTaggedAsync(profile, ct, "labels", "-m", "1000");
        return rows.Select(r =>
        {
            long.TryParse(Str(r, "Update"), out var t);
            return new LabelInfo(Str(r, "label"), Str(r, "Owner"), DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime, Str(r, "Description").Trim());
        }).Where(l => l.Name.Length > 0).OrderByDescending(l => l.Updated).Take(Math.Clamp(limit, 1, 1000)).ToList();
    }

    public Task<SyncResult> SyncToLabelAsync(ProjectProfile profile, string label, IProgress<string>? progress, CancellationToken ct = default) =>
        SyncTargetAsync(profile, $"{Scope(profile)}@{label}", progress, ct);

    // ---------- активность ----------

    public async Task<IReadOnlyList<CommitActivity>> GetActivityAsync(ProjectProfile profile, DateTime since, CancellationToken ct = default)
    {
        // Без -l: описания не нужны, запрос дешёвый даже для тысяч сабмитов.
        var changes = await QueryChangesAsync(profile, ct, "-s", "submitted", "-m", "20000", $"{Scope(profile)}@{since.ToString("yyyy/MM/dd", System.Globalization.CultureInfo.InvariantCulture)},@now");
        return changes.Select(c => new CommitActivity(c.Time, c.User)).ToList();
    }

    private async Task<ProjectProfile> WithWorkspaceRootAsync(ProjectProfile profile, CancellationToken ct)
    {
        if (Path.IsPathFullyQualified(profile.WorkspaceRoot)) return profile;
        var copy = profile.Clone();
        copy.WorkspaceRoot = (await GetWorkspaceAsync(copy, copy.P4Client, ct)).Root;
        return copy;
    }

    public async Task<IReadOnlyList<PendingChangelist>> GetPendingAsync(ProjectProfile profile, CancellationToken ct = default, bool strict = false)
    {
        profile = await WithWorkspaceRootAsync(profile, ct);
        var opened = (await ReadTaggedAsync(profile, ct, ["opened"], strict))
            .Select(o =>
            {
                var chText = Str(o, "change");
                if (!long.TryParse(chText, out var ch) && strict && chText != "default")
                    throw new P4Exception("Cannot verify the changelist number for an open file.");
                int.TryParse(Str(o, "rev"), out var rev);
                var depot = Str(o, "depotFile");
                if (strict) DepotFile(depot);
                return new OpenedFile(depot, ToLocalPath(profile, Str(o, "clientFile"), depot),
                    Str(o, "action"), ch, Str(o, "type"), rev, null, false, o.ContainsKey("ourLock"));
            })
            .ToList();

        // Помечаем файлы, которые подпадают под P4IGNORE, но уже лежат в депо (reconcile/edit их всё равно откроет).
        // Удаление такого файла (delete) — это как раз «лечение», его не помечаем. Сбой проверки не должен ломать список.
        try
        {
            var candidates = opened.Where(f => !f.Action.Contains("delete", StringComparison.OrdinalIgnoreCase))
                .Select(f => f.LocalPath).ToList();
            var ignored = await FindIgnoredAsync(profile, candidates, ct);
            if (ignored.Count > 0)
                opened = opened.Select(f => ignored.TryGetValue(f.LocalPath, out var rule) ? f with { IgnoredBy = rule } : f).ToList();
        }
        catch (P4Exception) when (!strict) { }

        // Файлы, которым нужен resolve (после sync): их нельзя сабмитить, пока не решены. Сбой запроса не ломает список.
        try
        {
            var unresolved = (await ReadTaggedAsync(profile, ct, ["fstat", "-Ru", "-T", "depotFile", Scope(profile)], strict))
                .Select(r => Str(r, "depotFile")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (unresolved.Count > 0)
                opened = opened.Select(f => unresolved.Contains(f.DepotPath) ? f with { NeedsResolve = true } : f).ToList();
        }
        catch (P4Exception) when (!strict) { }

        var pending = ParseChanges(await ReadTaggedAsync(profile, ct, ["changes", "-l", "-s", "pending", "-c", profile.P4Client], strict));

        var result = new List<PendingChangelist>
        {
            new(0, "", opened.Where(f => f.Change == 0).OrderBy(f => f.LocalPath, StringComparer.OrdinalIgnoreCase).ToList()),
        };
        foreach (var c in pending.OrderBy(c => c.Id))
            result.Add(new PendingChangelist(c.Id, c.Description.Trim(),
                opened.Where(f => f.Change == c.Id).OrderBy(f => f.LocalPath, StringComparer.OrdinalIgnoreCase).ToList()));
        return result;
    }

    public async Task ReconcileAsync(ProjectProfile profile, IProgress<string>? progress, CancellationToken ct = default)
    {
        var args = Prefix(profile, tagged: false).Concat(new[] { "reconcile", Scope(profile) });
        var res = await ProcessRunner.RunAsync(P4Exe(), args, onLine: l => progress?.Report(l), ct: ct);
        if (res.ExitCode != 0)
            throw Wrap(string.Join(Environment.NewLine, res.StdErr.Concat(res.StdOut)));
    }

    public async Task<long> CreateChangelistAsync(ProjectProfile profile, string description, CancellationToken ct = default)
    {
        var user = await UserAsync(profile, ct);
        var spec = $"Change: new\nClient: {profile.P4Client}\nUser: {user}\nStatus: new\nDescription:\n{IndentDescription(description)}\n";
        var res = await RunUntaggedAsync(profile, spec, ct, "change", "-i");
        var m = System.Text.RegularExpressions.Regex.Match(string.Join("\n", res), @"Change (\d+) created");
        if (!m.Success) throw new P4Exception("Unexpected p4 output: " + string.Join(" ", res));
        return long.Parse(m.Groups[1].Value);
    }

    public async Task UpdateChangelistDescriptionAsync(ProjectProfile profile, long changeId, string description, CancellationToken ct = default)
    {
        var spec = await RunUntaggedAsync(profile, null, ct, "change", "-o", changeId.ToString());
        var updated = ReplaceDescription(spec, description);
        await RunUntaggedAsync(profile, updated, ct, "change", "-i");
    }

    public Task DeleteChangelistAsync(ProjectProfile profile, long changeId, CancellationToken ct = default) =>
        RunUntaggedAsync(profile, null, ct, "change", "-d", changeId.ToString());

    public async Task MoveFilesAsync(ProjectProfile profile, long targetChange, IReadOnlyList<string> depotPaths, CancellationToken ct = default)
    {
        var target = targetChange == 0 ? "default" : targetChange.ToString();
        foreach (var chunk in depotPaths.Chunk(50))
            await RunUntaggedAsync(profile, null, ct, new[] { "reopen", "-c", target }.Concat(chunk).ToArray());
    }

    public async Task RevertAsync(ProjectProfile profile, IReadOnlyList<string> depotPaths, IProgress<string>? progress, CancellationToken ct = default, long? changeId = null)
    {
        foreach (var chunk in depotPaths.Chunk(50))
        {
            string[] args = changeId is { } id ? ["revert", "-c", id == 0 ? "default" : id.ToString()] : ["revert"];
            var lines = await RunUntaggedAsync(profile, null, ct, args.Concat(chunk.Select(DepotFile)).ToArray());
            foreach (var l in lines) progress?.Report(l);
        }
    }

    public async Task SubmitAsync(ProjectProfile profile, long changeId, IProgress<string>? progress, CancellationToken ct = default)
    {
        var args = Prefix(profile, tagged: false).Concat(new[] { "submit", "-c", changeId.ToString() });
        var res = await ProcessRunner.RunAsync(P4Exe(), args, onLine: l => progress?.Report(l), ct: ct);
        if (res.ExitCode != 0)
            throw Wrap(string.Join(Environment.NewLine, res.StdErr.Concat(res.StdOut)));
    }

    /// <summary>Обычный (не tagged) вызов p4; возвращает строки stdout, бросает при ненулевом коде.</summary>
    private async Task<List<string>> RunUntaggedAsync(ProjectProfile p, string? stdin, CancellationToken ct, params string[] args)
    {
        var encoding = stdin != null ? await ServerEncodingAsync(p, ct) : null;
        var res = await ProcessRunner.RunAsync(P4Exe(), Prefix(p, tagged: false).Concat(args), stdin, ct: ct, stdinEncoding: encoding);
        if (res.ExitCode != 0)
            throw Wrap(string.Join(Environment.NewLine, res.StdErr.Concat(res.StdOut)));
        return res.StdOut.ToList();
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Text.Encoding> _serverEncodings = new();

    /// <summary>
    /// В какой кодировке отправлять текст (описания CL, пароль). Unicode-сервер ждёт UTF-8; обычный хранит байты
    /// как есть, и P4V коллег пишет/читает их в системной ANSI-кодировке — используем её же, иначе у команды кракозябры.
    /// </summary>
    private async Task<System.Text.Encoding> ServerEncodingAsync(ProjectProfile p, CancellationToken ct)
    {
        var key = p.P4Port ?? "";
        if (_serverEncodings.TryGetValue(key, out var cached)) return cached;
        System.Text.Encoding enc;
        try
        {
            var info = (await RunTaggedAsync(p, ct, "info")).FirstOrDefault();
            enc = Str(info, "unicode") == "enabled" ? new System.Text.UTF8Encoding(false) : TextDecoding.Legacy;
        }
        catch (P4Exception) { return new System.Text.UTF8Encoding(false); }   // не кэшируем: сервер мог быть недоступен
        return _serverEncodings[key] = enc;
    }

    private async Task<string> UserAsync(ProjectProfile p, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(p.P4User)) return p.P4User;
        var info = await RunTaggedAsync(p, ct, "info");
        return Str(info.FirstOrDefault(), "userName");
    }

    /// <summary>Каждая строка описания получает отступ-табуляцию, поэтому текст не может «выйти» из поля Description
    /// и подменить другие поля спецификации (Client, User, Files...). Одиночный \r тоже считается переводом строки.</summary>
    private static string IndentDescription(string d) =>
        string.Join("\n", d.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(l => "\t" + l));

    /// <summary>Подменяет блок Description в тексте спецификации changelist'а.</summary>
    internal static string ReplaceDescription(IEnumerable<string> specLines, string description)
    {
        var lines = specLines.ToList();
        var start = lines.FindIndex(l => l.StartsWith("Description:", StringComparison.Ordinal));
        if (start < 0) throw new P4Exception("Changelist spec has no Description field.");
        var end = start + 1;
        while (end < lines.Count && (lines[end].Length == 0 || char.IsWhiteSpace(lines[end][0]))) end++;
        var result = lines.Take(start + 1).ToList();
        result.AddRange(IndentDescription(description).Split('\n'));
        result.Add("");
        result.AddRange(lines.Skip(end));
        return string.Join("\n", result) + "\n";
    }

    /// <summary>clientFile вида //client/path -> локальный путь; %40 %23 %2A %25 разэкранируются.</summary>
    private static string ToLocalPath(ProjectProfile p, string clientFile, string depotFile)
    {
        static string Unescape(string s) => s.Replace("%40", "@").Replace("%23", "#").Replace("%2A", "*").Replace("%25", "%");
        // fstat возвращает локальный путь с буквальными спецсимволами. opened даёт //client/...
        var prefix = $"//{p.P4Client}/";
        var mapped = clientFile.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        if (!Path.IsPathFullyQualified(p.WorkspaceRoot) || clientFile.Contains('\uFFFD') ||
            (!mapped && (clientFile.StartsWith("//", StringComparison.Ordinal) || !Path.IsPathFullyQualified(clientFile))))
            throw new P4Exception($"Cannot determine the local path of {depotFile}. Refresh the workspace and check the mapping.");
        var local = Path.GetFullPath(mapped ? Path.Combine(p.WorkspaceRoot, Unescape(clientFile[prefix.Length..])) : clientFile);
        var relative = Path.GetRelativePath(p.WorkspaceRoot, local);
        if (Path.IsPathRooted(relative) || relative is "." or ".." || relative.StartsWith(@"..\") ||
            relative.IndexOfAny([':', '*', '?']) >= 0 || relative.Contains("..."))
            throw new P4Exception($"Invalid workspace mapping for {depotFile}.");
        return local;
    }

    // ---------- helpers ----------

    private static string Scope(ProjectProfile p) =>
        !string.IsNullOrWhiteSpace(p.DepotScope) ? p.DepotScope.Trim() : $"//{p.P4Client}/...";

    private static IEnumerable<string> Prefix(ProjectProfile p, bool tagged)
    {
        Validate(p);   // выполняется сразу при вызове, а не лениво
        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(p.P4Port)) { args.Add("-p"); args.Add(p.P4Port); }
        if (!string.IsNullOrWhiteSpace(p.P4User)) { args.Add("-u"); args.Add(p.P4User); }
        if (!string.IsNullOrWhiteSpace(p.P4Client)) { args.Add("-c"); args.Add(p.P4Client); }
        if (tagged) args.Add("-G");   // структурированный вывод с сырыми байтами (см. RunTaggedAsync)
        return args;
    }

    /// <summary>Значения из профиля попадают в аргументы p4. ArgumentList исключает shell-инъекцию, но значение,
    /// начинающееся с «-», p4 принял бы за опцию (например, client «-d»), поэтому такие значения отклоняются.</summary>
    private static void Validate(ProjectProfile p)
    {
        CheckToken("P4 server", p.P4Port);
        CheckToken("P4 user", p.P4User);
        CheckToken("Workspace", p.P4Client);
        if (!string.IsNullOrWhiteSpace(p.DepotScope))
        {
            var s = p.DepotScope.Trim();
            if (!s.StartsWith("//") || s.Any(char.IsControl))
                throw new P4Exception("Depot scope must be a depot path starting with '//' (e.g. //depot/Game/Main/...).");
        }
    }

    private static void CheckToken(string label, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        if (value.StartsWith('-') || value.Any(char.IsControl))
            throw new P4Exception($"{label} contains invalid characters (leading '-' or control characters).");
    }

    private Task<List<JsonObject>> RunTaggedAsync(ProjectProfile p, CancellationToken ct, params string[] args) =>
        ReadTaggedAsync(p, ct, args, strict: false);

    private async Task<List<JsonObject>> ReadTaggedAsync(ProjectProfile p, CancellationToken ct, string[] args, bool strict)
    {
        // -G (marshal) вместо -Mj (JSON): JSON-режим p4 заменяет не-UTF-8 байты на «�», и кириллица
        // с не-Unicode сервера терялась ещё до приложения. Здесь байты сырые и декодируются TextDecoding.
        var res = await ProcessRunner.RunBytesAsync(P4Exe(), Prefix(p, tagged: true).Concat(args), ct);

        List<Dictionary<string, string>> rows;
        try { rows = P4Marshal.Parse(res.StdOut); }
        catch (FormatException ex)
        {
            if (res.StdErr.Count > 0) throw Wrap(string.Join(Environment.NewLine, res.StdErr));
            throw new P4Exception("Unexpected p4 output: " + ex.Message);
        }

        var objects = new List<JsonObject>();
        var errors = res.StdErr.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        foreach (var row in rows)
        {
            if (row.TryGetValue("code", out var code) && code == "error")
            {
                // severity: 1 empty, 2 info/warning (напр. "no such file(s)"), 3+ реальные ошибки
                int.TryParse(row.GetValueOrDefault("severity"), out var sev);
                var message = row.GetValueOrDefault("data", "").Trim();
                var empty = (args[0] == "reconcile" && message.Contains("no file(s) to reconcile", StringComparison.OrdinalIgnoreCase))
                    || (args[0] == "fstat" && args.Contains("-Ru") && message.EndsWith("no such file(s).", StringComparison.OrdinalIgnoreCase))
                    || (args[0] == "opened" && message.Contains("not opened", StringComparison.OrdinalIgnoreCase));
                if (sev >= 3 || (strict && !empty))
                    errors.Add(message);
                continue;
            }
            objects.Add(new JsonObject(row.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(kv.Value)))));
        }

        if (errors.Count > 0 && (strict || res.ExitCode != 0 || objects.Count == 0))
            throw Wrap(string.Join(Environment.NewLine, errors));
        if (res.ExitCode != 0 && (strict || objects.Count == 0))
            throw Wrap("p4 exited with code " + res.ExitCode);
        return objects;
    }

    private async Task<IReadOnlyList<ChangeInfo>> QueryChangesAsync(ProjectProfile p, CancellationToken ct, params string[] args)
    {
        var rows = await RunTaggedAsync(p, ct, new[] { "changes" }.Concat(args).ToArray());
        return ParseChanges(rows);
    }

    private static IReadOnlyList<ChangeInfo> ParseChanges(List<JsonObject> rows)
    {
        return rows.Select(r =>
        {
            long.TryParse(Str(r, "change"), out var id);
            long.TryParse(Str(r, "time"), out var t);
            return new ChangeInfo(id, Str(r, "user"), Str(r, "client"),
                DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime, Str(r, "desc"));
        }).ToList();
    }

    private static WorkspaceInfo ToWorkspace(JsonObject o, string fallbackName)
    {
        var name = Str(o, "client");
        if (name == "") name = Str(o, "Client");
        if (name == "") name = fallbackName;
        var host = Str(o, "Host");
        var local = host == "" || host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase);
        return new WorkspaceInfo(name, Str(o, "Root"), host, Str(o, "Stream"), Str(o, "Description").Trim(), local);
    }

    private static string Str(JsonObject? o, string key) =>
        o != null && o.TryGetPropertyValue(key, out var v) && v != null ? v.ToString() : "";

    private static bool IsAuthError(string message)
    {
        var m = message.ToLowerInvariant();
        return m.Contains("p4passwd") || m.Contains("session has expired") || m.Contains("please login");
    }

    private static P4Exception Wrap(string message) => new(message.Trim(), IsAuthError(message));
}
