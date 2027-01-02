using System.Collections.ObjectModel;

using Avalonia.Media;
using Avalonia.Threading;

using CommunityToolkit.Mvvm.ComponentModel;

using Dock.Model.Mvvm.Controls;

using Stampeded.Core.Git;
using Stampeded.Core.PullRequests;
using Stampeded.Core.Infra;
using Stampeded.Panes;

namespace Stampeded.Documents;

public sealed partial class PrepareItem(string label) : ObservableObject
{
	public string Label { get; } = label;

	[ObservableProperty]
	string status = "waiting";

	[ObservableProperty]
	bool done;
}

/// <summary>How a branch stands against the default branch.</summary>
public enum MergeState
{
	/// <summary>Not answered yet, or genuinely not in the default branch.</summary>
	Unknown,
	/// <summary>Its tip is an ancestor of the default branch.</summary>
	Merged,
	/// <summary>Its commits are not in the default branch, but every one of them has an
	/// equivalent patch there: what a rebase merge leaves behind.</summary>
	RebaseMerged,
}

/// <summary>A local branch or a stash on the start page. Branches are annotated with
/// their associated PR when one exists - including whether the local head differs from
/// what the PR is showing.</summary>
public sealed record BranchRow(BranchInfo Info, string PrTag, int? PrNumber = null, bool IsStash = false,
	BranchSync? Sync = null, MergeState Merge = MergeState.Unknown, bool IsDefault = false,
	string? WorktreePath = null, int? Commits = null)
{
	/// <summary>How many commits this branch has that the default base does not - the size of
	/// the read it is offering. Blank for a stash, which is one change by construction, and for
	/// the default branch, which is what everything else is counted against.</summary>
	public string CommitsText => Commits is { } count && count > 0 ? $"{count} commit(s)" : "";

	public bool HasCommits => CommitsText.Length > 0;

	public bool HasPrTag => PrTag.Length > 0;

	public bool IsBranch => !IsStash;

	/// <summary>Whether some checkout has this branch, which is where its files are.</summary>
	public bool HasWorktree => !IsStash && WorktreePath is not null;

	/// <summary>The default branch carries its own label rather than being reported as
	/// merged into itself.</summary>
	public bool ShowMerge => !IsStash && !IsDefault && Merge != MergeState.Unknown;

	public bool ShowDefault => !IsStash && IsDefault;

	public string MergeText => Merge == MergeState.RebaseMerged ? "rebase-merged" : "merged";

	public string MergeTip => Merge == MergeState.RebaseMerged
		? "Every commit on this branch already exists in the default branch as an equivalent "
			+ "patch, which is what a rebase merge leaves behind. The branch itself can go."
		: "This branch's tip is an ancestor of the default branch, so it is in as it stands.";

	public bool HasSync => Sync is not null;

	public string SyncText => Sync?.Display ?? "";

	public string SyncTip => Sync?.Explanation ?? "";

	public IBrush SyncBrush => Sync?.State switch {
		BranchSyncState.InSync => SyncBrushes.InSync,
		BranchSyncState.Ahead or BranchSyncState.Behind => SyncBrushes.Partial,
		BranchSyncState.Diverged => SyncBrushes.Diverged,
		_ => SyncBrushes.Unknown,
	};
}

static class SyncBrushes
{
	public static readonly IBrush InSync = new SolidColorBrush(Color.Parse("#2EA043"));
	public static readonly IBrush Partial = new SolidColorBrush(Color.Parse("#D29922"));
	public static readonly IBrush Diverged = new SolidColorBrush(Color.Parse("#F85149"));
	public static readonly IBrush Unknown = new SolidColorBrush(Color.Parse("#8B949E"));
}

public sealed partial class StartState : ObservableObject
{
	/// <summary>Whether the selected pull request is a draft, which decides one context item.</summary>
	[ObservableProperty]
	bool selectedPrIsDraft;

	/// <summary>What git has half-finished, or empty when it has not. Doubles as the banner's
	/// visibility: there is nothing to abandon most of the time, and a permanent row of buttons
	/// invites a press that would only report that.</summary>
	[ObservableProperty]
	string inProgress = "";

	/// <summary>Where it is, and the whole of it, for the banner's tooltip. The line itself
	/// stays short enough to sit on one row beside four buttons.</summary>
	[ObservableProperty]
	string inProgressWhere = "";

	[ObservableProperty]
	string inProgressDetail = "";

	/// <summary>Something is conflicted and wants a decision, as opposed to merely stopped
	/// part-way. Only the first is worth alarming anybody about.</summary>
	[ObservableProperty]
	bool inProgressConflicted;

	/// <summary>Which ways out git will actually accept right now. What is conflicted must be
	/// resolved before it can be continued, and offering both at once is how a reader learns
	/// that half the buttons here lie.</summary>
	[ObservableProperty]
	bool canResolve;

	[ObservableProperty]
	bool canContinue;

	[ObservableProperty]
	bool canSkip;

	[ObservableProperty]
	string prColumnHeader = "Pull Requests";

	/// <summary>True while the refs are being read - and, the first time, while gh is asked
	/// which branch is the default, which is the part that hangs without a network.</summary>
	[ObservableProperty]
	bool refsLoading;

	/// <summary>Why the ref list is empty, or its merge and ahead labels are missing, when they are.</summary>
	[ObservableProperty]
	string refsStatus = "";

	[ObservableProperty]
	string branchesLabel = "Branches";

	[ObservableProperty]
	string stashesLabel = "Stashes";

	/// <summary>Whether the third column lists stashes instead of branches.</summary>
	[ObservableProperty]
	bool showStashes;

	[ObservableProperty]
	string status = "";

	/// <summary>True while a review is opening: the preparation checklist overlays the
	/// window and the overview opens once the load-bearing signals are in.</summary>
	[ObservableProperty]
	bool isPreparing;

	/// <summary>Why the review that was opening did not open, or empty. While it is set the
	/// overlay shows this instead of the checklist and stays until it is dismissed: an overlay
	/// that simply went away would look like an open that was never asked for.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(PrepareFailed))]
	string prepareError = "";

	/// <summary>The heading over <see cref="PrepareError"/>: a review that would not open is
	/// the usual failure and not the only one.</summary>
	[ObservableProperty]
	string prepareErrorTitle = StartDocumentViewModel.OpenFailedTitle;

	public bool PrepareFailed => PrepareError.Length > 0;

	[ObservableProperty]
	string recentFilter = "";

	[ObservableProperty]
	string prFilter = "";

	[ObservableProperty]
	string branchFilter = "";
}

/// <summary>
/// The start page: recent repositories, open pull requests and local branches, docked as
/// a document. Opening a review shows the preparation overlay, then the overview
/// document and the diff tabs in likely review order.
/// </summary>
public class StartDocumentViewModel : Document
{
	readonly ReviewWorkspace workspace;
	/// <summary>Whose pull request it is - "GitHub", "Azure DevOps" - for the headers and
	/// tooltips that name the host.</summary>
	public string HostName => workspace.HostName;
	public Avalonia.Media.IImage? HostIcon => Images.ForHost(HostName);
	bool openOverviewWhenReady;
	bool prItemsRefreshQueued;
	// Counts the opens started from here, so one that ends after a later one began can tell
	// the overlay is no longer its to change.
	int openAttempt;

	public StartState State { get; } = new();
	public ObservableCollection<RecentRow> Recents { get; } = [];
	public ObservableCollection<PrSummary> Prs { get; } = [];
	public ObservableCollection<BranchRow> Branches { get; } = [];
	public ObservableCollection<PrepareItem> PrepareItems { get; } = [];
	public PrListPaneViewModel PrList { get; }

	IReadOnlyList<RecentRow> rawRecents = LoadRecents();

	IReadOnlyList<BranchInfo> rawBranches = [];
	IReadOnlyList<BranchInfo> rawStashes = [];
	// Filled asynchronously for branches whose head is not the PR's; equality itself is
	// free from the two SHAs, only "by how much" costs a git call.
	readonly Dictionary<string, BranchSync> syncByBranch = [];
	// Keyed by branch tip, so the answer survives a reload but is recomputed the moment the
	// branch moves. Ancestry is answered for every branch in one call; the patch-equivalence
	// that catches a rebase merge costs a call each and is filled in behind the list. The
	// answers hold only for the default branch they were measured against, which is what
	// mergeCheckedAgainst records.
	readonly Dictionary<string, MergeState> mergeByBranchSha = [];
	CancellationTokenSource? rebaseMergedCts;
	CancellationTokenSource lifetimeCts = new();
	string? mergeCheckedAgainst;
	IReadOnlySet<string> mergedBranches = new HashSet<string>();
	// Which checkout has each branch, so a row can offer to open it - and so the reader can
	// see at a glance which branches are laid out on disk somewhere.
	IReadOnlyDictionary<string, string> worktreeByBranch = new Dictionary<string, string>();
	// How many commits each branch is ahead of the default base, read for all of them at once.
	IReadOnlyDictionary<string, int> aheadByBranch = new Dictionary<string, int>();
	string defaultBase = "origin/master";
	string defaultBranch = "master";

	public StartDocumentViewModel(ReviewWorkspace workspace)
	{
		this.workspace = workspace;
		Title = "Start";
		PrList = new PrListPaneViewModel(workspace);
		foreach (var label in new[] {
			"Diff and review state",
			"Semantics (head)",
			"Semantics (base, for removed code)",
			"Change map (symbol-level diff)",
			"CI checks",
			"Churn / hot spots",
			"Posted review comments",
			"Generated sources (builds both sides)",
		})
		{
			PrepareItems.Add(new PrepareItem(label));
		}
		PrList.Items.CollectionChanged += (_, _) => QueuePrItemsRefresh();
		FilterRecents();
		workspace.ReviewChanged += () => Dispatcher.UIThread.Post(UpdatePreparation);
		workspace.SemanticsChanged += () => Dispatcher.UIThread.Post(UpdatePreparation);
		workspace.ChangeMapChanged += () => Dispatcher.UIThread.Post(UpdatePreparation);
		workspace.ChecksLoaded += () => Dispatcher.UIThread.Post(UpdatePreparation);
		workspace.ChurnChanged += () => Dispatcher.UIThread.Post(UpdatePreparation);
		workspace.Comments.Changed += () => Dispatcher.UIThread.Post(UpdatePreparation);
		workspace.GeneratedSourcesChanged += () => Dispatcher.UIThread.Post(UpdatePreparation);
		workspace.StatusMessage += message => Dispatcher.UIThread.Post(() => State.Status = message);
		State.PropertyChanged += (_, e) => {
			switch (e.PropertyName)
			{
				case nameof(StartState.ShowStashes):
				case nameof(StartState.BranchFilter):
					AnnotateBranches();
					break;
				case nameof(StartState.RecentFilter):
					FilterRecents();
					break;
				case nameof(StartState.PrFilter):
					FilterPrs();
					break;
			}
		};
		// The grammar registry and the first run of a tokenizer cost about a quarter of a
		// second between them, and neither depends on which file is being read. Paid here,
		// off the UI thread while the start page waits for a click, rather than on the first
		// file of a review - where it lands on the UI thread, in front of the reader, next to
		// everything else opening a review is doing. C# because that is what the grammar of a
		// review here turns out to be; any other language pays its own load once.
		Task.Run(() => Editor.SyntaxPainter.For("warm.cs")?.Paint("class C { void M() { } }").Count())
			.HandleExceptions();
		// Without a repository neither list is shown, and reading them would only be git
		// failing a dozen times over to say what the page already says once.
		if (NoRepository is null)
		{
			LoadStartPageAsync(lifetimeCts.Token).HandleExceptions();
			PrList.LoadAsync(lifetimeCts.Token).HandleExceptions();
		}
	}

	/// <summary>Why the page has no repository to list anything of, or null when it has one.</summary>
	public string? NoRepository => workspace.NoRepository;

	public void Activate()
	{
		if (!lifetimeCts.IsCancellationRequested)
			return;
		lifetimeCts.Dispose();
		lifetimeCts = new CancellationTokenSource();
	}

	public void CancelBackgroundWork()
	{
		if (!lifetimeCts.IsCancellationRequested)
			lifetimeCts.Cancel();
		rebaseMergedCts?.Cancel();
		PrList.CancelBackgroundWork();
	}

	async Task LoadStartPageAsync(CancellationToken ct)
	{
		State.RefsLoading = true;
		try
		{
			// What is local first: a clone whose remote cannot be told still has branches to
			// list, and only the labels measured against the remote's default branch are lost.
			rawBranches = await workspace.Git.ListBranchesAsync(ct);
			rawStashes = await workspace.Git.ListStashesAsync(ct);
			worktreeByBranch = (await workspace.Git.ListWorktreesAsync(ct))
				.Where(w => w.Branch is not null)
				.ToDictionary(w => w.Branch!, w => w.Path, StringComparer.Ordinal);
			defaultBranch = await workspace.GetDefaultBranchAsync(ct);
			defaultBase = await workspace.GetDefaultBaseAsync(ct);
			mergedBranches = await workspace.Git.ListMergedBranchesAsync(defaultBase, ct);
			aheadByBranch = await workspace.Git.GetAheadCountsAsync(defaultBase, ct);
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (ToolFailedException ex)
		{
			// Not a repo, or no remote to ask about the default branch: saying why beats an
			// empty box, or a list whose labels are silently missing.
			State.RefsStatus = ExternalTool.Explain(ex);
		}
		finally
		{
			if (!ct.IsCancellationRequested)
				State.RefsLoading = false;
			// Both load paths ask, and both from the finally: the start page is exactly where a
			// reader lands after a rebase stopped on conflicts, and reading the refs is what
			// fails first in the clone that is in that state.
			if (!ct.IsCancellationRequested)
				await RefreshInProgressAsync(ct);
		}
		ct.ThrowIfCancellationRequested();
		AnnotateBranches();
	}

	/// <summary>Re-reads everything the page shows after it has been away. The pull requests
	/// are asked for again too: nothing tells this page that one was merged or opened while a
	/// review was in front of it. With no network the load reports why in the status line and
	/// leaves the list it had, which is the same thing it does at startup.</summary>
	public void Refresh()
	{
		Activate();
		ReloadRefs();
		PrList.LoadAsync(lifetimeCts.Token).HandleExceptions();
	}

	public void ReloadRefs() => ReloadRefsAsync().HandleExceptions();

	public void ReloadPullRequests()
	{
		Activate();
		PrList.LoadAsync(lifetimeCts.Token).HandleExceptions();
	}

	/// <summary>Re-reads branches and stashes after an operation changed them.</summary>
	async Task ReloadRefsAsync()
	{
		Activate();
		var ct = lifetimeCts.Token;
		State.RefsLoading = true;
		try
		{
			await ReloadRefsCoreAsync(ct);
		}
		finally
		{
			if (!ct.IsCancellationRequested)
				State.RefsLoading = false;
			// In the finally, not after the reload: reading the refs is what fails in a clone
			// with no remote, and a half-finished operation is exactly the thing still worth
			// reporting when the rest of the page could not be built.
			if (!ct.IsCancellationRequested)
				await RefreshInProgressAsync(ct);
		}
	}

	async Task ReloadRefsCoreAsync(CancellationToken ct)
	{
		rawBranches = await workspace.Git.ListBranchesAsync(ct);
		rawStashes = await workspace.Git.ListStashesAsync(ct);
		try
		{
			worktreeByBranch = (await workspace.Git.ListWorktreesAsync(ct))
				.Where(w => w.Branch is not null)
				.ToDictionary(w => w.Branch!, w => w.Path, StringComparer.Ordinal);
			// Asked again rather than kept from the first load: a remote that could not be told
			// then may have been configured since.
			defaultBase = await workspace.GetDefaultBaseAsync(ct);
			mergedBranches = await workspace.Git.ListMergedBranchesAsync(defaultBase, ct);
			aheadByBranch = await workspace.Git.GetAheadCountsAsync(defaultBase, ct);
			State.RefsStatus = "";
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (ToolFailedException ex)
		{
			// No remote, or the default base is not fetched: the labels stay off rather than
			// the whole list failing to reload, and the reason is shown above the list.
			State.RefsStatus = ExternalTool.Explain(ex);
		}
		ct.ThrowIfCancellationRequested();
		AnnotateBranches();
	}

	static IReadOnlyList<RecentRow> LoadRecents()
	{
		List<RecentRow> rows = [.. RecentRepos.Load().Select(path => new RecentRow(path))];
		foreach (var row in rows)
			row.LoadAsync().HandleExceptions();
		return rows;
	}

	void FilterRecents()
	{
		Recents.Clear();
		foreach (var row in rawRecents)
		{
			if (WordFilter.Matches(State.RecentFilter, row.Path))
				Recents.Add(row);
		}
	}

	void FilterPrs()
	{
		Prs.Clear();
		foreach (var pr in PrList.Items)
		{
			if (WordFilter.Matches(State.PrFilter, pr.NumberDisplay, pr.Title, pr.Author?.Login, pr.HeadRefName, pr.BaseRefName))
				Prs.Add(pr);
		}
	}

	/// <summary>Coalesce list changes into one UI pass for the dependent filtering and branch
	/// annotation.</summary>
	void QueuePrItemsRefresh()
	{
		if (prItemsRefreshQueued)
			return;
		prItemsRefreshQueued = true;
		Dispatcher.UIThread.Post(() => {
			prItemsRefreshQueued = false;
			State.PrColumnHeader = $"Pull Requests ({PrList.Items.Count})";
			FilterPrs();
			AnnotateBranches();
		});
	}

	void AnnotateBranches()
	{
		if (lifetimeCts.IsCancellationRequested)
			return;
		// Both counts stay visible whichever list is showing: the pair of options is the
		// column header, so it also reports what the other option holds.
		State.BranchesLabel = $"Branches ({rawBranches.Count})";
		State.StashesLabel = $"Stashes ({rawStashes.Count})";
		if (State.ShowStashes)
		{
			Branches.Clear();
			foreach (var stash in rawStashes)
			{
				if (WordFilter.Matches(State.BranchFilter, stash.Name, stash.Subject))
					Branches.Add(new BranchRow(stash, "", null, IsStash: true));
			}
			return;
		}
		// Only pull requests whose head branch is a branch of this repository: a fork's
		// "master" is named like the one checked out here and is a different branch, so
		// tagging that branch with the pull request would label - and then pull, and report
		// the sync state of - the wrong thing.
		var prsByBranch = PrList.Items
			.Where(p => !p.HeadIsFork)
			.GroupBy(p => p.HeadRefName, StringComparer.Ordinal)
			.ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
		Branches.Clear();
		var rows = new List<BranchRow>();
		foreach (var branch in rawBranches)
		{
			string tag = "";
			int? prNumber = null;
			BranchSync? sync = null;
			if (prsByBranch.TryGetValue(branch.Name, out var pr))
			{
				tag = $"PR #{pr.Number}";
				prNumber = pr.Number;
				sync = pr.HeadRefOid is { Length: > 0 } oid
					? string.Equals(oid, branch.Sha, StringComparison.OrdinalIgnoreCase)
						? BranchSync.InSync
						: syncByBranch.GetValueOrDefault(branch.Name, BranchSync.Unfetched)
					: null;
			}
			var merge = mergedBranches.Contains(branch.Name)
				? MergeState.Merged
				: mergeByBranchSha.GetValueOrDefault(branch.Sha, MergeState.Unknown);
			bool isDefault = string.Equals(branch.Name, defaultBranch, StringComparison.Ordinal);
			rows.Add(new BranchRow(branch, tag, prNumber, IsStash: false, sync, merge,
				IsDefault: isDefault,
				WorktreePath: worktreeByBranch.GetValueOrDefault(branch.Name),
				Commits: isDefault ? null : aheadByBranch.GetValueOrDefault(branch.Name)));
		}
		foreach (var row in rows.OrderBy(r => r.HasPrTag ? 0 : 1))
		{
			if (WordFilter.Matches(State.BranchFilter, row.Info.Name, row.Info.Subject, row.PrTag))
				Branches.Add(row);
		}
		var ct = lifetimeCts.Token;
		RefreshSyncStatesAsync(prsByBranch, ct).HandleExceptions();
		rebaseMergedCts?.Cancel();
		var rebaseCts = rebaseMergedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
		RefreshRebaseMergedAsync(Branches.ToList(), rebaseCts.Token).HandleExceptions();
	}

	/// <summary>
	/// Asks the more expensive question only of the branches the cheap one did not answer:
	/// whether a branch that is not an ancestor of the default branch nonetheless has all of
	/// its commits there as equivalent patches, which is what a rebase merge produces. One
	/// git call per visible branch, so it runs behind the list rather than delaying it, and the
	/// answer is cached against the branch tip. It is cancelled when the list changes or when a
	/// review starts, because then the start page is no longer what the reader is waiting on.
	/// </summary>
	async Task RefreshRebaseMergedAsync(IReadOnlyList<BranchRow> visibleRows, CancellationToken ct)
	{
		using var logTask = CliLog.BeginTask("detect rebase-merged branches");
		// The cached answers were measured against the default branch as it stood. When a
		// fetch moves it - which is the moment a branch becomes rebase-merged - every one of
		// them is about a history that no longer exists, so they all go.
		string? baseSha = await workspace.Git.TryRevParseAsync(defaultBase, ct);
		if (baseSha is null)
			return;
		if (!string.Equals(baseSha, mergeCheckedAgainst, StringComparison.Ordinal))
		{
			mergeByBranchSha.Clear();
			mergeCheckedAgainst = baseSha;
		}
		bool changed = false;
		foreach (var row in visibleRows)
		{
			ct.ThrowIfCancellationRequested();
			var branch = row.Info;
			if (mergedBranches.Contains(branch.Name)
				|| string.Equals(branch.Name, defaultBranch, StringComparison.Ordinal)
				|| mergeByBranchSha.ContainsKey(branch.Sha))
			{
				continue;
			}
			try
			{
				mergeByBranchSha[branch.Sha] = await workspace.Git.IsMergedByPatchAsync(branch.Name, defaultBase, ct)
					? MergeState.RebaseMerged
					: MergeState.Unknown;
				changed = true;
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (ToolFailedException)
			{
				// One unreadable branch does not stop the rest from being labelled.
			}
		}
		if (changed)
			AnnotateBranches();
	}

	/// <summary>Measures how far the branches that do not match their PR head have drifted.
	/// Only those need a git call, and only once each: a branch whose head equals the PR's
	/// is already known to be in sync.</summary>
	async Task RefreshSyncStatesAsync(Dictionary<string, PrSummary> prsByBranch, CancellationToken ct)
	{
		bool changed = false;
		foreach (var branch in rawBranches)
		{
			ct.ThrowIfCancellationRequested();
			if (!prsByBranch.TryGetValue(branch.Name, out var pr)
				|| pr.HeadRefOid is not { Length: > 0 } oid
				|| string.Equals(oid, branch.Sha, StringComparison.OrdinalIgnoreCase)
				|| syncByBranch.ContainsKey(branch.Name))
			{
				continue;
			}
			if (await workspace.Git.GetSyncStateAsync(branch.Sha, oid, ct) is { } sync)
			{
				syncByBranch[branch.Name] = sync;
				changed = true;
			}
		}
		ct.ThrowIfCancellationRequested();
		if (changed)
			AnnotateBranches();
	}

	public void OpenPr(PrSummary pr) => OpenPrNumber(pr.Number);

	public void OpenPrNumber(int number)
		=> OpenWithPreparation($"PR #{number}", () => workspace.OpenPrAsync(number));

	public void OpenBranch(BranchRow row)
	{
		// A stash reviews as the range from the commit it was taken on to the stash
		// commit itself, which is exactly the stashed change.
		var (baseRef, head) = row.IsStash
			? ($"{row.Info.Sha}^", row.Info.Sha)
			: (defaultBase, row.Info.Name);
		// A branch that has a pull request brings its description, threads, checks and reviewers
		// along, read against the local commits. Opening the same change from the pull request
		// list reads the pushed head instead - which is the difference between the two lists
		// once a branch has moved on from what was pushed.
		OpenWithPreparation(row.IsStash ? "the stash" : head,
			() => workspace.OpenLocalRangeAsync(baseRef, head, row.PrNumber));
	}

	/// <summary>Gives a stash a durable name by pointing a new branch at its commit. The
	/// stash stays in the stash list and no working tree is touched, so this is safe to
	/// do while the stash is still wanted where it is.</summary>
	public void CreateBranchFromStash(BranchRow row, string name)
	{
		if (!row.IsStash || string.IsNullOrWhiteSpace(name))
			return;
		CreateAsync().HandleExceptions();

		async Task CreateAsync()
		{
			try
			{
				await workspace.Git.CreateBranchAsync(name.Trim(), row.Info.Sha);
				await ReloadRefsAsync();
				State.Status = $"Created branch '{name.Trim()}' at {row.Info.Name} (the stash is unchanged).";
			}
			catch (ToolFailedException ex)
			{
				State.Status = $"Could not create the branch: {ExternalTool.Explain(ex)}";
			}
		}
	}

	/// <summary>Drops a stash entry after confirmation. Stash names shift after a drop, so the
	/// list is re-read immediately before anything else can act on the old names.</summary>
	public void DropStash(BranchRow row)
	{
		if (!row.IsStash)
			return;
		DropAsync().HandleExceptions();

		async Task DropAsync()
		{
			string stash = row.Info.Name;
			if (ReviewWorkspace.MainWindowOrNull() is { } owner)
			{
				bool drop = await new ConfirmWindow("Drop stash",
					$"Drop {stash}?\n\n{row.Info.Subject}\n\nThis removes the stash entry from the stash list.",
					"Drop stash").ShowDialog<bool>(owner);
				if (!drop)
				{
					State.Status = $"Drop of {stash} cancelled; nothing was removed.";
					return;
				}
			}
			try
			{
				await workspace.Git.DropStashAsync(stash);
				await ReloadRefsAsync();
				State.Status = $"Dropped {stash}.";
			}
			catch (ToolFailedException ex)
			{
				State.Status = $"Drop of {stash} failed; nothing was removed: {ExternalTool.Explain(ex)}";
			}
		}
	}

	/// <summary>Rebases a local branch onto the default base, in a throwaway worktree unless
	/// a checkout already has the branch. On conflict the branch is left untouched; on success
	/// the pre-rebase SHA is reported so the old state can be recovered.</summary>
	public void RebaseBranch(BranchRow row)
	{
		if (row.IsStash)
			return;
		RebaseAsync().HandleExceptions();

		async Task RebaseAsync()
		{
			State.Status = $"Rebasing {row.Info.Name} onto {defaultBase}...";
			// Progress marshals to the UI thread, and the phases matter here: the merge tool is
			// a window of its own that need not come to the front, so a rebase waiting on it is
			// indistinguishable from one that hung unless it says which it is.
			var phases = new Progress<string>(phase => State.Status = phase);
			using var busy = workspace.Busy.Begin($"Rebasing {row.Info.Name}", CancellationToken.None, out var ct);
			try
			{
				var result = await workspace.Git.RebaseBranchAsync(row.Info.Name, defaultBase, phases, ct);
				await ReloadRefsAsync();
				State.Status = result.Outcome == RebaseOutcome.Conflicted
					? $"Rebase of {row.Info.Name} stopped on conflicts the merge tool did not resolve. "
						+ $"It is still in progress in {result.WorkingDirectory} - finish it with "
						+ "`git rebase --continue` there, or undo it with `git rebase --abort`."
					: $"Rebased {row.Info.Name} onto {defaultBase}. Previous head was {result.Before[..9]} "
						+ $"(recover with: {result.RecoveryCommand(row.Info.Name)}).";
			}
			catch (RefusedException ex)
			{
				// Refused rather than attempted: something is already half-finished, and the
				// banner below is the way out of it. Caught before the failure it is a kind of,
				// because the two say different things to a reader.
				CliLog.WriteException("action", $"rebase of {row.Info.Name} was refused", ex);
				State.Status = ex.Message;
			}
			catch (ToolFailedException ex)
			{
				CliLog.WriteException("action", $"rebase of {row.Info.Name} failed", ex);
				State.Status = $"Rebase of {row.Info.Name} failed, branch left unchanged: {ExternalTool.Explain(ex)}";
			}
			catch (OperationCanceledException)
			{
				// The usual reason is a merge tool that never came to the front. Whether
				// anything is left half-done is what the refresh below finds out and shows.
				State.Status = $"Rebase of {row.Info.Name} stopped; the branch was not moved.";
			}
			finally
			{
				// Whatever happened, ask again what git is in the middle of. A rebase that
				// failed is the likeliest way to end up with something half-finished, so
				// refreshing only after one that worked hid the Abort button exactly when it
				// was the thing to press.
				await RefreshInProgressAsync();
			}
		}
	}

	/// <summary>Updates every remote-tracking ref, then re-reads the lists. Sync states are
	/// measured against commits that have to be present locally, so the ones showing as
	/// "differs" resolve into real ahead/behind counts once this has run.</summary>
	public void Fetch()
	{
		FetchAsync().HandleExceptions();

		async Task FetchAsync()
		{
			State.Status = "Fetching...";
			using var busy = workspace.Busy.Begin("Fetching", CancellationToken.None, out var ct);
			try
			{
				string remote = await workspace.Git.GetRemoteAsync(ct);
				State.Status = $"Fetching from {remote}...";
				await workspace.Git.FetchAsync(ct);
				syncByBranch.Clear();
				await ReloadRefsAsync();
				await PrList.LoadAsync(lifetimeCts.Token);
				State.Status = $"Fetched from {remote}.";
			}
			catch (ToolFailedException ex)
			{
				State.Status = $"Fetch failed: {ExternalTool.Explain(ex)}";
			}
			catch (OperationCanceledException)
			{
				State.Status = "Fetch stopped before it finished.";
			}
		}
	}

	/// <summary>Brings the remote's copy of a branch in: creates it locally when it is not there
	/// yet, fast-forwards it when it is behind. Diverged branches are left alone - that is
	/// what the rebase command is for.</summary>
	/// <summary>Pulls the branch a pull request is from. A fork's branch is not on the remote,
	/// and a local branch of that name is somebody else's branch entirely.</summary>
	public void PullPrBranch(PrSummary pr)
	{
		if (pr.HeadIsFork)
		{
			State.Status = $"#{pr.Number} is from a fork; {pr.HeadRefName} is not a branch of "
				+ "this repository. Open it for review instead.";
			return;
		}
		PullBranch(pr.HeadRefName);
	}

	public void PullBranch(string branch)
	{
		PullAsync().HandleExceptions();

		async Task PullAsync()
		{
			State.Status = $"Pulling {branch}...";
			using var busy = workspace.Busy.Begin($"Pulling {branch}", CancellationToken.None, out var ct);
			try
			{
				string remote = await workspace.Git.GetRemoteAsync(ct);
				State.Status = $"Pulling {branch} from {remote}...";
				var result = await workspace.Git.PullBranchAsync(branch, ct);
				syncByBranch.Remove(branch);
				await ReloadRefsAsync();
				State.Status = result.Outcome switch {
					PullOutcome.Created => $"Created {branch} at {remote}'s {result.Sha[..9]}.",
					PullOutcome.FastForwarded => $"Fast-forwarded {branch} to {result.Sha[..9]}.",
					PullOutcome.AlreadyUpToDate => $"{branch} is already up to date.",
					_ => $"{branch} has diverged from {remote}'s copy - nothing changed. "
						+ "Rebase it instead, or reset it if the local commits are expendable.",
				};
			}
			catch (ToolFailedException ex)
			{
				State.Status = $"Pull of {branch} failed, branch left unchanged: {ExternalTool.Explain(ex)}";
			}
			catch (OperationCanceledException)
			{
				State.Status = $"Pull of {branch} stopped, branch left unchanged.";
			}
		}
	}

	/// <summary>
	/// Puts a pull request in the merge queue straight from the list, without opening it for
	/// review. The queue pane does the work and is brought to the front to do it: everything
	/// that happens next - what GitHub says the head is, whose turn it is, why one was passed
	/// over - is written there, and a start page reporting a one-line summary of it would be a
	/// second account of the same thing.
	///
	/// Merge method and delete-branch are the remembered ones, the same two the pane's own
	/// button uses. Choosing them per pull request is what the review document is for.
	/// </summary>
	public void EnqueuePr(PrSummary pr)
	{
		if (workspace.Factory?.Pane<MergeQueuePaneViewModel>("MergeQueue") is not { } queue)
		{
			State.Status = "This window has no merge queue pane.";
			return;
		}
		workspace.Factory.ShowPane("MergeQueue");
		State.Status = $"Queueing #{pr.Number} - the Merge Queue pane has it.";
		queue.EnqueueAsync(pr.Number, pr.Title, MergeMethodPreference.Load(), DeleteBranchPreference.Load())
			.HandleExceptions();
	}

	/// <summary>
	/// Takes a pull request out of draft from the start page, without opening it. Refreshes the
	/// list afterwards, because whether it is a draft is the thing the row just changed.
	/// </summary>
	public void MarkReadyForReview(PrSummary pr)
	{
		ReadyAsync().HandleExceptions();

		async Task ReadyAsync()
		{
			State.Status = $"Marking #{pr.Number} ready for review...";
			try
			{
				await workspace.Host.MarkReadyForReviewAsync(pr.Number);
				CliLog.Write("action", $"marked #{pr.Number} ready for review");
				State.Status = $"#{pr.Number} is ready for review.";
				await PrList.LoadAsync(lifetimeCts.Token);
			}
			catch (ToolFailedException ex)
			{
				State.Status = $"Could not mark #{pr.Number} ready: {ExternalTool.Explain(ex)}";
			}
		}
	}

	/// <summary>
	/// Abandons whatever git has half-finished, wherever it is. Asks first: a conflicted rebase
	/// holds the resolutions already made in it, and they go with it.
	/// </summary>
	public void AbortInProgress()
	{
		AbortAsync().HandleExceptions();

		async Task AbortAsync()
		{
			var pending = await workspace.Git.ListInProgressAsync();
			if (pending.Count == 0)
			{
				State.Status = "Nothing is half-finished.";
				await RefreshInProgressAsync();
				return;
			}
			if (ReviewWorkspace.MainWindowOrNull() is { } owner)
			{
				bool go = await new ConfirmWindow("Abandon what git is in the middle of",
					string.Join("\n\n", pending.Select(o => o.Describe))
						+ "\n\nAnything already resolved in it is discarded. The branches themselves "
						+ "go back to where they were before the operation started.",
					pending.Count == 1 ? "Abandon it" : $"Abandon all {pending.Count}")
					.ShowDialog<bool>(owner);
				if (!go)
					return;
			}
			var done = new List<string>();
			foreach (var operation in pending)
			{
				try
				{
					await workspace.Git.AbortAsync(operation);
					CliLog.Write("action", $"aborted: {operation.AbortCommand} in {operation.WorkingDirectory}");
					done.Add(operation.AbortCommand);
				}
				catch (ToolFailedException ex)
				{
					State.Status = $"Could not abandon it: {ExternalTool.Explain(ex)}";
					await RefreshInProgressAsync();
					return;
				}
			}
			await ReloadRefsAsync();
			State.Status = $"Abandoned {done.Count} operation(s): {string.Join(", ", done)}.";
		}
	}

	/// <summary>Whether anything is half-finished, and which ways out of it are open.</summary>
	public async Task RefreshInProgressAsync(CancellationToken ct = default)
	{
		try
		{
			var pending = await workspace.Git.ListInProgressAsync(ct);
			ct.ThrowIfCancellationRequested();
			State.InProgress = pending.Count switch {
				0 => "",
				1 => pending[0].Headline,
				_ => $"{pending[0].Headline} (and {pending.Count - 1} more)",
			};
			State.InProgressWhere = pending.Count == 0 ? "" : "in " + pending[0].Where;
			State.InProgressConflicted = pending.Any(o => o.Unmerged > 0);
			State.InProgressDetail = string.Join("\n", pending.Select(o => o.Describe));
			// The buttons act on the first, which is the one the line describes.
			var first = pending.FirstOrDefault();
			State.CanResolve = first?.CanResolve ?? false;
			State.CanContinue = first?.CanContinue ?? false;
			State.CanSkip = first?.CanSkip ?? false;
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (ToolFailedException)
		{
			State.InProgress = State.InProgressWhere = State.InProgressDetail = "";
			State.InProgressConflicted = false;
			State.CanResolve = State.CanContinue = State.CanSkip = false;
		}
	}

	/// <summary>Opens the merge tool on what is still conflicted. Named for what the reader
	/// wants rather than for the command, and reported while it runs because the tool is a
	/// window of its own that need not come to the front.</summary>
	public void ResolveInProgress()
		=> StepAsync("Resolve", (git, op) => git.RunMergeToolAsync(op),
			op => $"Waiting for the merge tool on {op.Unmerged} conflicted file(s). "
				+ "It opens as a separate window and may not come to the front.");

	public void ContinueInProgress()
		=> StepAsync("Continue", (git, op) => git.ContinueAsync(op),
			op => $"Continuing the {op.Kind.ToString().ToLowerInvariant()}...");

	public void SkipInProgress()
	{
		AskThenSkipAsync().HandleExceptions();

		async Task AskThenSkipAsync()
		{
			// Skipping drops the commit it stopped on, which is the one destructive way out
			// that does not look destructive: the operation carries on and nothing says a
			// change went missing.
			if (ReviewWorkspace.MainWindowOrNull() is { } owner
				&& (await workspace.Git.ListInProgressAsync()).FirstOrDefault() is { } operation)
			{
				bool go = await new ConfirmWindow("Skip this step",
					$"The step the {operation.Kind.ToString().ToLowerInvariant()} stopped on is "
						+ "dropped, and what it changed is not applied. The rest carries on.\n\n"
						+ "This cannot be undone from here.",
					"Skip it").ShowDialog<bool>(owner);
				if (!go)
					return;
			}
			StepAsync("Skip", (git, op) => git.SkipAsync(op),
				op => $"Skipping this step of the {op.Kind.ToString().ToLowerInvariant()}...");
		}
	}

	void StepAsync(string what, Func<GitService, InProgressOperation, Task> step, Func<InProgressOperation, string> saying)
	{
		RunAsync().HandleExceptions();

		async Task RunAsync()
		{
			var pending = await workspace.Git.ListInProgressAsync();
			if (pending.FirstOrDefault() is not { } operation)
			{
				State.Status = "Nothing is half-finished.";
				await RefreshInProgressAsync();
				return;
			}
			State.Status = saying(operation);
			using var busy = workspace.Busy.Begin(what);
			try
			{
				await step(workspace.Git, operation);
				CliLog.Write("action", $"{what.ToLowerInvariant()} in {operation.WorkingDirectory}");
				await ReloadRefsAsync();
				State.Status = (await workspace.Git.ListInProgressAsync()).Count == 0
					? $"The {operation.Kind.ToString().ToLowerInvariant()} of "
						+ $"{operation.Branch ?? "it"} finished."
					: State.InProgress;
			}
			catch (ToolFailedException ex)
			{
				State.Status = $"{what} failed: {ExternalTool.Explain(ex)}";
				await RefreshInProgressAsync();
			}
		}
	}

	public void PullBranchRow(BranchRow row)
	{
		if (!row.IsStash)
			PullBranch(row.Info.Name);
	}

	/// <summary>Pushes a branch to the remote, replacing the remote's copy with --force-with-lease
	/// when the two have diverged, which is what a rebase leaves behind.</summary>
	public void PushBranch(string branch)
	{
		PushAsync().HandleExceptions();

		async Task PushAsync()
		{
			State.Status = $"Pushing {branch}...";
			string remote = "the remote";
			using var busy = workspace.Busy.Begin($"Pushing {branch}", CancellationToken.None, out var ct);
			try
			{
				remote = await workspace.Git.GetRemoteAsync(ct);
				State.Status = $"Pushing {branch} to {remote}...";
				var result = await workspace.Git.PushBranchAsync(branch, ct);
				syncByBranch.Remove(branch);
				await ReloadRefsAsync();
				// What a row says about a branch and its pull request is measured against the
				// head GitHub reported when the list was read. A push is what moves that head,
				// so the row would go on reporting the drift it just resolved until something
				// else happened to re-read the list.
				await PrList.LoadAsync(lifetimeCts.Token);
				State.Status = result.Outcome switch {
					PushOutcome.Created => $"Pushed {branch} to {remote}, which did not have it before.",
					PushOutcome.Pushed => $"Pushed {branch} to {remote} ({result.Sha[..9]}).",
					PushOutcome.ForcePushed => $"Force-pushed {branch} to {remote} ({result.Sha[..9]}); "
						+ $"the branches had diverged, so {remote}'s copy was replaced.",
					_ => $"{remote} is already at {branch} ({result.Sha[..9]}).",
				};
			}
			catch (ToolFailedException ex)
			{
				State.Status = $"Push of {branch} failed, {remote} unchanged: {ExternalTool.Explain(ex)}";
			}
			catch (OperationCanceledException)
			{
				// Stopping the push stops this side of it. A remote that had already been sent
				// everything may still have taken it, and only asking it says which.
				State.Status = $"Push of {branch} stopped before {remote} answered. Fetch to see whether it arrived.";
			}
		}
	}

	public void PushBranchRow(BranchRow row)
	{
		if (!row.IsStash)
			PushBranch(row.Info.Name);
	}

	/// <summary>Opens the checkout that has this branch in the desktop's file manager.</summary>
	public void OpenWorktree(BranchRow row)
	{
		if (row.WorktreePath is { } path)
			workspace.OpenUrlAsync(path).HandleExceptions();
	}

	/// <summary>
	/// Deletes every local branch that is already in the default branch, after saying which.
	/// Git has the last word on each one: they go with `git branch -d`, which keeps a branch
	/// it does not consider merged, and the ones it kept are reported with its reason.
	///
	/// Left out before git is asked: the default branch itself, which -d would happily delete
	/// from a checkout that contains it, and a branch some checkout holds, which it never
	/// would. A rebase-merged branch is left out too - its commits are not in the default
	/// branch, only their patches are, and that is exactly what -d refuses.
	/// </summary>
	public async Task DeleteMergedBranchesAsync()
	{
		await ReloadRefsAsync();
		// What the merged set is read against could not be found - no remote, or its default
		// branch not fetched. "Nothing is merged" would be a guess presented as a finding.
		if (State.RefsStatus is { Length: > 0 } unknown)
		{
			workspace.PostStatus($"Cannot tell which branches are merged: {unknown}");
			return;
		}
		var merged = rawBranches.Select(b => b.Name)
			.Where(name => mergedBranches.Contains(name) && name != defaultBranch)
			.ToList();
		var candidates = merged.Where(name => !worktreeByBranch.ContainsKey(name)).ToList();
		int held = merged.Count - candidates.Count;
		string heldNote = held == 0 ? ""
			: $" {held} more {(held == 1 ? "is" : "are")} merged but checked out, and {(held == 1 ? "stays" : "stay")}.";
		if (candidates.Count == 0)
		{
			workspace.PostStatus($"No local branch is merged into {defaultBranch} and free to delete.{heldNote}");
			return;
		}
		string count = candidates.Count == 1 ? "1 branch" : $"{candidates.Count} branches";
		if (ReviewWorkspace.MainWindowOrNull() is { } owner)
		{
			const int Shown = 20;
			string list = string.Join("\n", candidates.Take(Shown).Select(name => "    " + name))
				+ (candidates.Count > Shown ? $"\n    ... and {candidates.Count - Shown} more" : "");
			bool go = await new ConfirmWindow("Delete merged branches",
				$"{count} already in {defaultBranch} would be deleted here, not on the remote:\n\n{list}\n\n"
					+ "Each goes with `git branch -d`, so git keeps any it does not consider merged, "
					+ $"and those are reported.{heldNote}",
				$"Delete {count}").ShowDialog<bool>(owner);
			if (!go)
				return;
		}
		IReadOnlyList<SafeBranchDeletion> results;
		using (workspace.Busy.Begin($"Deleting {count}", lifetimeCts.Token, out var ct))
			results = await workspace.Git.DeleteBranchesIfMergedAsync(candidates, ct);
		await ReloadRefsAsync();
		workspace.PostStatus(DescribeBulkDeletion(results, candidates.Count) + heldNote);
	}

	/// <summary>Which of the possible outcomes occurred: all gone, some kept by git and why,
	/// or stopped part-way.</summary>
	static string DescribeBulkDeletion(IReadOnlyList<SafeBranchDeletion> results, int asked)
	{
		int deleted = results.Count(r => r.Deleted);
		var kept = results.Where(r => !r.Deleted).ToList();
		string text = $"Deleted {deleted} merged {(deleted == 1 ? "branch" : "branches")}.";
		if (kept.Count > 0)
			text += $" Git kept {kept.Count}: " + string.Join("; ", kept.Select(r => $"{r.Branch} ({r.Refusal})")) + ".";
		if (results.Count < asked)
			text += $" Stopped before the other {asked - results.Count}.";
		return text;
	}

	/// <summary>Deletes a branch that is already in the default branch. Offered only for
	/// those, so there is nothing to lose; the commit it pointed at is reported anyway,
	/// since that is all it takes to put the branch back.</summary>
	public void DeleteBranchRow(BranchRow row)
	{
		if (!row.ShowMerge)
			return;
		DeleteAsync().HandleExceptions();

		async Task DeleteAsync()
		{
			string branch = row.Info.Name;
			BranchDeletion deletion;
			// No Cancel: a worktree that goes with the branch is deleted whole or not at all.
			using var busy = workspace.Busy.Begin($"Deleting {branch}");
			try
			{
				deletion = await workspace.Git.DeleteBranchAsync(branch);
			}
			catch (DirtyWorktreeException ex)
			{
				CliLog.WriteException("action", $"deleting {branch} stopped by a dirty worktree", ex);
				if (ReviewWorkspace.MainWindowOrNull() is not { } owner)
				{
					State.Status = $"Delete of {branch} stopped: {ex.Message}";
					return;
				}
				// The question first and the files last, so the listing sits directly under the
				// sentence that introduces it.
				var choice = await new ConfirmWindow("Delete branch with dirty worktree",
					$"Delete the worktree for {branch} and discard the files below, or keep the worktree by "
					+ "committing its current contents and switching it to detached HEAD before deleting "
					+ $"the branch?\n\n{ex.Path} contains modified or untracked files:",
					"Keep worktree", DirtyWorktreeDisposition.KeepDetachedCommit,
					"Delete worktree", DirtyWorktreeDisposition.Delete)
					.WithDetails(ex.Status)
					.WithAction("Open worktree", () => workspace.OpenUrlAsync(ex.Path).HandleExceptions())
					.ShowDialog<DirtyWorktreeDisposition?>(owner);
				if (choice is null or DirtyWorktreeDisposition.Refuse)
				{
					State.Status = $"Delete of {branch} cancelled; nothing was removed.";
					return;
				}
				try
				{
					deletion = await workspace.Git.DeleteBranchAsync(branch, choice.Value);
				}
				catch (ToolFailedException retryEx)
				{
					CliLog.WriteException("action", $"deleting {branch} failed on retry", retryEx);
					State.Status = $"Delete of {branch} failed; the branch was not removed: {ExternalTool.Explain(retryEx)}";
					return;
				}
			}
			catch (ToolFailedException ex)
			{
				// Only the deletion itself is caught here. Reporting a failure for anything
				// that goes wrong afterwards would claim the branch is still there when it
				// is not - and a worktree with uncommitted work lands in this branch too,
				// which is the case where being told nothing happened matters most.
				CliLog.WriteException("action", $"deleting {branch} failed", ex);
				State.Status = $"Delete of {branch} failed, nothing was removed: {ex.Message}";
				return;
			}
			mergeByBranchSha.Remove(deletion.Sha);
			await ReloadRefsAsync();
			// The command comes before the paths: the line shows two rows, and a long path would
			// push whatever follows it out of sight.
			State.Status = $"Deleted {branch} (restore with: git branch {branch} {deletion.Sha[..9]}), which was {row.MergeText}"
				+ (deletion.RemovedWorktree is { } path ? $", and its worktree {path}" : "")
				+ (deletion.KeptWorktree is { } kept && deletion.DetachedCommit is { } commit
					? $", and kept its worktree {kept} at detached commit {commit[..9]}"
					: "")
				+ ".";
		}
	}

	/// <summary>Rebases a PR branch onto its target, server-side via the GitHub API.</summary>
	public void RebasePr(BranchRow row)
	{
		if (row.PrNumber is { } number)
			workspace.RebasePrAsync(number).HandleExceptions();
	}

	public void OpenRecent(string path) => App.OpenRepositoryAsync(path).HandleExceptions();

	/// <summary>Takes a repository off the list. Only the list changes; opening the repository
	/// again puts it back.</summary>
	public void RemoveRecent(string path)
	{
		try
		{
			RecentRepos.Remove(path);
			State.Status = $"Removed {path} from the list of repositories. The folder itself is untouched.";
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			State.Status = $"Could not remove {path} from the list of repositories: {ex.Message}";
		}
		// Read back rather than edited in memory, so the list shows what the file holds
		// whichever way the write went.
		rawRecents = LoadRecents();
		FilterRecents();
	}

	public void OpenPrOnHost(PrSummary pr)
		=> workspace.OpenPrOnHostAsync(pr.Number).HandleExceptions();

	public void OpenBranchPrOnHost(BranchRow row)
	{
		if (row.PrNumber is { } number)
			workspace.OpenPrOnHostAsync(number).HandleExceptions();
	}

	void BeginPreparation()
	{
		CancelBackgroundWork();
		openOverviewWhenReady = true;
		State.PrepareError = "";
		State.IsPreparing = true;
		UpdatePreparation();
	}

	/// <summary>
	/// Opens a review behind the preparation overlay, and owns what the overlay does when the
	/// open fails: it says why and waits to be dismissed. The overlay covers the window and
	/// only a finished open takes it down, so a failure that went to the log alone left the
	/// reader behind a spinner that would never stop.
	/// </summary>
	void OpenWithPreparation(string what, Func<Task> open)
	{
		int attempt = ++openAttempt;
		BeginPreparation();
		RunAsync().HandleExceptions();

		async Task RunAsync()
		{
			try
			{
				await open();
			}
			catch (OperationCanceledException)
			{
				// Cancelled by a later open, whose overlay this now is, or by the workspace
				// going away. Only in the second case is there an overlay left to take down.
				if (attempt == openAttempt)
				{
					Activate();
					State.IsPreparing = false;
					State.Status = $"Stopped opening {what}.";
				}
			}
			catch (Exception ex)
			{
				CliLog.WriteException("error", $"open of {what} failed", ex);
				if (attempt != openAttempt)
					return;
				Activate();
				openOverviewWhenReady = false;
				string reason = ex is ToolFailedException failure ? ExternalTool.Explain(failure) : ex.Message;
				State.PrepareErrorTitle = OpenFailedTitle;
				State.PrepareError = $"Could not open {what}: {reason}";
				State.Status = State.PrepareError;
				// The error is drawn inside the preparation overlay, which is visible only while
				// this is true. Usually it still is; "Continue now" pressed before the failure
				// arrived has cleared it, and the reason would be set with nothing showing it.
				State.IsPreparing = true;
			}
		}
	}

	public const string OpenFailedTitle = "The review could not be opened";

	/// <summary>
	/// Puts a failure over the window with its reason, until it is dismissed. For what ends a
	/// review or keeps one from starting: a line in the log, or a status text the next message
	/// replaces, leaves the reader looking at a start page with no idea why they are on it.
	/// </summary>
	public void ShowFailure(string title, string message)
	{
		State.PrepareErrorTitle = title;
		State.PrepareError = message;
		State.Status = message;
		State.IsPreparing = true;
	}

	/// <summary>Takes down the overlay a failed open left its reason on.</summary>
	public void DismissPrepareError()
	{
		State.PrepareError = "";
		State.IsPreparing = false;
	}

	public void ContinueNow()
	{
		openOverviewWhenReady = false;
		State.IsPreparing = false;
		if (workspace.HeadSha is not null)
			workspace.OpenOverview();
	}

	static (string Status, bool Done) SemanticStatus(ISemanticProvider? sem)
		=> sem?.State switch {
			SemanticState.Restoring => ("restoring packages...", false),
			SemanticState.Loading => ("loading solution...", false),
			SemanticState.Ready => ("ready", true),
			SemanticState.SyntaxOnly => ("syntax-only fallback", true),
			SemanticState.Failed => ("FAILED (see load log)", true),
			_ => ("waiting", false),
		};

	/// <summary>
	/// The primary provider's line, with a word about the other languages' servers when there
	/// are any. A review of a repository with Python in it is not ready because C# is: the
	/// line says which of them is still coming up.
	/// </summary>
	(string Status, bool Done) WithOtherLanguages((string Status, bool Done) primary, bool oldSide)
	{
		var others = workspace.OtherLanguageProviders(oldSide).ToList();
		if (others.Count == 0)
			return primary;
		var pending = others.Where(p => SemanticStatus(p.Provider) is { Done: false }).ToList();
		string names = string.Join(", ", others.Select(p => p.Name).Distinct());
		return pending.Count == 0
			? ($"{primary.Status}, {names} ready", primary.Done)
			: ($"{primary.Status}, {string.Join(", ", pending.Select(p => p.Name))} starting...", false);
	}

	void UpdatePreparation()
	{
		bool reviewOpen = workspace.HeadSha is not null;
		Set(0, reviewOpen ? ($"{workspace.Files.Count} changed file(s)", true) : ("waiting", false));
		Set(1, WithOtherLanguages(SemanticStatus(workspace.Semantics), oldSide: false));
		Set(2, WithOtherLanguages(SemanticStatus(workspace.BaseSemantics), oldSide: true));
		Set(3, workspace.ChangeMapComputed
			? ($"{workspace.ChangeMap.Count} member(s)", true)
			: workspace.Semantics is { State: SemanticState.Failed }
				? ("unavailable (semantics failed)", true)
				: ("waiting for semantics...", false));
		Set(4, workspace.Checks is { } checks ? ($"{checks.Count} check(s)", true)
			: workspace.CurrentPr is null && reviewOpen ? ("local review - none", true)
			: ("loading...", false));
		Set(5, workspace.ChurnByFile is not null ? ("done", true) : ("computing...", false));
		Set(6, !reviewOpen ? ("waiting", false)
			: workspace.Comments.Loaded ? ($"{workspace.Comments.Posted.Count} comment(s)", true)
			: ("loading...", false));
		Set(7, (workspace.GeneratedSourcesStatus, workspace.GeneratedSourcesDone));

		// The diff is the only thing a review cannot start without: it is what the reader
		// reads. Semantics, the change map, CI, churn and comments all arrive into a window
		// that is already being used, and the commands that need them stay disabled until
		// they do - which beats a minute of watching a checklist fill in.
		bool ready = reviewOpen;
		if (ready && openOverviewWhenReady && State.IsPreparing)
		{
			openOverviewWhenReady = false;
			State.IsPreparing = false;
			workspace.OpenOverview();
		}

		void Set(int index, (string Status, bool Done) value)
		{
			PrepareItems[index].Status = value.Status;
			PrepareItems[index].Done = value.Done;
		}
	}
}
