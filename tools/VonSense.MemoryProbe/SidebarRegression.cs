using System.Reflection;
using Avalonia.Threading;
using VonSense.App.ViewModels;
using VonSense.Core.Interfaces;
using VonSense.Core.Models;
using VonSense.Git;
using VonSense.Intelligence;
using VonSense.Storage;

internal static partial class Program
{
    // 仅探针使用代理控制返回顺序。Git 命令在独立的临时仓库执行。
    public class DelayedGit : DispatchProxy
    {
        private readonly GitService _git = new();
        public TaskCompletionSource<IReadOnlyList<GitCommit>>? FirstLog { get; set; }
        public TaskCompletionSource? Mutation { get; set; }

        public TaskCompletionSource? BeforeCommit { get; set; }
        public TaskCompletionSource<FileDiff>? Diff { get; set; }
        public TaskCompletionSource<WorkingTreeStatus>? Status { get; set; }
        public TaskCompletionSource<IReadOnlyList<GitBranch>>? Branches { get; set; }
        public TaskCompletionSource<IReadOnlyList<FileChangeItem>>? Files { get; set; }
        public int FileWrites { get; private set; }
        public TaskCompletionSource<BlameDocument>? Blame { get; set; }
        public CancellationToken BlameToken { get; private set; }
        public CancellationToken FilesToken { get; private set; }

        private async Task CommitAfterAsync(Task gate, MethodInfo method, object?[]? args)
        {
            await gate;
            await (Task)method.Invoke(_git, args)!;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IGitService.GetLogAsync) && FirstLog is { } log)
            {
                FirstLog = null;
                return log.Task;
            }
            if (method.Name == nameof(IGitService.CommitAsync) && BeforeCommit is { } before)
                return CommitAfterAsync(before.Task, method, args);
            if (method.Name == nameof(IGitService.GetFileDiffAsync) && Diff is { } diff)
                return diff.Task;
            if (method.Name == nameof(IGitService.GetWorkingTreeStatusAsync) && Status is { } status)
            {
                Status = null;
                return status.Task;
            }
            if (method.Name == nameof(IGitService.GetBranchesAsync) && Branches is { } branches)
                return branches.Task;
            if (method.Name is nameof(IGitService.GetTargetFilesAsync) or nameof(IGitService.GetCommitFilesAsync)
                && Files is { } files)
            {
                FilesToken = args!.OfType<CancellationToken>().Single();
                return files.Task;
            }
            if (method.Name == nameof(IGitService.GetBlameAsync) && Blame is { } blame)
            {
                BlameToken = args!.OfType<CancellationToken>().Single();
                return blame.Task;
            }
            if (method.Name is nameof(IGitService.DiscardFileAsync) or nameof(IGitService.StageHunkAsync)
                or nameof(IGitService.UnstageHunkAsync) or nameof(IGitService.DiscardHunkAsync))
            {
                FileWrites++;
                return method.Name == nameof(IGitService.DiscardFileAsync)
                    ? method.Invoke(_git, args)
                    : Task.CompletedTask;
            }
            var result = method.Invoke(_git, args);
            if (Mutation is { } gate && method.Name is nameof(IGitService.CommitAsync) or nameof(IGitService.CreateStashAsync))
                return Task.WhenAll((Task)result!, gate.Task);
            return result;
        }
    }

    private static IGitService CreateDelayedGit() => DispatchProxy.Create<IGitService, DelayedGit>();

    private static async Task CheckSidebarRacesAsync(string root, SqliteStorage storage, KeybindingStore keys)
    {
        var a = Directory.CreateDirectory(Path.Combine(root, "race-a")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(root, "race-b")).FullName;
        RunGit(b, "init", "-q");
        RunGit(a, "init", "-q", "-b", "main");
        RunGit(a, "config", "user.name", "Probe");
        RunGit(a, "config", "user.email", "probe@example.invalid");
        RunGit(a, "config", "commit.gpgsign", "false");
        RunGit(a, "config", "core.hooksPath", ".git/no-hooks");
        var path = Path.Combine(a, "file.txt");
        File.WriteAllText(path, "original");
        RunGit(a, "add", "file.txt");
        RunGit(a, "commit", "-qm", "initial");
        RunGit(a, "branch", "other");
        var git = CreateDelayedGit();
        var delayed = (DelayedGit)git;
        using var vm = new MainWindowViewModel(git, storage, keys, new NullSymbolService());
        await vm.InitializeAsync([b, a]);
        var tabA = vm.RepoTabs.Single(t => t.RepoPath == a);
        var tabB = vm.RepoTabs.Single(t => t.RepoPath == b);
        var now = DateTimeOffset.UtcNow;
        foreach (var key in new[] { "working-tree", "compare:other...main" })
            await storage.UpsertReviewCommentAsync(new ReviewComment(
                "race-" + key, a, key, "file.txt", 1, 1, DiffSide.Right, ReviewSeverity.Nit, key, now, now));

        string? export = null;
        vm.CopyToClipboardAsync = text => { export = text; return Task.CompletedTask; };
        vm.Mode = SidebarMode.BranchCompare;
        await vm.ExportMarkdownCopyCommand.ExecuteAsync(null);
        await WaitForAsync(() => vm.TargetComments.SingleOrDefault()?.Body == "compare:other...main", "comparison comments");
        if (export?.Contains("compare:other...main", StringComparison.Ordinal) != true)
            throw new InvalidDataException("Exported wrong review target during first branch load");

        vm.Mode = SidebarMode.WorkingTree;
        await vm.SelectRepoTabAsync(tabB);
        var statusA = await git.GetWorkingTreeStatusAsync(a);
        var branchesA = await git.GetBranchesAsync(a);
        var statusGate = delayed.Status = new();
        var branchGate = delayed.Branches = new();
        var restoring = vm.SelectRepoTabAsync(tabA);
        vm.Mode = SidebarMode.BranchCompare;
        statusGate.SetResult(statusA);
        await restoring.WaitAsync(TimeSpan.FromSeconds(5));
        export = null;
        var exporting = vm.ExportMarkdownCopyCommand.ExecuteAsync(null);
        if (vm.TargetComments.Count != 0 || export is not null) throw new InvalidDataException("Premature working tree comments");
        branchGate.SetResult(branchesA);
        delayed.Branches = null;
        await exporting;
        await WaitForAsync(() => vm.TargetComments.SingleOrDefault()?.Body == "compare:other...main", "restored branch comments");
        if (export?.Contains("compare:other...main", StringComparison.Ordinal) != true)
            throw new InvalidDataException("Restore exported working tree comments");

        var unfiltered = await git.GetLogAsync(a);
        var first = delayed.FirstLog = new();
        vm.Mode = SidebarMode.HistoryLog;
        vm.LogSearchQuery = "missing-commit";
        await vm.LoadLogCommand.ExecuteAsync(null);
        first.SetResult(unfiltered);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (unfiltered.Count == 0 || delayed.FirstLog is not null || !vm.NoHistory || vm.Commits.Count != 0)
            throw new InvalidDataException("Late initial history overrode the search result");

        File.WriteAllText(path, "one");
        RunGit(a, "stash", "push", "-m", "one");
        vm.Mode = SidebarMode.Stash;
        await WaitForAsync(() => vm.Stashes.Count == 1, "first stash");
        var original = vm.Stashes[0].Target;
        var file = (await git.GetTargetFilesAsync(a, original)).Single();
        await storage.SetFileReviewedAsync(a, original.TargetKey, file.Path, true);
        await storage.UpsertReviewCommentAsync(new ReviewComment("stash-review", a, original.TargetKey,
            file.Path, 1, 1, DiffSide.Right, ReviewSeverity.Nit, "first review", now, now));
        await vm.OpenFileAsync(original, file, CodeViewMode.Diff);
        var pinned = vm.ActiveTab;
        File.WriteAllText(path, "two");
        RunGit(a, "stash", "push", "-m", "two");
        await vm.LoadStashesAsync();
        var moved = vm.Stashes[1].Target;
        await vm.ExportMarkdownCopyCommand.ExecuteAsync(null);
        if (export?.Contains(moved.DisplayTitle) != true)
            throw new InvalidDataException("Stale stash title on immediate export");
        vm.Stashes.Clear();
        await vm.OpenFileAsync(original, file, CodeViewMode.Diff);
        if (vm.ActiveTab != pinned || pinned?.Target != moved)
            throw new InvalidDataException("Old navigation reverted pinned stash title");
        vm.Mode = SidebarMode.WorkingTree;
        vm.Mode = SidebarMode.Stash;
        await WaitForAsync(() => vm.Stashes.Count == 2 && vm.Stashes[0].Message == "two", "refreshed stashes");
        await vm.OpenFileAsync(vm.Stashes[0].Target, file, CodeViewMode.Diff);
        if (vm.ActiveTab == pinned || vm.TargetComments.Count != 0)
            throw new InvalidDataException("Renumbered stash reused old tab or comments");
        vm.SelectedStash = vm.Stashes[1];
        await WaitForAsync(() => vm.ActiveTab == pinned && vm.StashFiles.SingleOrDefault()?.IsReviewed == true,
            "renumbered pinned stash");
        if (pinned?.Target != vm.Stashes[1].Target) throw new InvalidDataException("Stale pinned stash ref");
        await vm.ExportMarkdownCopyCommand.ExecuteAsync(null);
        if (export?.Contains("first review") != true || !export.Contains("one"))
            throw new InvalidDataException("Wrong stash report");

        var stashGate = delayed.Files = new();
        vm.SelectedStash = vm.Stashes[0];
        vm.Mode = SidebarMode.WorkingTree;
        await vm.OpenFileAsync(Target, file, CodeViewMode.Source);
        stashGate.SetResult([file]);
        delayed.Files = null;
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        AssertSource();
        vm.LogSearchQuery = "";
        vm.Mode = SidebarMode.HistoryLog;
        await vm.LoadLogAsync();
        var historyGate = delayed.Files = new();
        var history = vm.HandleCommitSelectionChangedAsync([vm.Commits[0]]);
        await vm.OpenFileAsync(Target, file, CodeViewMode.Source);
        historyGate.SetResult([file]);
        await history;
        AssertSource();
        vm.Mode = SidebarMode.BranchCompare;
        await vm.EnsureBranchesLoadedAsync();
        var compareGate = delayed.Files = new();
        var compare = vm.RunBranchCompareAsync();
        vm.Mode = SidebarMode.WorkingTree;
        await vm.OpenFileAsync(Target, file, CodeViewMode.Source);
        compareGate.SetResult([file]);
        await compare;
        delayed.Files = null;
        AssertSource();

        File.WriteAllText(path, "pending");
        await vm.RefreshWorkingTreeAsync();
        var diff = await git.GetFileDiffAsync(a, Target, file);
        var hunk = diff.Hunks.Single();
        await vm.OpenFileAsync(Target, file, CodeViewMode.Diff);
        var confirm = new TaskCompletionSource<bool>();
        vm.ConfirmActionAsync = (_, _) => confirm.Task;
        var discard = vm.DiscardFileCommand.ExecuteAsync(vm.UnstagedFiles.Single());
        var discardHunk = vm.HandleDiscardHunkAsync(hunk);
        var diffGate = delayed.Diff = new();
        var stage = vm.HandleStageHunkAsync(hunk);
        var unstage = vm.HandleUnstageHunkAsync(hunk);
        await vm.SelectRepoTabAsync(tabB);
        confirm.SetResult(true);
        diffGate.SetResult(diff);
        await Task.WhenAll(discard, discardHunk, stage, unstage);
        delayed.Diff = null;
        if (delayed.FileWrites != 0) throw new InvalidDataException("Stale file or hunk write");

        void AssertSource()
        {
            if (vm.ActiveTab?.Target != Target || vm.CurrentViewMode != CodeViewMode.Source ||
                vm.TargetComments.SingleOrDefault()?.Body != "working-tree")
                throw new InvalidDataException("Late file list stole source view or comments");
        }

        vm.CommitMessage = "B draft";
        vm.IsAmend = true;
        vm.NewStashMessage = "B stash";
        await vm.SelectRepoTabAsync(tabA);
        confirm = new TaskCompletionSource<bool>();
        var beforeRefresh = vm.UnstagedFiles.Single();
        discard = vm.DiscardFileCommand.ExecuteAsync(beforeRefresh);
        await vm.RefreshWorkingTreeAsync();
        if (vm.UnstagedFiles.Contains(beforeRefresh)) throw new InvalidDataException("Discard item not rebuilt");
        confirm.SetResult(true);
        await discard;
        if (delayed.FileWrites != 1 || File.ReadAllText(path) != "original")
            throw new InvalidDataException("Refresh blocked confirmed discard");

        File.WriteAllText(path, "commit");
        RunGit(a, "add", "file.txt");
        await vm.RefreshWorkingTreeAsync();
        vm.CommitMessage = "A commit";
        await SwitchDuringAsync(() => vm.CommitCommand.ExecuteAsync(null));
        if (vm.CommitMessage.Length != 0 || vm.IsAmend) throw new InvalidDataException("Retained committed draft");
        File.WriteAllText(path, "stash");
        vm.NewStashMessage = "A stash";
        await SwitchDuringAsync(() => vm.CreateStashCommand.ExecuteAsync(null));
        if (vm.NewStashMessage.Length != 0) throw new InvalidDataException("Retained saved stash draft");

        File.WriteAllText(path, "round trip");
        RunGit(a, "add", "file.txt");
        await vm.RefreshWorkingTreeAsync();
        vm.Mode = SidebarMode.HistoryLog;
        await vm.LoadLogAsync();
        vm.CommitMessage = "round trip";
        foreach (var returnToOwner in new[] { false, true })
        {
            var failure = delayed.BeforeCommit = new();
            var pending = vm.CommitCommand.ExecuteAsync(null);
            await vm.SelectRepoTabAsync(tabB);
            if (returnToOwner) await vm.SelectRepoTabAsync(tabA);
            var status = vm.StatusMessage;
            const string error = "probe commit failure";
            failure.SetException(new InvalidOperationException(error));
            await pending;
            if (returnToOwner ? !vm.StatusMessage.Contains(error) : vm.StatusMessage != status)
                throw new InvalidDataException("Commit error routed to wrong repository");
            if (!returnToOwner) await vm.SelectRepoTabAsync(tabA);
        }
        var commitGate = delayed.BeforeCommit = new();
        var committing = vm.CommitCommand.ExecuteAsync(null);
        await vm.SelectRepoTabAsync(tabB);
        await vm.SelectRepoTabAsync(tabA);
        if (!vm.IsBusy || vm.Commits[0].Subject == "round trip") throw new InvalidDataException("Missing pending commit");
        commitGate.SetResult();
        await committing;
        if (vm.IsBusy || vm.CommitMessage.Length != 0 || vm.Commits[0].Subject != "round trip" || vm.StagedFiles.Count != 0)
            throw new InvalidDataException("Round-trip commit did not refresh history");
        var rangeGate = delayed.Files = new();
        var range = vm.HandleCommitSelectionChangedAsync(vm.Commits.Take(2).ToArray());
        vm.Mode = SidebarMode.WorkingTree;
        await vm.OpenFileAsync(Target, file, CodeViewMode.Source);
        rangeGate.SetResult([file]);
        await range;
        delayed.Files = null;
        AssertSource();

        await vm.SelectRepoTabAsync(tabB);
        var rendered = false;
        vm.RenderSource = (_, _, _, _) => rendered = true;
        statusGate = delayed.Status = new();
        restoring = vm.SelectRepoTabAsync(tabA);
        vm.Mode = SidebarMode.BranchCompare;
        statusGate.SetResult(await git.GetWorkingTreeStatusAsync(a));
        await restoring;
        await WaitForAsync(() => vm.TargetComments.SingleOrDefault()?.Body == "compare:other...main", "active tab restore");
        if (!rendered) throw new InvalidDataException("Sidebar switch left restored source blank");
        Console.WriteLine("Sidebar races passed: writes, stash identity, branch restore, commit round trip, late lists");

        async Task SwitchDuringAsync(Func<Task> start)
        {
            var release = delayed.Mutation = new();
            var pending = start();
            await vm.SelectRepoTabAsync(tabB);
            var status = vm.StatusMessage;
            release.SetResult();
            await pending;
            if (vm.StatusMessage != status || vm.CommitMessage != "B draft" || !vm.IsAmend || vm.NewStashMessage != "B stash")
                throw new InvalidDataException("Late mutation overwrote another repository's state");
            await vm.SelectRepoTabAsync(tabA);
        }

        static async Task WaitForAsync(Func<bool> condition, string name)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!condition())
            {
                if (timeout.IsCancellationRequested) throw new InvalidDataException($"Timed out waiting for {name}");
                await Task.Delay(20);
            }
        }
    }
}
