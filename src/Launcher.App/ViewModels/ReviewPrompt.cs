using System;
using System.Collections.Generic;
using System.Linq;
using PerforceLauncher.App.Infrastructure;
using PerforceLauncher.Core.VersionControl;

namespace PerforceLauncher.App.ViewModels;

public sealed record ReviewPrompt(string Title, string Context, string Message,
    IReadOnlyList<ReviewItem> Items, string Advice, string ActionText)
{
    public bool Accepted { get; set; }

    public static ReviewPrompt Submit(string context, IReadOnlyList<ReviewItem> items)
    {
        var names = items.Any(i => i.Reason == SubmitChecks.CyrillicPath);
        return new("Review before submitting", context,
            names ? "Cyrillic names can prevent teammates from syncing files if their Perforce client uses a different encoding."
                  : "These files will be submitted to the depot, including any tracked files that match ignore rules.",
            items, names ? "Use Latin letters for file and folder names. Rename Unreal assets in the Content Browser to keep references intact."
                         : "Move files you want to keep local to another changelist before submitting.",
            "Continue to submit");
    }

    public static ReviewPrompt Label(string context, SyncSpace? space) =>
        new("Sync workspace to label?", context,
            space == null
                ? "Perforce couldn't estimate the changes. This label may remove tracked files from your workspace, even all files in the selected scope."
                : "These are estimated changes to your workspace. Tracked files outside this label may be removed from disk.",
            space == null ? [new("Files to add, update or remove", "Unknown")] :
            [new("Add", space.Added.ToString()), new("Update", space.Updated.ToString()), new("Remove from workspace", space.Deleted.ToString())],
            "The depot will stay unchanged. Choose Cancel if this label is for a different project or you need to back up local edits.",
            "Sync to label");

    public static ReviewPrompt Disk(string context, SyncSpace space)
    {
        static string Size(long bytes) => CleanupItemViewModel.FormatBytes(bytes);
        return new("Low disk space", context,
            $"The estimated download exceeds free space on {space.Drive} by {Size(space.RequiredBytes - space.AvailableBytes)}.",
            [new("Estimated download", Size(space.RequiredBytes)), new($"Free space on {space.Drive}", Size(space.AvailableBytes))],
            "Replacing existing files may use less space. To avoid a partial sync, free up space first or use Clean Up Disk in the project menu.",
            "Sync anyway");
    }

    public static ReviewPrompt Restore(string context, IReadOnlyList<WorkspaceRow> files) =>
        new("Restore selected files?", context, "Perforce will download the last synced revision of each selected file.",
            files.Select(r => new ReviewItem(r.Name, r.Revision)).ToArray(),
            files.Any(r => !r.File.Missing)
                ? "This replaces local edits. The launcher backs up modified files before restoring them."
                : "Only the missing files listed here will be downloaded. Other files will stay as they are.", "Restore files");

    public bool Ask(IDialogService dialogs)
    {
        dialogs.ShowDialog(this);
        return Accepted;
    }
}
