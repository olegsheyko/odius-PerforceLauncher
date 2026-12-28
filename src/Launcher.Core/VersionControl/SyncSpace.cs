using System.Text.RegularExpressions;
using PerforceLauncher.Core.Models;

namespace PerforceLauncher.Core.VersionControl;

/// <summary>RequiredBytes оценивает объём загрузки. AvailableBytes равен -1, если диск недоступен.</summary>
public sealed record SyncSpace(long RequiredBytes, long AvailableBytes, string Drive,
    int Added = 0, int Updated = 0, int Deleted = 0);

public sealed partial class P4VersionControl
{
    public async Task<SyncSpace?> GetSyncSpaceAsync(ProjectProfile profile, long? changeId, string? label,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var root = profile.WorkspaceRoot;
        SyncSpace? estimate = null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        try
        {
            var target = SyncSpec(profile, changeId, label);
            var args = Prefix(profile, tagged: false).Concat(new[] { "sync", "-N", target });
            var run = await ProcessRunner.RunAsync(P4Exe(), args, ct: token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            estimate = ParseSyncEstimate(run);
            if (estimate == null || string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)) return estimate;

            // Если диск не ответил, для подтверждения метки всё равно нужны числа из -N.
            var drive = new DriveInfo(Path.GetPathRoot(root)!);
            estimate = estimate with { Drive = drive.Name.TrimEnd('\\') };
            var available = await Task.Run(() => drive.AvailableFreeSpace, token).WaitAsync(token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return estimate with { AvailableBytes = available };
        }
        catch (Exception ex) when (ex is OperationCanceledException or P4Exception or IOException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ct.ThrowIfCancellationRequested();
            return estimate;
        }
    }

    public static long? ParseSyncBytes(ProcessResult run) => ParseSyncEstimate(run)?.RequiredBytes;

    private static SyncSpace? ParseSyncEstimate(ProcessResult run)
    {
        if (run.ExitCode != 0 || run.StdErr.Count != 0 || run.StdOut.Count != 1) return null;
        var m = Regex.Match(run.StdOut[0].Trim(),
            @"^Server network estimates: files added/updated/deleted=([0-9]+)/([0-9]+)/([0-9]+), bytes added/updated=([0-9]+)/([0-9]+)$");
        if (!m.Success || !int.TryParse(m.Groups[1].Value, out var added)
            || !int.TryParse(m.Groups[2].Value, out var updated) || !int.TryParse(m.Groups[3].Value, out var deleted)
            || !long.TryParse(m.Groups[4].Value, out var addBytes) || !long.TryParse(m.Groups[5].Value, out var updateBytes)
            || addBytes > long.MaxValue - updateBytes)
            return null;

        return new SyncSpace(addBytes + updateBytes, -1, "", added, updated, deleted);
    }
}
