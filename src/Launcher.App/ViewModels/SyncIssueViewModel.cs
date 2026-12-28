using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Input;
using PerforceLauncher.App.Infrastructure;
using PerforceLauncher.Core.VersionControl;

namespace PerforceLauncher.App.ViewModels;

public sealed class SyncIssueViewModel
{
    public string Title { get; }
    public string Target { get; }
    public string Summary { get; }
    public string Advice { get; }
    public string Details { get; }
    public ICommand CopyCommand { get; }
    public bool RetryRequested { get; set; }
    public bool CheckRequested { get; set; }
    public long? ChangeId { get; }
    public string? Label { get; }

    public SyncIssueViewModel(string target, long? changeId, string? label, SyncResult? result,
        Action<string?> copy, string? lockOwner = null)
    {
        Target = target;
        ChangeId = changeId;
        Label = label;
        CopyCommand = new RelayCommand(_ => copy($"{Target}\n{Title}\n{Summary}\n{Advice}\n\n{Details}"));

        if (result == null)
        {
            Title = "Sync cancelled";
            Summary = "Some files may already have changed. The sync was stopped before it could finish.";
            Advice = "Retry to finish syncing the same target.";
            Details = "Cancelled by user.";
            return;
        }

        if (result.Error == null)
        {
            Title = "Sync incomplete";
            Summary = $"Perforce skipped {result.WritableNotUpdated.Count} writable file(s). Your local copies were kept.";
            Advice = label == null
                ? "Check out edits you want to keep. To replace the files, retry and choose Get Server Version when prompted. The launcher backs up your copies first."
                : "Back up any local edits and review the files in P4V before retrying this label.";
            Details = string.Join(Environment.NewLine, result.WritableNotUpdated);
            return;
        }

        Details = result.Error;
        if (result.Remaining is { Count: > 0 } files)
        {
            Title = "Sync incomplete";
            Summary = "Perforce still lists files to sync. Some files may already have been updated.";
            Details += "\n\nStill to sync (up to 10 shown)\n" + string.Join(Environment.NewLine, files);
        }
        else if (result.Remaining is { Count: 0 })
        {
            Title = "Sync warning";
            Summary = "Perforce lists no more files to sync. Check the affected file on disk. If it is correct, you can close this window.";
        }
        else
        {
            Title = "Sync not verified";
            Summary = "Some files may have been updated. The launcher couldn't confirm what remains.";
        }
        Advice = Explain(result.Error, lockOwner);
    }

    private static string Explain(string error, string? lockOwner)
    {
        bool Has(params string[] phrases) => phrases.Any(p => error.Contains(p, StringComparison.OrdinalIgnoreCase));

        if (Has("P4PASSWD", "session has expired", "please login", "not logged in"))
            return "Sign in to Perforce from the project menu, then retry the sync.";
        if (Has("connect to server", "connect to host", "TCP connect", "TCP receive", "timed out", "connection reset"))
            return "Check your network and VPN connection, then retry when Perforce is reachable.";
        if (Has("disk full", "not enough space", "no space left", "недостаточно места"))
            return "Free space on the workspace drive, then retry the sync.";
        if (FileLockInfo.IsLockError(error))
            return string.IsNullOrWhiteSpace(lockOwner)
                ? "Save your work, close the file or the app using it, then retry the sync."
                : $"Windows reports that the file is open in {lockOwner}. Save your work, close the file if possible, then retry the sync.";
        if (Has("access is denied", "permission denied", "no permission", "отказано в доступе"))
            return "Close any application using the file and check write access to its folder. If Perforce denies access, contact your admin.";
        if (Has("must resolve", "resolve before"))
            return "Open Pending and use Resolve to review the conflicting revisions.";
        if (Has("translation of file content", "file content translation"))
            return "Perforce couldn't convert the file contents. Ask the author to check the file encoding and Perforce file type before retrying.";
        if (Has("path too long", "filename or extension is too long", "path is too long", "filename too long", "слишком длин"))
            return "Check the full path length. Use a shorter workspace root or ask the author to shorten the depot path.";

        // Смотрим только на пути из диагностики. Кириллица сама по себе не доказывает ошибку.
        if (Has("file name", "filename", "invalid path", "illegal character", "имени файла", "translate file path")
            || Regex.IsMatch(error, @"[\\/][^\\/\r\n:]*(?:[\p{IsCyrillic}\uFFFD]|\?{2,})"))
            return "Compare the file and folder names on disk with P4V. Some clients can't represent Cyrillic or other characters. " +
                   "If the name is missing or garbled, ask the author to submit a rename using Latin characters. Don't rename only your local copy.";
        if (Has("charset", "character set", "unicode", "utf-8", "utf8", "translation", "can't translate", "encoding", "кодировк"))
            return "Perforce reported a character conversion problem. Compare the path in P4V and ask your admin to check the client and server encodings before retrying.";

        return "Review the Perforce message below. Fix the issue and retry, or copy the details for your team.";
    }
}
