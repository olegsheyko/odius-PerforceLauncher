using PerforceLauncher.Core.Models;

namespace PerforceLauncher.Core.VersionControl;

public sealed class P4Exception : Exception
{
    public bool IsAuthError { get; }
    public P4Exception(string message, bool isAuthError = false) : base(message) => IsAuthError = isAuthError;
}

/// <summary>
/// Абстракция над системой контроля версий. Сейчас есть одна реализация (Perforce),
/// но UI и ChangeWatcher зависят только от этого интерфейса.
/// </summary>
public interface IVersionControl
{
    Task<VcsStatus> GetStatusAsync(ProjectProfile profile, CancellationToken ct = default);
    Task<IReadOnlyList<WorkspaceInfo>> ListWorkspacesAsync(ProjectProfile profile, CancellationToken ct = default);
    /// <summary>Фактические пользователь и сервер (с учётом p4 set / P4CONFIG), для строки состояния.</summary>
    Task<(string User, string Server)> GetConnectionInfoAsync(ProjectProfile profile, CancellationToken ct = default);
    Task<WorkspaceInfo> GetWorkspaceAsync(ProjectProfile profile, string clientName, CancellationToken ct = default);
    Task<SyncSpace?> GetSyncSpaceAsync(ProjectProfile profile, long? changeId, string? label, CancellationToken ct = default);
    Task<IReadOnlyList<string>?> PreviewSyncAsync(ProjectProfile profile, long? changeId, string? label, CancellationToken ct = default);
    Task<IReadOnlyList<WorkspaceDifference>> CheckWorkspaceAsync(ProjectProfile profile, CancellationToken ct = default);
    Task RestoreWorkspaceFilesAsync(ProjectProfile profile, IReadOnlyList<WorkspaceDifference> files,
        Action<IReadOnlyList<string>> backup, CancellationToken ct = default);
    Task<SyncResult> SyncAsync(ProjectProfile profile, IProgress<string>? progress, CancellationToken ct = default);
    /// <summary>Синхронизировать воркспейс на состояние конкретного changelist'а (откат или промежуточная версия).</summary>
    Task<SyncResult> SyncToChangeAsync(ProjectProfile profile, long changeId, IProgress<string>? progress, CancellationToken ct = default);
    /// <summary>p4 sync -f: перезаписать указанные локальные файлы версией из депо (head или @changeId).</summary>
    Task ForceSyncFilesAsync(ProjectProfile profile, IReadOnlyList<string> localPaths, long? changeId, IProgress<string>? progress,
        string backupRoot, CancellationToken ct = default);
    Task LoginAsync(ProjectProfile profile, string password, CancellationToken ct = default);
    /// <summary>Сколько осталось жить тикету; null — не залогинен (тикета нет или истёк).</summary>
    Task<TimeSpan?> GetTicketRemainingAsync(ProjectProfile profile, CancellationToken ct = default);
    /// <summary>Делает воркспейс активным глобально (p4 set P4CLIENT), чтобы P4V/Unreal тоже его использовали.</summary>
    Task SetActiveWorkspaceAsync(ProjectProfile profile, string clientName, CancellationToken ct = default);

    // ---------- history ----------

    /// <summary>Submitted-коммиты воркспейса, новые первыми. beforeChange — для подгрузки следующей страницы.</summary>
    Task<IReadOnlyList<ChangeInfo>> GetHistoryAsync(ProjectProfile profile, int limit, long? beforeChange, CancellationToken ct = default);
    Task<IReadOnlyList<ChangeFile>> GetChangeFilesAsync(ProjectProfile profile, long changeId, CancellationToken ct = default);

    // ---------- P4IGNORE ----------

    /// <summary>Какие из локальных путей попадают под P4IGNORE: путь -> «файл:строка:правило».</summary>
    Task<IReadOnlyDictionary<string, string>> FindIgnoredAsync(ProjectProfile profile, IReadOnlyList<string> localPaths, CancellationToken ct = default);

    // ---------- pending changes / submit (как в P4V) ----------

    /// <summary>Открытые файлы, сгруппированные по changelist'ам (default первым).</summary>
    /// <summary>Все файлы в области проекта, которые сейчас открыты (checkout) кем угодно: p4 opened -a.</summary>
    Task<IReadOnlyList<CheckedOutFile>> GetCheckedOutAsync(ProjectProfile profile, CancellationToken ct = default);
    // ---------- resolve / merge ----------

    /// <summary>Открытые файлы, которым нужен resolve (p4 fstat -Ru), с описанием чужой ревизии.</summary>
    Task<IReadOnlyList<UnresolvedFile>> GetUnresolvedAsync(ProjectProfile profile, CancellationToken ct = default);
    /// <summary>p4 resolve -at/-ay/-am для файлов; по каждому — разрешён ли он после операции.</summary>
    Task<IReadOnlyList<ResolveOutcome>> ResolveAsync(ProjectProfile profile, IReadOnlyList<UnresolvedFile> files, ResolveMode mode, IProgress<string>? progress, CancellationToken ct = default);
    /// <summary>Сохранить содержимое ревизии (p4 print) в файл: для P4Merge (база и «их» версия).</summary>
    Task PrintRevisionAsync(ProjectProfile profile, string depotPath, int rev, string outputFile, CancellationToken ct = default);

    // ---------- история файла, shelve, блокировки, метки ----------

    Task<IReadOnlyList<FileRevision>> GetFileHistoryAsync(ProjectProfile profile, string depotPath, int limit, CancellationToken ct = default);
    /// <summary>p4 shelve -f -c N: отложить файлы changelist'а (локальные файлы остаются).</summary>
    Task ShelveAsync(ProjectProfile profile, long changeId, IProgress<string>? progress, CancellationToken ct = default);
    Task DeleteShelfAsync(ProjectProfile profile, long changeId, CancellationToken ct = default);
    /// <summary>Отложенные changelist'ы в области проекта (все пользователи).</summary>
    Task<IReadOnlyList<ShelvedChange>> GetShelvesAsync(ProjectProfile profile, CancellationToken ct = default);
    Task<IReadOnlyList<ShelvedFile>> GetShelvedFilesAsync(ProjectProfile profile, long changeId, CancellationToken ct = default);
    /// <summary>p4 unshelve -s N [-f] -c target (0 = default).</summary>
    Task UnshelveAsync(ProjectProfile profile, long shelvedChange, long targetChange, bool force, IProgress<string>? progress, CancellationToken ct = default);
    Task LockAsync(ProjectProfile profile, IReadOnlyList<string> depotPaths, CancellationToken ct = default);
    Task UnlockAsync(ProjectProfile profile, IReadOnlyList<string> depotPaths, CancellationToken ct = default);
    Task<IReadOnlyList<LabelInfo>> GetLabelsAsync(ProjectProfile profile, int limit, CancellationToken ct = default);
    Task<SyncResult> SyncToLabelAsync(ProjectProfile profile, string label, IProgress<string>? progress, CancellationToken ct = default);

    // ---------- активность ----------

    /// <summary>Сабмиты в области проекта с указанной даты (для карты активности).</summary>
    Task<IReadOnlyList<CommitActivity>> GetActivityAsync(ProjectProfile profile, DateTime since, CancellationToken ct = default);

    Task<IReadOnlyList<PendingChangelist>> GetPendingAsync(ProjectProfile profile, CancellationToken ct = default, bool strict = false);
    /// <summary>Находит изменения вне Perforce (правки без checkout, новые/удалённые файлы) и открывает их в default.</summary>
    Task ReconcileAsync(ProjectProfile profile, IProgress<string>? progress, CancellationToken ct = default);
    Task<long> CreateChangelistAsync(ProjectProfile profile, string description, CancellationToken ct = default);
    Task UpdateChangelistDescriptionAsync(ProjectProfile profile, long changeId, string description, CancellationToken ct = default);
    Task DeleteChangelistAsync(ProjectProfile profile, long changeId, CancellationToken ct = default);
    /// <summary>Переносит файлы в changelist (0 = default).</summary>
    Task MoveFilesAsync(ProjectProfile profile, long targetChange, IReadOnlyList<string> depotPaths, CancellationToken ct = default);
    Task RevertAsync(ProjectProfile profile, IReadOnlyList<string> depotPaths, IProgress<string>? progress, CancellationToken ct = default, long? changeId = null);
    /// <summary>Сабмит нумерованного changelist'а.</summary>
    Task SubmitAsync(ProjectProfile profile, long changeId, IProgress<string>? progress, CancellationToken ct = default);
}
