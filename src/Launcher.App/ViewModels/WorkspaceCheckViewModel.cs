using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using PerforceLauncher.App.Infrastructure;
using PerforceLauncher.Core.Launching;
using PerforceLauncher.Core.Models;
using PerforceLauncher.Core.VersionControl;

namespace PerforceLauncher.App.ViewModels;

public sealed class WorkspaceRow(WorkspaceDifference file, string root, Action selectionChanged) : ObservableObject
{
    private bool _selected;
    public WorkspaceDifference File => file;
    public string Name { get; } = ProfilePaths.ToRelative(root, file.LocalPath).Replace('\\', '/');
    public string Revision => $"#{file.Revision}";
    public string Status => file.Missing ? "Missing" : "Modified";
    public bool Selected
    {
        get => _selected;
        set { if (Set(ref _selected, value)) selectionChanged(); }
    }
}

public sealed class WorkspaceCheckViewModel : ObservableObject
{
    private readonly ProjectProfile _profile;
    private readonly IVersionControl _vcs;
    private readonly IDialogService _dialogs;
    private CancellationTokenSource? _scan;
    private string _status = "";
    private string _error = "";
    private bool _busy;
    private bool _restoring;

    public WorkspaceCheckViewModel(ProjectProfile profile, IVersionControl vcs, IDialogService dialogs)
    {
        _profile = profile;
        _vcs = vcs;
        _dialogs = dialogs;
        ScanCommand = new AsyncRelayCommand(_ => ScanAsync(), _ => !IsBusy);
        RestoreCommand = new AsyncRelayCommand(_ => RestoreAsync(), _ => !IsBusy && Rows.Any(r => r.Selected));
    }

    public ICommand ScanCommand { get; }
    public ICommand RestoreCommand { get; }
    public string Context => $"{_profile.Name} / {_profile.P4Client}";
    public bool IsBusy
    {
        get => _busy;
        private set { if (Set(ref _busy, value)) CommandManager.InvalidateRequerySuggested(); }
    }
    public bool IsRestoring { get => _restoring; private set => Set(ref _restoring, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string Error { get => _error; private set => Set(ref _error, value); }
    public bool RestoreAttempted { get; private set; }
    public string? BackupPath { get; private set; }
    public IReadOnlyList<WorkspaceRow> Rows { get; private set; } = Array.Empty<WorkspaceRow>();
    public string Selection => $"{Rows.Count(r => r.Selected)} selected";
    public bool CanClose()
    {
        if (IsRestoring) return false;
        _scan?.Cancel();
        return true;
    }

    public async Task ScanAsync()
    {
        if (IsBusy) return;
        using var cts = _scan = new CancellationTokenSource();
        IsBusy = true;
        Error = "";
        Status = "Checking the last synced revisions…";
        try { await LoadAsync(cts.Token); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { Stop("Scan cancelled"); }
        catch (Exception ex) { Stop("Check incomplete", ex); }
        finally { _scan = null; IsBusy = false; }
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var files = await _vcs.CheckWorkspaceAsync(_profile, ct);
        ct.ThrowIfCancellationRequested();
        var missing = files.Count(f => f.Missing);
        Rows = files.OrderByDescending(f => f.Missing).ThenBy(f => f.LocalPath, StringComparer.OrdinalIgnoreCase)
            .Select(f => new WorkspaceRow(f, _profile.WorkspaceRoot, () =>
            {
                OnPropertyChanged(nameof(Selection));
                CommandManager.InvalidateRequerySuggested();
            })).ToList();
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(Selection));
        Status = files.Count == 0 ? "No missing or modified files among the revisions checked." :
            $"{missing} missing   /   {files.Count - missing} modified";
    }

    private async Task RestoreAsync()
    {
        var chosen = Rows.Where(r => r.Selected).ToArray();
        if (IsBusy || chosen.Length == 0 || !ReviewPrompt.Restore(Context, chosen).Ask(_dialogs)) return;
        RestoreAttempted = true;
        IsRestoring = true;
        IsBusy = true;
        Error = "";
        Status = "Restoring selected files… Keep editors closed until this finishes.";
        try
        {
            await _vcs.RestoreWorkspaceFilesAsync(_profile, chosen.Select(r => r.File).ToArray(), paths =>
                BackupPath = LocalBackup.Save(_profile.Name, _profile.WorkspaceRoot, paths, requireAll: true));
            using var cts = _scan = new CancellationTokenSource();
            IsRestoring = false;
            OnPropertyChanged(nameof(BackupPath));
            Status = "Verifying files after restore…";
            await LoadAsync(cts.Token);
            var restored = chosen.Select(r => r.File.DepotPath).ToHashSet();
            if (Rows.Any(r => restored.Contains(r.File.DepotPath)))
            {
                Status = "Restore incomplete";
                Error = "Some selected files are still missing or modified. Review the list before trying again.";
            }
            else Status = "Restore finished. " + Status;
        }
        catch (OperationCanceledException) when (_scan?.IsCancellationRequested == true)
        {
            Stop("Restore finished. Verification cancelled.");
        }
        catch (Exception ex)
        {
            Stop(IsRestoring ? "Restore stopped. Some files may already have been replaced."
                             : "Restore finished. Verification failed.", ex);
        }
        finally
        {
            _scan = null;
            IsRestoring = false;
            OnPropertyChanged(nameof(BackupPath));
            IsBusy = false;
        }
    }

    private void Stop(string status, Exception? ex = null)
    {
        Rows = Array.Empty<WorkspaceRow>();
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(Selection));
        Status = status;
        Error = ex == null ? "" : ex.Message.Contains("scan again", StringComparison.OrdinalIgnoreCase)
            ? ex.Message : ex.Message + " Scan again before restoring files.";
    }
}
