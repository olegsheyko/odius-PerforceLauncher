using PerforceLauncher.App.ViewModels;
using PerforceLauncher.App.Infrastructure;
using PerforceLauncher.Core.Models;
using PerforceLauncher.Core.VersionControl;

// dotnet run --project tests/SyncChecks
// Только сохранённые примеры вывода. Не запускает p4 и не обращается к воркспейсу.
int checks = 0;
void Check(bool ok, string description)
{
    if (!ok) throw new InvalidOperationException(description);
    ++checks;
}

const string update = @"info: //depot/Content/Дом.uasset#2 - updating C:\Game\Content\Дом.uasset";
const string error = "error: Cannot translate file name //depot/Content/Дом.uasset";
const string clobber = @"error: Can't clobber writable file C:\Game\Source\Local.cpp";
var current = new ProcessResult(0, ["error: //client/... - file(s) up-to-date.", "exit: 0"], []);
var changed = new ProcessResult(0, [update, "exit: 0"], []);
Check(SyncResult.FromOutput(changed).IsClean, "Cyrillic in a successful update is harmless");
Check(SyncResult.FromOutput(current).IsClean, "Explicit up-to-date is normal");
Check(SyncResult.FromOutput(new(1, [clobber], [])) is { Error: null, WritableNotUpdated.Count: 1 }, "Writable file");
Check(SyncResult.FromOutput(new(1, [clobber, error], [])).Error?.Contains("Дом") == true, "Mixed errors must not offer a forced sync");
Check(SyncResult.FromOutput(new(1, [], [@"Can't clobber writable file C:\Game\�.txt"])).Error != null, "Broken paths must not be forced");

var partial = SyncResult.FromOutput(new(0, [update, error, "exit: 0"], []));
Check(partial.Error?.Contains("Дом") == true && !partial.Error.Contains("updating"), "Keep diagnostics even on exit 0");
Check(SyncResult.ReadPreview(new(0, [], [])) == null, "No output is inconclusive");
Check(SyncResult.ReadPreview(new(1, current.StdOut, ["TCP receive failed"])) == null, "Failed preview is inconclusive");
Check(SyncResult.ReadPreview(current) is { Count: 0 }, "Explicitly nothing left");
Check(SyncResult.ReadPreview(changed) is { Count: 1 }, "One file left");

SyncIssueViewModel Issue(SyncResult result) => new("Game", 42, null, result, _ => { });
Check(Issue(partial).Title == "Sync not verified" && Issue(partial).Advice.Contains("Cyrillic"), "Name conversion advice");
Check(Issue(partial with { Remaining = SyncResult.ReadPreview(current) }).Title == "Sync warning", "Retain the original warning");
Check(Issue(partial with { Remaining = SyncResult.ReadPreview(changed) }).Title == "Sync incomplete", "Partial sync");
Check(Issue(new([], "Translation of file content failed near line 1 in //depot/Дом.txt")).Advice.Contains("contents"), "Content encoding takes priority");
Check(Issue(new([], @"C:\Game\Дом.txt: Access is denied.")).Advice.Contains("access"), "Permissions take priority");
var locked = new SyncIssueViewModel("Game", null, null, new([], @"C:\Game\Дом.txt: Sharing violation"), _ => { }, "Editor (PID 42)");
Check(locked.Advice.Contains("PID 42"), "Show the application holding a file");

const string root = @"C:\Тест\Demo";
var english = new OpenedFile("//depot/Content/Home.uasset", root + @"\Content\Home.uasset", "add", 1, "binary", 1);
var russian = english with { DepotPath = "//depot/Дома/Home.uasset", Action = "move/add" };
Check(SubmitChecks.Evaluate(root, [english]).Count == 0, "A Cyrillic workspace root is harmless");
Check(SubmitChecks.Evaluate(root, [russian]).Single().Reason == SubmitChecks.CyrillicPath, "Cyrillic folder in a move");
Check(SubmitChecks.Evaluate(root, [russian with { Action = "move/delete" }]).Count == 0, "Allow the old name to be removed");
Check(SubmitChecks.Evaluate(root, [russian with { IgnoredBy = "rule" }]).Count == 2, "Keep ignore warnings");
Check(new PendingChangelist(1, "", [english]).CanSubmit, "A clean changelist can be submitted");
Check(!new PendingChangelist(1, "", [english, russian with { NeedsResolve = true }]).CanSubmit, "Resolve required before submit");

const string estimate = "Server network estimates: files added/updated/deleted=2/3/1, bytes added/updated=";
Check(P4VersionControl.ParseSyncBytes(new(0, [estimate + "120/50"], [])) == 170, "Include adds and updates");
Check(P4VersionControl.ParseSyncBytes(new(0, [estimate + "9223372036854775807/1"], [])) == null, "Reject overflow");
Check(P4VersionControl.ParseSyncBytes(new(1, [estimate + "12/7"], [])) == null, "Ignore failed estimates");
var row = new WorkspaceRow(new WorkspaceDifference(english.DepotPath, english.LocalPath, 17, true), root, () => { });
Check(!row.Selected && row.Revision == "#17", "No automatic restore and no upgrade to head");
Check(!ReviewPrompt.Restore("Demo", [row]).Accepted, "Restoring requires confirmation");

foreach (var action in new[] { "update modified", "delete modified", "replace modified", "overwrite existing" })
{
    var line = $@"info: //depot/Example.cpp#9 - can't {action} file C:\Game\Example.cpp";
    Check(SyncResult.FromOutput(new(0, [line, "exit: 0"], [])) is { WritableNotUpdated.Count: 1, Error: null },
        $"Safe Sync reports {action} even on success");
    Check(SyncResult.FromOutput(new(1, [line, error], [])).Error != null, "Do not force mixed diagnostics");
}
foreach (var path in new[] { @"C:\Game\..\File.cpp", @"C:\Game\...", @"C:\Game\*.txt", "//depot/File.cpp" })
    Check(SyncResult.FromOutput(new(0, ["info: can't update modified file " + path], [])).Error != null, "Reject ambiguous path");

var profile = new ProjectProfile { P4Client = "main", P4User = "artist", P4Port = "fake", DepotScope = "//depot/Game/..." };
profile.UnfinishedSyncs.Add(new(profile.P4Port, profile.P4User, profile.P4Client, profile.DepotScope, 720, null));
var copy = profile.Clone();
var pending = copy.UnfinishedSyncs.Single();
Check(pending.ChangeId == 720 && pending.Matches(copy), "Persist the requested CL");
copy.P4Client = "other";
Check(!pending.Matches(copy), "Different workspace");
copy.P4Client = profile.P4Client;
copy.DepotScope = "//depot/Other/...";
Check(!pending.Matches(copy), "Different depot scope");
var prompt = ReviewPrompt.Label("Demo", new SyncSpace(170, -1, "", 2, 3, 45));
Check(!prompt.Accepted && prompt.Items.Select(i => i.Reason).SequenceEqual(["2", "3", "45"]), "Label preview includes removals");
Check(!ReviewPrompt.Label("Demo", null).Accepted && ReviewPrompt.Label("Demo", null).Items.Single().Reason == "Unknown", "Missing estimate is not zero");
var executed = false;
new RelayCommand(_ => executed = true, _ => false).Execute(null);
new AsyncRelayCommand(_ => { executed = true; return Task.CompletedTask; }, _ => false).Execute(null);
Check(!executed, "Disabled commands must also refuse programmatic execution");
Console.WriteLine($"{checks} checks passed.");
