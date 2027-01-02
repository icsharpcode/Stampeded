using Dock.Model.Mvvm.Controls;

using Stampeded.Core.Decompilation;
using Stampeded.Core.Diff;
using Stampeded.Core.Git;
using Stampeded.Core.PullRequests;
using Stampeded.Core.MergeQueue;
using Stampeded.Core.Infra;
using Stampeded.Core.Lsp;
using Stampeded.Core.Review;
using Stampeded.Core.Roslyn;
using Stampeded.Core.Testing;
using Stampeded.Documents;
using Stampeded.Navigation;

namespace Stampeded;

/// <summary>Somewhere the reader has been: a document, a line of the blob it shows, which side
/// that line belongs to, and what was being read at the time - the whole change, one commit of
/// the series, or the work since the last pass. Without the scope, coming back lands on the
/// right file of the wrong diff.</summary>
sealed record NavEntry(string DockableId, int BlobLine, bool OldSide, string? Scope = null)
	: IEquatable<NavEntry?>;

public sealed record ReferenceItem(string RelPath, int Line, string Preview, bool InChangedLine, bool OldSide);

/// <summary>
/// The open review session: which PR, its base/head SHAs, its file diffs, the semantic
/// workspace over the head worktree, and the review-progress store. Orchestrates git/gh
/// access, document opening and cross-document navigation.
/// </summary>
public sealed class ReviewWorkspace(string repoPath, IPullRequestHost host)
{
	public string RepoPath { get; } = repoPath;

	/// <summary>Why there is no repository under this workspace, when the app was started
	/// outside one; null in every other case. <see cref="RepoPath"/> is then only the folder
	/// the app was started in, and the start page shows this instead of its lists.</summary>
	public string? NoRepository { get; init; }

	public GitService Git { get; } = new(repoPath) { IgnoreWhitespace = IgnoreWhitespacePreference.Enabled };

	/// <summary>Whichever host this repository's pull requests live on, decided once from
	/// its remote's URL. Nothing above here knows which one answered.</summary>
	public IPullRequestHost Host { get; } = host;

	/// <summary>The host's name, for the headers and tooltips that say whose pull request it is.</summary>
	public string HostName => Host.Name;

	public WorktreeManager Worktrees { get; } = new(repoPath);

	/// <summary>The merge queue this repository's readers share, wherever they are.</summary>
	public MergeQueueService MergeQueue { get; } = new(new GitService(repoPath), host);

	/// <summary>File content at any revision, without a checkout: what the base side of a
	/// review is read from.</summary>
	public GitBlobReader Blobs { get; } = new(repoPath);
	public ReviewStateStore Store { get; } = new();
	public BusyTracker Busy { get; } = new();

	/// <summary>The review's comments, drafted and posted, and which part of the change is
	/// being read. Not field initializers: both are given this workspace, which an initializer
	/// cannot name.</summary>
	ReviewComments? comments;
	public ReviewComments Comments => comments ??= new(this);

	ReviewScopes? scopes;
	public ReviewScopes Scopes => scopes ??= new(this);

	// Set by MainViewModel once the layout exists.
	public Docking.StampededDockFactory? Factory { get; set; }
	public DocumentDock? Documents { get; set; }

	public PrDetail? CurrentPr { get; private set; }

	/// <summary>Where "#1234" in any text of this review points; null off the host.</summary>
	public string? IssueUrlPrefix { get; private set; }

	/// <summary>The refs a local range review was opened with, null for a pull request one.
	/// Worth keeping apart from <see cref="BaseSha"/>: that is their merge base, the commit
	/// the diff is really against, which is not what the user typed.</summary>
	public (string Base, string Head)? LocalRange { get; private set; }

	/// <summary>What the change on screen is diffed against. A commit, except in the
	/// since-last-pass scope, where it is the tree that scope replayed the read work onto -
	/// there is no commit whose diff to the head is the author's own edits. Reading a blob out
	/// of it works either way; anything that wants history or a checkout - blame, a worktree -
	/// has to ask <see cref="ReviewScopes.InSinceLastPass"/> first, because git answers a tree
	/// with "Non commit" and "invalid reference".</summary>
	public string? BaseSha { get; private set; }
	public string? HeadSha { get; private set; }
	public IReadOnlyList<FileDiff> Files { get; private set; } = [];
	public ISemanticProvider? Semantics { get; private set; }
	public ISemanticProvider? BaseSemantics { get; private set; }

	/// <summary>Per worktree-relative file: line -> hit count, from the last coverage run.</summary>
	public IReadOnlyDictionary<string, IReadOnlyDictionary<int, int>>? Coverage { get; private set; }

	/// <summary>Latest CI check runs, published by the Checks pane for the guide.</summary>
	public IReadOnlyList<CheckRun>? Checks { get; private set; }

	public void SetChecks(IReadOnlyList<CheckRun> checks)
	{
		Checks = checks;
		if (snapshot is { } current && checks is not null)
			KeepSnapshot(current with { Checks = checks });
		ChecksLoaded?.Invoke();
	}

	/// <summary>Where each reviewer stands, or null before the answer has arrived (and for a
	/// local review, which has no reviewers).</summary>
	public IReadOnlyList<ReviewVerdict>? Reviewers { get; private set; }

	public event Action? ReviewersChanged;

	async Task LoadReviewersAsync(int number, CancellationToken ct)
	{
		try
		{
			Reviewers = ReviewVerdicts.Latest(await Host.GetReviewsAsync(number, ct));
		}
		catch (ToolFailedException ex)
		{
			// Who has approved is worth knowing, and not knowing it is worth saying: an empty
			// list would read as nobody having reviewed.
			CliLog.WriteException("host", "reviews unavailable", ex);
			Reviewers = null;
		}
		ReviewersChanged?.Invoke();
	}

	/// <summary>Set by the guide pane: whether approval should be allowed right now.</summary>
	public Func<(bool Ok, string Detail)>? ApprovalGate { get; set; }

	public (int Uncovered, int Measured) UncoveredAddedForFile(string path)
		=> Coverage is { } coverage && coverage.TryGetValue(path, out var hits)
			? CountUncovered(changed.Added(path), hits)
			: (0, 0);

	public bool IsUncoveredAdded(string path, int newLine)
		=> changed.IsAdded(path, newLine)
			&& Coverage is { } coverage && coverage.TryGetValue(path, out var hits)
			&& hits.TryGetValue(newLine, out int h) && h == 0;

	/// <summary>How many of the given lines the run never executed, out of those it measured
	/// at all. A line the report does not mention carries no instructions, so it is neither
	/// covered nor uncovered and counts as neither.</summary>
	static (int Uncovered, int Measured) CountUncovered(
		IEnumerable<int> lines, IReadOnlyDictionary<int, int> hits)
	{
		int uncovered = 0, measured = 0;
		foreach (int line in lines)
		{
			if (!hits.TryGetValue(line, out int count))
				continue;
			measured++;
			if (count == 0)
				uncovered++;
		}
		return (uncovered, measured);
	}

	/// <summary>
	/// The decompiler test cases this change touches, by the name their fixtures are built
	/// under - which is also the name of the test method that runs each one. Empty for a
	/// repository without that layout.
	/// </summary>
	public IReadOnlyList<string> AffectedFixtureNames
		=> [.. FixtureAssemblies.AffectedFixtures(Files.Select(f => f.Path))
			.Select(fixture => fixture.Name)
			.Distinct(StringComparer.Ordinal)];

	/// <summary>
	/// The tests worth running for this change, as names a test filter can match.
	///
	/// Two ways of arriving at them, and the first is not a guess. A changed decompiler test
	/// case is answered by name: the suite compiles the file and runs a test called after it,
	/// so the file says which test covers it. Nothing refers to what such a file declares, and
	/// tracing references from it only ever finds the file itself - which produced the right
	/// answer by coincidence of naming rather than because anything asked.
	///
	/// Everything else is traced: the members the change touches, and the test files that
	/// reference them. That is an inference and stays capped, because a change to a type
	/// everything uses would otherwise name every test there is.
	/// </summary>
	public async Task<IReadOnlyList<string>> SuggestImpactedTestClassesAsync()
	{
		var fixtures = AffectedFixtureNames;
		if (Semantics is not { State: SemanticState.Ready or SemanticState.SyntaxOnly } sem)
		{
			CliLog.Write("impacted", $"{fixtures.Count} test case(s) named directly; semantics not loaded, "
				+ "so nothing was traced");
			return fixtures;
		}
		var classes = new HashSet<string>(StringComparer.Ordinal);
		int traced = 0, unresolved = 0;
		// The fixture sources are already answered, so the tracing budget goes to the rest of
		// the change - which on a decompiler branch is the part nothing names for you.
		foreach (var entry in ChangeMap
			.Where(e => !e.OldSide && !FixtureAssemblies.IsFixtureSource(e.RelPath))
			.Take(30))
		{
			// The change map's line is wherever the edit landed inside the member, so the
			// member has to come from the enclosing scope; the token at that line is a local
			// or a callee, whose references say nothing about which tests cover the change.
			var member = await sem.GetEnclosingMemberAsync(entry.RelPath, entry.Line, SessionToken);
			if (member is null)
			{
				unresolved++;
				continue;
			}
			traced++;
			// A test rarely names a private helper. When nothing under test refers to the
			// member itself, the type that owns it is what the tests do exercise.
			if (!await AddTestClassesAsync(member) && !member.IsType && member.ContainingType is { } type)
			{
				await AddTestClassesAsync(type);
			}
			if (classes.Count >= 8)
				break;
		}
		// Which of the ways this can come up empty actually happened, and which half of the
		// answer each name came from: no member resolved, or members resolved but nothing under
		// test refers to them.
		var suggested = fixtures.Concat(classes).Distinct(StringComparer.Ordinal).ToList();
		CliLog.Write("impacted", $"{fixtures.Count} test case(s) named directly; {traced} member(s) traced of "
			+ $"{ChangeMap.Count(e => !e.OldSide && !FixtureAssemblies.IsFixtureSource(e.RelPath))} changed"
			+ (unresolved > 0 ? $" ({unresolved} unresolved)" : "")
			+ $" -> {suggested.Count} test(s)"
			+ (suggested.Count > 0 ? ": " + string.Join(", ", suggested) : ""));
		return suggested;

		async Task<bool> AddTestClassesAsync(SymbolRef symbol)
		{
			bool anyTestHit = false;
			foreach (var hit in await sem.FindReferencesAsync(symbol, SessionToken))
			{
				string? rel = sem.ToRelativePath(hit.FilePath);
				if (rel is null || !Core.Review.TestPaths.IsTestPath(rel))
					continue;
				anyTestHit = true;
				classes.Add(Path.GetFileNameWithoutExtension(hit.FilePath));
			}
			return anyTestHit;
		}
	}

	/// <summary>(uncovered, measured) added lines across the diff, from the last coverage run.</summary>
	public (int Uncovered, int Measured) UncoveredAddedLines()
	{
		if (Coverage is not { } coverage)
			return (0, 0);
		int uncovered = 0, measured = 0;
		foreach (var (path, added) in changed.AddedByFile)
		{
			if (!coverage.TryGetValue(path, out var hits))
				continue;
			var (fileUncovered, fileMeasured) = CountUncovered(added, hits);
			uncovered += fileUncovered;
			measured += fileMeasured;
		}
		return (uncovered, measured);
	}

	public void SetCoverage(IReadOnlyDictionary<string, IReadOnlyDictionary<int, int>>? coverage)
	{
		Coverage = coverage;
		CoverageChanged?.Invoke();
	}
	/// <summary>
	/// When the reviewed branch is checked out somewhere with uncommitted work, that
	/// checkout's path. The review's head is then the files on disk rather than a commit,
	/// so head-side text is read from there.
	/// </summary>
	public string? DirtyWorktreePath { get; private set; }

	/// <summary>How many files the head side takes from the working tree rather than a commit.</summary>
	public int UncommittedFileCount { get; private set; }

	public string? WorktreePath { get; private set; }
	public string? BaseWorktreePath { get; private set; }

	/// <summary>
	/// True while the open review was read from the snapshot of its last online pass instead of
	/// from the host. Everything git knows is exact - the commits were fetched then and have not
	/// moved - and everything GitHub alone knows is as old as <see cref="OfflineSince"/>.
	/// </summary>
	public bool Offline { get; private set; }

	/// <summary>
	/// The commit the attached pull request is showing, while the review is reading a different
	/// one - a local branch that has moved on from what was pushed. Null whenever the head on
	/// screen is the pull request's own, which is every review opened from the pull request list.
	/// </summary>
	public string? PrHeadSha { get; private set; }

	/// <summary>Whether the code being read is not what the pull request holds. What GitHub
	/// says about lines - a posted comment's line number, a line a new comment could go on -
	/// is about commits it has; here it is about commits it does not.</summary>
	public bool LocalHead => PrHeadSha is not null;

	public DateTimeOffset? OfflineSince { get; private set; }

	/// <summary>What is kept for the next time GitHub cannot be reached, updated as the parts
	/// of it arrive.</summary>
	PrSnapshot? snapshot;

	void KeepSnapshot(PrSnapshot updated)
	{
		snapshot = updated;
		if (!Offline)
			PrCache.Save(Path.GetFileName(RepoPath), updated);
	}

	/// <summary>The comments the snapshot kept, which are the answer while offline.</summary>
	public IReadOnlyList<PostedComment>? SnapshotComments => snapshot?.Comments;

	/// <summary>Keeps what GitHub said about the comments for the next time it cannot be
	/// reached, the same way <see cref="SetChecks"/> keeps the check runs.</summary>
	public void KeepComments(IReadOnlyList<PostedComment> posted)
	{
		if (snapshot is { } current)
			KeepSnapshot(current with { Comments = posted });
	}

	public event Action? ReviewChanged;

	/// <summary>A different review is in front now, or none at all. Everything derived from
	/// the last one and not rebuilt from this one is stale: find-references results, a call
	/// graph, a file's history, the structure of a document that is no longer open.
	/// <see cref="ReviewChanged"/> is not that signal - it also fires while one review is
	/// being read, when generated sources join its files or the issue prefix arrives, and a
	/// pane that emptied itself on it would go blank under the reader's hands.</summary>
	public event Action? ReviewReset;

	/// <summary>The open pull request changed in a way that is not a reload: it stopped being a
	/// draft. What a reader may do with it changed, so the views that offer those things listen.</summary>
	public event Action? PrStateChanged;
	public event Action<string, bool>? ViewedChanged;
	public event Action? SemanticsChanged;
	public event Action? CoverageChanged;
	public event Action? ChecksLoaded;
	public event Action<string, string>? PickaxeRequested;

	/// <summary>Searches the history for a text, and brings up the pane that answers: asked for
	/// from the diff, an answer behind another tab looks like none.</summary>
	public void RequestPickaxe(string text, string path)
	{
		Factory?.ShowPane("History");
		PickaxeRequested?.Invoke(text, path);
	}

	/// <summary>Asks the Checks pane (which owns the gh call) to re-fetch CI state;
	/// results arrive through <see cref="ChecksLoaded"/> as usual.</summary>
	public event Action? ChecksRefreshRequested;

	public void RequestChecksRefresh() => ChecksRefreshRequested?.Invoke();
	public event Action<string, IReadOnlyList<ReferenceItem>>? ReferencesAvailable;

	CancellationTokenSource? sessionCts;
	bool shutdown;

	/// <summary>
	/// The token of the review that is open, cancelled when it closes or another takes its
	/// place. What a pane or a document asks on the review's behalf runs under it: the review
	/// is what owns the question, so an answer nobody is left to read is dropped rather than
	/// computed against providers that are being taken down. None while nothing is open.
	/// </summary>
	public CancellationToken SessionToken => sessionCts?.Token ?? CancellationToken.None;

	/// <summary>Which lines the change in scope touches, rebuilt whenever <see cref="Files"/> is.</summary>
	ChangedLines changed = ChangedLines.Empty;

	/// <summary>The lines of the change in scope, for whatever asks whether a line is part of
	/// it - the coverage marks, the reference list, the lines a comment can be posted on.</summary>
	public ChangedLines Changed => changed;
	readonly NavigationHistory<NavEntry> history = new();

	/// <summary>
	/// Opens a review of a local base..head range (no PR: checks, posted comments and review
	/// submission stay empty/disabled; everything else works identically).
	///
	/// <paramref name="prNumber"/> attaches the pull request the branch belongs to: its
	/// description, its comment threads, its checks and its reviewers, read against the local
	/// commits rather than the pushed ones. That is the state a branch is in between answering
	/// a review and pushing the answer, and reading the feedback next to the code it is about
	/// should not require pushing first. What GitHub cannot be told about lines it does not
	/// have is refused where it would be posted, not here.
	/// </summary>
	public async Task OpenLocalRangeAsync(string baseRef, string headRef, int? prNumber = null)
	{
		sessionCts?.Cancel();
		var cts = sessionCts = new CancellationTokenSource();
		var ct = cts.Token;
		using var logTask = CliLog.BeginTask($"open local range {baseRef}..{headRef}");

		using var busy = Busy.Begin($"Opening {baseRef}..{headRef}", cts.Cancel);
		CliLog.Write("action", $"open local range {baseRef}..{headRef}"
			+ (prNumber is { } attached ? $" with PR #{attached}" : ""));
		PrDetail? detail = null;
		string? prHead = null;
		if (prNumber is { } number)
		{
			try
			{
				detail = await Host.GetPrAsync(number, ct);
				prHead = await Git.FetchPrHeadAsync(await Host.PrHeadRefspecAsync(number, ct), number, ct);
				await Git.FetchBranchAsync(detail.BaseRefName, ct);
				// The pull request's own target, not the repository's default branch: a branch
				// that targets a release branch is not a diff against master.
				baseRef = await Git.RemoteBranchAsync(detail.BaseRefName, ct);
			}
			catch (ToolFailedException ex)
			{
				// The branch is here either way, and reading it is the point. Losing the
				// discussion is worth a line; failing the whole open over it is not.
				CliLog.WriteException("host", $"PR #{number} not attached to this branch review", ex);
				detail = null;
				prHead = null;
			}
		}
		CliLog.Write("action", $"local range: resolving head {headRef}");
		string headSha = await ResolveAsync(headRef, ct);
		CliLog.Write("action", $"local range: resolving base {baseRef}");
		string resolvedBase = await ResolveAsync(baseRef, ct);
		CliLog.Write("action", $"local range: merge-base {resolvedBase[..9]} {headSha[..9]}");
		string baseSha = await Git.GetMergeBaseAsync(resolvedBase, headSha, ct);
		// Nothing of the review on screen is touched until the change has been read, so an open
		// that fails up to here leaves that review exactly as it was.
		CliLog.Write("action", $"local range: checking whether {headRef} has uncommitted work");
		string? dirty = await FindDirtyCheckoutAsync(headRef, ct);
		CliLog.Write("action", $"local range: diff {baseSha[..9]}..{headSha[..9]}");
		var committed = await Git.DiffAsync(baseSha, headSha, ct);
		var files = dirty is not null
			? await DiffDirtyWorktreeAsync(dirty, baseSha, ct)
			: committed;
		ct.ThrowIfCancellationRequested();

		DirtyWorktreePath = dirty;
		UncommittedFileCount = Math.Max(0, files.Count - committed.Count);
		Scopes.Reset();
		Reviewers = null;
		CurrentPr = detail;
		Offline = false;
		OfflineSince = null;
		snapshot = null;
		// Only worth saying when the two differ: a branch whose tip is what was pushed reads
		// exactly like the pull request, and a warning about it would be about nothing.
		PrHeadSha = prHead is { } pushed && pushed != headSha ? pushed : null;
		LocalRange = (baseRef, headRef);
		BaseSha = baseSha;
		HeadSha = headSha;
		Files = files;
		changed = ChangedLines.From(files);
		ReviewReset?.Invoke();
		try
		{
			Store.OpenLocal(Path.GetFileName(RepoPath), $"{baseRef}..{headRef}", headSha, baseSha);
			await ApplyReReviewCarryOverAsync(ct);
			await PinReviewHeadsAsync(ct);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			AbandonHalfOpenedReview($"{baseRef}..{headRef}", ex);
			throw;
		}
		ComputeChurnAsync().HandleExceptions();
		history.Clear();
		CloseDocumentsExceptStart();
		if (detail is null)
			Comments.NoneToLoad();
		ReviewChanged?.Invoke();
		// The overview is where a review starts; files open as the Explorer's list is walked,
		// one tab at a time, instead of arriving as a wall of them.
		OpenOverview();
		CloseStartPage();
		LoadIssueUrlPrefixAsync(ct).HandleExceptions();
		LoadScopeThenSemanticsAsync(headSha, baseSha, ct).HandleExceptions();
		LoadGeneratedSourcesAsync(ct).HandleExceptions();
		Comments.ReattachDraftsAsync(ct).HandleExceptions();
		if (detail is not null && prNumber is { } opened)
		{
			Comments.LoadPostedAsync(opened, ct).HandleExceptions();
			LoadReviewersAsync(opened, ct).HandleExceptions();
		}
	}

	async Task<IReadOnlyList<FileDiff>> DiffDirtyWorktreeAsync(string dirty, string baseSha, CancellationToken ct)
	{
		CliLog.Write("action", $"local range: diff dirty checkout {dirty} against {baseSha[..9]}");
		return await Git.DiffWorkingTreeAsync(dirty, baseSha, ct);
	}

	async Task<string> ResolveAsync(string reference, CancellationToken ct)
		=> (await Git.RevParseAsync(reference, ct)).Trim();

	public async Task OpenPrAsync(int number)
	{
		sessionCts?.Cancel();
		var cts = sessionCts = new CancellationTokenSource();
		var ct = cts.Token;

		using var busy = Busy.Begin($"Opening PR #{number}", cts.Cancel);
		CliLog.Write("action", $"open PR #{number}");
		PrDetail detail;
		string headSha, baseSha;
		// Held here until the change has been read: an open that fails before that leaves the
		// review that was on screen exactly as it was, including what it says about being offline.
		PrSnapshot? openedFrom = null;
		try
		{
			detail = await Host.GetPrAsync(number, ct);
			if (detail.MergeCommit?.Oid is { Length: > 0 } mergeCommit)
			{
				// The current target branch already contains a merged PR. The merge commit's first
				// parent is the target as it stood before the PR landed, so it is the stable base.
				headSha = await Git.FetchPrHeadAsync($"+{mergeCommit}:refs/stampeded/pr/{number}", number, ct);
				baseSha = await Git.RevParseAsync($"{headSha}^1", ct);
			}
			else
			{
				headSha = await Git.FetchPrHeadAsync(await Host.PrHeadRefspecAsync(number, ct), number, ct);
				if (detail.ComparisonBaseSha is { Length: > 0 } comparisonBase)
					baseSha = await Git.FetchCommitAsync(comparisonBase, $"refs/stampeded/base/{number}", ct);
				else
				{
					await Git.FetchBranchAsync(detail.BaseRefName, ct);
					baseSha = await Git.GetMergeBaseAsync(await Git.RemoteBranchAsync(detail.BaseRefName, ct), headSha, ct);
				}
			}
		}
		catch (ToolFailedException ex)
		{
			// GitHub, or the network under it, is not there. A pull request read before left a
			// snapshot of what only GitHub knows, and its commits are in the object database
			// from that pass - so the review can be opened exactly as it was then, said so.
			if (await OpenableSnapshotAsync(number, ct) is not { } cached)
				throw;
			CliLog.WriteException("action", $"PR #{number} opened offline, from the snapshot of {cached.TakenAt:g}", ex);
			detail = cached.Detail;
			headSha = cached.HeadSha;
			baseSha = cached.BaseSha;
			openedFrom = cached;
		}
		var files = await Git.DiffAsync(baseSha, headSha, ct);
		ct.ThrowIfCancellationRequested();

		DirtyWorktreePath = null;
		UncommittedFileCount = 0;
		Offline = openedFrom is not null;
		OfflineSince = openedFrom?.TakenAt;
		snapshot = openedFrom;
		Scopes.Reset();
		Reviewers = null;
		CurrentPr = detail;
		PrHeadSha = null;
		LocalRange = null;
		BaseSha = baseSha;
		HeadSha = headSha;
		Files = files;
		changed = ChangedLines.From(files);
		ReviewReset?.Invoke();
		try
		{
			Store.Open(Path.GetFileName(RepoPath), number, headSha, baseSha);
			await ApplyReReviewCarryOverAsync(ct);
			await PinReviewHeadsAsync(ct);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			AbandonHalfOpenedReview($"PR #{number}", ex);
			throw;
		}
		ComputeChurnAsync().HandleExceptions();
		history.Clear();
		CloseDocumentsExceptStart();
		ReviewChanged?.Invoke();
		// The overview is where a review starts; files open as the Explorer's list is walked,
		// one tab at a time, instead of arriving as a wall of them.
		OpenOverview();
		CloseStartPage();
		KeepSnapshot((snapshot ?? new PrSnapshot(detail, headSha, baseSha, DateTimeOffset.Now))
			with { Detail = detail, HeadSha = headSha, BaseSha = baseSha });
		// The snapshot's checks go through the same door the pane's do, so the overview stops
		// waiting for an answer that is not coming. Saying it is offline is the overview's job;
		// a status line as well would say it twice on the page that shows both.
		if (Offline && snapshot?.Checks is { } cachedChecks)
			SetChecks(cachedChecks);
		LoadScopeThenSemanticsAsync(headSha, baseSha, ct).HandleExceptions();
		LoadGeneratedSourcesAsync(ct).HandleExceptions();
		Comments.ReattachDraftsAsync(ct).HandleExceptions();
		Comments.LoadPostedAsync(number, ct).HandleExceptions();
		// Nothing here can be answered from a snapshot, so offline it is left alone rather than
		// asked and failed.
		if (!Offline)
		{
			LoadIssueUrlPrefixAsync(ct).HandleExceptions();
			LoadReviewersAsync(number, ct).HandleExceptions();
		}
	}

	/// <summary>
	/// The snapshot of a pull request, when there is one and the commits it names are still in
	/// the object database. A snapshot whose head has been garbage-collected describes a review
	/// that cannot be built, and reporting the original failure is the honest answer then.
	/// </summary>
	async Task<PrSnapshot?> OpenableSnapshotAsync(int number, CancellationToken ct)
	{
		if (PrCache.Load(Path.GetFileName(RepoPath), number) is not { } cached)
			return null;
		// Asked of the object database: a full SHA resolves to itself whether or not the commit
		// it names is there, and a snapshot whose commits were collected cannot be diffed.
		return await Git.HasCommitAsync(cached.HeadSha, ct)
			&& await Git.HasCommitAsync(cached.BaseSha, ct)
			? cached
			: null;
	}

	async Task LoadIssueUrlPrefixAsync(CancellationToken ct)
	{
		IssueUrlPrefix = await Host.GetIssueUrlPrefixAsync(ct);
		// The description and the comment threads are rendered before this returns.
		ReviewChanged?.Invoke();
		Comments.Rerender();
	}

	/// <summary>
	/// Puts the reader in the scope the last review was left in, then loads the semantic
	/// workspaces onto what that scope shows.
	///
	/// The scope first, because it decides what the review IS: a log and a diff, seconds at
	/// most, while the workspaces take as long as a solution takes to load. Arriving after
	/// them, the restored mode rearranged a review that was already being read - which is a
	/// change of scope, not the scope a review opened in.
	///
	/// Entering a scope overlays the text on screen onto the workspaces, and this load
	/// replaces the workspaces it was put on, so the overlay is applied again at the end.
	/// </summary>
	async Task LoadScopeThenSemanticsAsync(string headSha, string baseSha, CancellationToken ct)
	{
		await Scopes.RestorePreferredAsync(ct);
		await LoadSemanticsAsync(headSha, baseSha, ct);
		if (Scopes.InScope)
			await ApplyScopeSemanticsAsync();
	}

	async Task LoadSemanticsAsync(string headSha, string baseSha, CancellationToken ct)
	{
		DisposeSemantics();
		SemanticsChanged?.Invoke();
		// Both are answers about this revision pair; the base one is made on demand, so it
		// has to go now rather than be replaced later.
		BaseWorktreePath = null;
		WorktreePath = await Worktrees.GetOrCreateAsync(headSha, ct);
		if (CSharpOutOfProcess)
			await LoadCSharpOverLspAsync(baseSha, ct);
		else
			await LoadCSharpInProcessAsync(baseSha, ct);
		LoadOtherLanguagesAsync(ct).HandleExceptions();
		if (!Scopes.InScope)
			await ApplyDirtySemanticsAsync(ct);
		await ComputeChangeMapAsync(ct);
		await PruneCachedWorktreesAsync(ct);
	}

	async Task ApplyDirtySemanticsAsync(CancellationToken ct)
	{
		if (DirtyWorktreePath is not { } dirty)
			return;

		var headText = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var file in Files.Where(f => !f.IsBinary && f.Kind != FileChangeKind.Deleted))
		{
			string absolute = Path.Combine(dirty, file.NewPath);
			if (File.Exists(absolute))
				headText[file.NewPath] = await File.ReadAllTextAsync(absolute, ct);
		}

		Semantics?.SetTextOverlay(headText);
		foreach (var language in languages)
			language.Head.SetTextOverlay(headText);
		SemanticsChanged?.Invoke();
	}

	/// <summary>How many worktrees of a repository outlive the review that made them. Enough
	/// to come back to the last few reviews without checking them out again, few enough that
	/// a year of reading does not fill a disk.</summary>
	const int KeptWorktrees = 6;

	async Task PruneCachedWorktreesAsync(CancellationToken ct)
	{
		try
		{
			var inUse = new List<string>();
			if (HeadSha is not null)
				inUse.Add(HeadSha);
			if (BaseWorktreePath is not null && BaseSha is not null)
				inUse.Add(BaseSha);
			int removed = await Worktrees.PruneToRecentAsync(inUse, KeptWorktrees, ct);
			if (removed > 0)
				CliLog.Write("action", $"pruned {removed} cached worktree(s), kept {KeptWorktrees}");
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ToolFailedException)
		{
			// Housekeeping: a worktree that will not go away costs disk, not a review.
			CliLog.WriteException("action", "worktree cache not pruned", ex);
		}
	}

	/// <summary>
	/// What the review's files look like at the base, sorted into what the base-side solution
	/// has to do with each: a modified file reads differently, a file the change adds is not
	/// there at all, and one it deletes is there and gone from the head.
	/// </summary>
	async Task<(Dictionary<string, string> Replaced, List<string> Removed, Dictionary<string, string> Added)>
		BaseSideTextsAsync(string baseSha, CancellationToken ct)
	{
		var replaced = new Dictionary<string, string>(StringComparer.Ordinal);
		var removed = new List<string>();
		var added = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var file in Files.Where(f => !f.IsBinary && f.Generated is null))
		{
			if (file.Kind != FileChangeKind.Added)
			{
				string? text = await Blobs.ReadAsync(baseSha, file.OldPath, ct);
				if (text is not null)
				{
					if (file.Kind == FileChangeKind.Deleted || file.OldPath != file.Path)
						added[file.OldPath] = text;
					else
						replaced[file.OldPath] = text;
				}
			}
			if (file.Kind is FileChangeKind.Added or FileChangeKind.Renamed)
				removed.Add(file.Path);
		}
		return (replaced, removed, added);
	}

	/// <summary>
	/// A checkout of the base revision, made when something asks for one. Building a diff and
	/// navigating it needs no such thing - file content comes from the object database - but
	/// running the tests of both sides, building what their generators emit, or opening the
	/// base in an editor all need a real directory.
	/// </summary>
	public async Task<string?> EnsureBaseWorktreeAsync(CancellationToken ct = default)
	{
		if (BaseWorktreePath is { } existing)
			return existing;
		if (BaseSha is not { } baseSha)
			return null;
		if (Scopes.InSinceLastPass)
		{
			// A worktree is checked out from a commit, and the base of this scope is a tree
			// built for it. Answering "there is none" beats letting git refuse the reference
			// four callers deep.
			CliLog.Write("review", "no base worktree in the since-last-pass scope: its base "
				+ $"({baseSha[..9]}) is a tree, and a checkout needs a commit");
			return null;
		}
		using var busy = Busy.Begin("Checking out the base", ct, out var checkout);
		BaseWorktreePath = await Worktrees.GetOrCreateAsync(baseSha, checkout);
		return BaseWorktreePath;
	}

	/// <summary>Progress of the generated-source pass, for the preparation checklist.</summary>
	public string GeneratedSourcesStatus { get; private set; } = "waiting";
	public bool GeneratedSourcesDone { get; private set; }
	public event Action? GeneratedSourcesChanged;

	/// <summary>
	/// Adds what the builds generated to the reviewed files, replacing whatever an earlier
	/// pass put there. They sort after the committed files: they are the consequence of the
	/// change, and nobody should have to scroll past a generator's output to reach the code
	/// that caused it.
	/// </summary>
	public void SetGeneratedFiles(IReadOnlyList<FileDiff> generated)
	{
		Files = [.. Files.Where(f => !f.IsGenerated), .. generated];
		ReviewChanged?.Invoke();
	}

	/// <summary>
	/// Builds both sides so the review can show what source generators emitted, which is
	/// otherwise invisible: generated code is not in git, so a change that is entirely about
	/// what a generator produces shows up as an edit to the generator and nothing else.
	///
	/// The head is built first and, when it generated nothing, the base is not built at all -
	/// a repository without generators pays one build instead of two, and learns the answer
	/// the only way there is to learn it.
	/// </summary>
	async Task LoadGeneratedSourcesAsync(CancellationToken ct)
	{
		try
		{
			// The semantic load is a design-time build over these same trees; running a real
			// build alongside it has both writing the same obj directories. The A/B run waits
			// for the same reason.
			//
			// It is also what creates the head worktree, and waiting covers both: this used to
			// read WorktreePath before that had happened - the two are started one after the
			// other - and gave up with "no worktrees" every time a review was opened. Only a
			// second pass over the same review found the field filled in, which is why
			// generated sources appeared to be a thing that commit-by-commit mode had.
			SetGeneratedStatus("waiting for semantics...", done: false);
			while (Semantics is null or { State: SemanticState.NotLoaded or SemanticState.Restoring or SemanticState.Loading }
				|| BaseSemantics is { State: SemanticState.Restoring or SemanticState.Loading })
			{
				await Task.Delay(1000, ct);
			}
			if (WorktreePath is not { } head || await EnsureBaseWorktreeAsync(ct) is not { } baseTree)
			{
				SetGeneratedStatus("no worktrees", done: true);
				return;
			}
			// Two builds, minutes each on a large solution, for a part of the review plenty of
			// changes do not have: the one step here a reader has reason to call off alone.
			using var busy = Busy.Begin("Building both sides for generated sources", ct, out var build);
			SetGeneratedStatus("building head...", done: false);
			string? solution = BuildSolutionPreference.For(RepoPath);
			await GeneratedSources.BuildAsync(head, solution, build);
			// Walks of a tree that has just been built in, so not on the UI thread.
			if ((await Task.Run(() => GeneratedSources.Collect(head), build)).Count == 0)
			{
				SetGeneratedStatus("no generators", done: true);
				return;
			}
			SetGeneratedStatus("building base...", done: false);
			await GeneratedSources.BuildAsync(baseTree, solution, build);
			var generated = await Task.Run(
				() => GeneratedSources.DiffAsync(baseTree, head, build, IgnoreWhitespacePreference.Enabled), build);
			SetGeneratedFiles(generated);
			SetGeneratedStatus(generated.Count == 0 ? "unchanged" : $"{generated.Count} file(s)", done: true);
		}
		catch (OperationCanceledException) when (!ct.IsCancellationRequested)
		{
			// Stopped from the busy bar: the review goes on, without this part of it.
			SetGeneratedStatus("stopped", done: true);
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (ToolFailedException ex)
		{
			// A review of a change that does not build is still a review; this is the one
			// part of the preparation whose failure is expected often enough to be normal.
			CliLog.WriteException("dotnet", "generated sources unavailable", ex);
			SetGeneratedStatus("build failed", done: true);
		}
	}

	void SetGeneratedStatus(string status, bool done)
	{
		GeneratedSourcesStatus = status;
		GeneratedSourcesDone = done;
		GeneratedSourcesChanged?.Invoke();
	}

	/// <summary>
	/// Opens a file's change in the layout that is set, one document per file either way. The
	/// two layouts are two views of the same thing, so a file that is already open in the other
	/// one is rebuilt rather than joined by a second tab.
	/// </summary>
	/// <param name="record">Whether this open is a step of the reader's own, to be found
	/// again with Back. A rebuild reopening the tabs it just closed is not one.</param>
	public async Task<Documents.IDiffDocument?> OpenFileAsync(FileDiff file, bool record = false, bool rebuild = false)
	{
		if (record)
			RecordCurrentPosition();
		if (file.Generated is { } generated)
			return await ShowDiffDocumentAsync(file, ReadOrEmpty(generated.BaseFile), ReadOrEmpty(generated.HeadFile), rebuild);
		if (BaseSha is null || HeadSha is null)
			return null;
		// A binary file, or one that changed without its lines changing, has nothing to draw.
		// Built as a diff of two empty sides it opened as a blank document, which reads as a
		// tool that failed rather than as a file with nothing in it to read.
		if (NoTextualDiff.Applies(file))
			return await ShowNoTextualDiffAsync(file, record);
		string oldText = "";
		if (file.Kind != FileChangeKind.Added && !file.IsBinary)
		{
			if (await Blobs.ReadAsync(BaseSha, file.OldPath) is not { } text)
			{
				// The change says this file had an earlier version and the revision it is read
				// against does not have one. An empty side here would draw the whole file as
				// newly added - a diff that never happened, and one a reader cannot tell from
				// a real one, least of all in a scope whose base is a tree built for it.
				string where = BaseSha.Length > 9 ? BaseSha[..9] : BaseSha;
				CliLog.Write("review", $"no base side for {file.OldPath}: {where} does not have it, "
					+ $"though the change calls the file {file.Kind}");
				StatusMessage?.Invoke($"{file.Path}: {where}, the revision this change is read against, "
					+ "does not have this file - showing the head side alone rather than a diff against "
					+ "nothing. The Log pane names the revision to check.");
				return await ShowHeadSideAlone(file, rebuild);
			}
			oldText = text;
		}
		string newText = file.Kind == FileChangeKind.Deleted || file.IsBinary
			? ""
			: await ReadHeadFileAsync(file.NewPath);
		var document = await ShowDiffDocumentAsync(file, oldText, newText, rebuild);
		if (record && document is not null)
			RecordArrival("diff:" + file.Path);
		return document;

		static string ReadOrEmpty(string? path) => path is null ? "" : File.ReadAllText(path);
	}

	/// <summary>
	/// The page a file with no lines opens as: what kind of nothing it is, and for a binary one
	/// how the two sides compare in size, which is the only thing a review can say about it.
	///
	/// It takes the file's own tab and carries the file's own path, so it is a file of the
	/// review like any other: it can be marked viewed, stepped past, and commented on where the
	/// host allows one.
	/// </summary>
	async Task<Documents.IDiffDocument?> ShowNoTextualDiffAsync(FileDiff file, bool record)
	{
		long? baseSize = file.Kind == FileChangeKind.Added || BaseSha is not { } baseSha
			? null
			: await Git.BlobSizeAsync(baseSha, file.OldPath);
		long? headSize = file.Kind == FileChangeKind.Deleted || HeadSha is not { } headSha
			? null
			: await Git.BlobSizeAsync(headSha, file.NewPath);
		string described = NoTextualDiff.Describe(file, baseSize, headSize);
		CliLog.Write("review", $"{file.Path}: {NoTextualDiff.Badge(file)}, nothing to diff");
		var document = ShowDocument("diff:" + file.Path, () => {
			var page = Stampeded.Documents.DiffDocumentViewModel.ForSource(file.Path, described);
			page.Title = Path.GetFileName(file.Path);
			page.TabTooltipOverride = file.Path + " - " + NoTextualDiff.Badge(file);
			return page;
		});
		if (record && document is not null)
			RecordArrival("diff:" + file.Path);
		return document;
	}

	/// <summary>Whether a path is markdown, and so has a rendering worth looking at beside its
	/// source.</summary>
	public static bool IsMarkdown(string path) => MarkdownExtensions.Contains(Path.GetExtension(path));

	static readonly IReadOnlySet<string> MarkdownExtensions =
		new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".md", ".markdown" };

	/// <summary>
	/// Opens the rendered form of a markdown file beside its diff. A change to a README or a
	/// document is read for what it will look like as much as for what it says, and the diff
	/// shows the source - so the preview is a tab of its own rather than a mode of the diff,
	/// and both can be open at once.
	///
	/// The head side, because that is what the change produces; the base side for a file the
	/// change deletes, which has no head side to render.
	/// </summary>
	public async Task OpenMarkdownPreviewAsync(FileDiff? file = null)
	{
		if ((file ?? CurrentFile) is not { } target)
		{
			StatusMessage?.Invoke("No file is open to preview.");
			return;
		}
		if (!IsMarkdown(target.Path))
		{
			StatusMessage?.Invoke($"{Path.GetFileName(target.Path)} is not markdown, so there is nothing to render.");
			return;
		}
		bool oldSide = target.Kind == FileChangeKind.Deleted;
		string? text = oldSide
			? BaseSha is { } baseSha ? await Blobs.ReadAsync(baseSha, target.OldPath) : null
			: await ReadHeadFileAsync(target.NewPath);
		if (text is null)
		{
			StatusMessage?.Invoke($"{target.Path} is not in the {(oldSide ? "base" : "head")} revision.");
			return;
		}
		string id = "md:" + target.Path;
		// Rendered from the revision on screen, so a preview left open while the scope moves
		// under it would be showing another revision's text under this one's name.
		if (Factory is not null && Documents?.VisibleDockables?.FirstOrDefault(d => d.Id == id) is { } stale)
			Factory.CloseDockable(stale);
		ShowDocument(id, () => new Stampeded.Documents.MarkdownDocumentViewModel(text) {
			Title = Path.GetFileName(target.Path) + (oldSide ? " (preview @ base)" : " (preview)"),
			TabTooltip = target.Path + " rendered",
		});
		CliLog.Write("action", $"markdown preview {target.Path}{(oldSide ? " (base)" : "")}");
	}

	/// <summary>The head side of a file whose earlier version cannot be read, as a source view:
	/// there is nothing to compare it with, and saying so beats drawing a diff that is not
	/// one. It takes the file's own tab, so reopening the file replaces it once the base is
	/// readable again.</summary>
	async Task<Documents.IDiffDocument?> ShowHeadSideAlone(FileDiff file, bool rebuild = false)
	{
		string text = await ReadHeadFileAsync(file.NewPath);
		string id = "diff:" + file.Path;
		if (rebuild)
			CloseDocument(id);
		return ShowDocument(id, () => {
			var source = Stampeded.Documents.DiffDocumentViewModel.ForSource(file.Path, text);
			source.Title += " (head only)";
			return source;
		});
	}

	/// <summary>
	/// The document for a file, built in the layout that is set. Both layouts key on the same
	/// id: it is the same file being read, so it is one tab, one entry in history, and one
	/// thing to reopen after a rebuild. A document left over from the other layout is closed
	/// as this one takes its place.
	/// </summary>
	async Task<Documents.IDiffDocument?> ShowDiffDocumentAsync(FileDiff file, string oldText, string newText, bool rebuild = false)
	{
		if (Documents is null || Factory is null)
			return null;
		string id = "diff:" + file.Path;
		bool sideBySide = DiffLayoutPreference.SideBySide;
		if (!rebuild && ActivateIfOpen() is { } open)
			return open;
		// Comparing the two texts is the one part of opening a file that is pure computation,
		// and on a file of tens of thousands of lines the part long enough to feel. The view
		// model is made back here: it is an observable object and belongs to the UI thread.
		var session = SessionToken;
		Func<Dock.Model.Mvvm.Controls.Document> create;
		if (sideBySide)
		{
			var pair = await Task.Run(() => DiffDocumentBuilder.BuildPair(oldText, newText));
			create = () => new SideBySideDocumentViewModel(file, pair);
		}
		else
		{
			var model = await Task.Run(() => DiffDocumentBuilder.Build(oldText, newText));
			create = () => new DiffDocumentViewModel(file, model);
		}
		// While the texts were compared the review may have closed, which leaves nowhere to
		// put the document, or the same file may have been opened a second time.
		if (session.IsCancellationRequested || Documents is null || Factory is null)
			return null;
		if (!rebuild && ActivateIfOpen() is { } openedMeanwhile)
			return openedMeanwhile;
		if (Documents.VisibleDockables?.FirstOrDefault(d => d.Id == id) is { } stale)
			Factory.CloseDockable(stale);
		var created = create();
		created.Title = Path.GetFileName(file.Path);
		created.Id = id;
		Factory.AddDockable(Documents, created);
		Factory.SetActiveDockable(created);
		Factory.SetFocusedDockable(Documents, created);
		return (Documents.IDiffDocument)created;

		Documents.IDiffDocument? ActivateIfOpen()
		{
			if (Documents is null || Factory is null
				|| Documents.VisibleDockables?.FirstOrDefault(d => d.Id == id) is not Documents.IDiffDocument open
				|| open is SideBySideDocumentViewModel != sideBySide)
			{
				return null;
			}
			Factory.SetActiveDockable((Dock.Model.Core.IDockable)open);
			Factory.SetFocusedDockable(Documents, (Dock.Model.Core.IDockable)open);
			return open;
		}
	}

	/// <summary>
	/// Loads the semantics and the generated sources again, for when what they were built from
	/// has changed. The compilation is what every semantic answer comes from, so a solution
	/// named after one was loaded is a choice that means nothing until this runs.
	/// </summary>
	public void ReloadSemantics()
	{
		if (HeadSha is not { } headSha || BaseSha is not { } baseSha || sessionCts is not { } cts)
			return;
		PostStatus("Reloading semantics for the solution that was chosen...");
		LoadSemanticsAsync(headSha, baseSha, cts.Token).HandleExceptions();
		LoadGeneratedSourcesAsync(cts.Token).HandleExceptions();
	}

	/// <summary>Rebuilds every open file in the layout that is now set, keeping the reader in
	/// front of the tab they were in.</summary>
	public async Task ApplyDiffLayoutAsync()
	{
		if (Documents?.VisibleDockables is null)
			return;
		string? active = Documents.ActiveDockable?.Id;
		var paths = Documents.VisibleDockables
			.Select(d => d.Id)
			.OfType<string>()
			.Where(id => id.StartsWith("diff:", StringComparison.Ordinal))
			.Select(id => id["diff:".Length..])
			.ToList();
		foreach (string path in paths)
		{
			if (Files.FirstOrDefault(f => f.Path == path) is { } file)
				await OpenFileAsync(file);
		}
		if (active is not null && Documents.VisibleDockables.FirstOrDefault(d => d.Id == active) is { } front
			&& Factory is not null)
		{
			Factory.SetActiveDockable(front);
		}
	}

	T? ShowDocument<T>(string id, Func<T> create) where T : Dock.Model.Mvvm.Controls.Document
	{
		if (Documents is null || Factory is null)
			return null;
		var existing = Documents.VisibleDockables?
			.OfType<T>()
			.FirstOrDefault(d => d.Id == id);
		if (existing is null)
		{
			existing = create();
			existing.Id = id;
			Factory.AddDockable(Documents, existing);
		}
		Factory.SetActiveDockable(existing);
		Factory.SetFocusedDockable(Documents, existing);
		return existing;
	}

	void CloseDocument(string id)
	{
		if (Factory is null || Documents?.VisibleDockables?.FirstOrDefault(d => d.Id == id) is not { } existing)
			return;
		Factory.CloseDockable(existing);
	}

	/// <summary>The file being read, in whichever layout it is being read in. Asked of the
	/// document interface rather than of the unified type: everything that acts on "the file in
	/// front" - marking it viewed, commenting, stepping to the next one - went dead in the
	/// side-by-side layout while this answered null there.
	///
	/// Only a file of what is in scope. A commit, an interdiff, a file at an older revision and
	/// a definition read outside the change are all diffs in a tab, and each carries a
	/// stand-in file that no row of the list answers to: marking one viewed wrote a flag
	/// against a path the review does not have, and stepping on from one stepped on from a
	/// place the list does not have either.</summary>
	public FileDiff? CurrentFile
		=> Documents?.ActiveDockable is Documents.IDiffDocument document
			&& document.Id is { } id && id.StartsWith("diff:", StringComparison.Ordinal)
			? Files.FirstOrDefault(f => f.Path == document.File.Path)
			: null;

	/// <summary>Whether the tests of a change are read before the code they are about. A
	/// review's own setting rather than the file list's: it decides the order the change is
	/// read in, and every key that moves between files follows that order.</summary>
	public bool TestsFirst { get; set; } = true;

	/// <summary>
	/// The files in the order they are meant to be read - the order the changed-files list
	/// shows them in, which is the order a reader is walking down.
	///
	/// Navigation used the order git printed the diff in, which is neither: "the next file"
	/// jumped somewhere else in the list, and "the last file" - where a pass ends and the
	/// verdict page opens - was a file in the middle of it, so the end of the pass never
	/// arrived. One order, asked for here, is what keeps the two in step.
	///
	/// The sort keys below each pull files out of their directory - generated output to the
	/// back, the tests and what a new push touched to the front - and the list they feed is a
	/// tree, which groups them straight back. So the order is grouped here the way the tree
	/// groups it: without that the list shows one order and every key that walks it follows
	/// another.
	/// </summary>
	public IReadOnlyList<FileDiff> ReadingOrder => [.. Core.Review.FolderOrder.ByFolder(Files
		// Generator output goes last whatever else is true of it: it is what the change
		// caused, and reaching the cause should never mean scrolling past the effect.
		.OrderBy(f => f.IsGenerated ? 1 : 0)
		// Every file in the since-last-pass scope changed since the last pass - that is what
		// the list is - so ordering by it there orders nothing.
		.ThenBy(f => !Scopes.InSinceLastPass && IsTouchedSinceLastPass(f.Path) ? 0 : 1)
		.ThenBy(f => Core.Review.TestPaths.IsTestPath(f.Path) == TestsFirst ? 0 : 1)
		.ThenBy(f => f.Path, StringComparer.Ordinal), f => f.Path)];

	public event Action<string>? StatusMessage;

	/// <summary>Outcome line of the most recent local test run, for the overview.</summary>
	public string? LastTestSummary { get; private set; }

	public event Action? TestResultsChanged;

	public void SetTestSummary(string summary)
	{
		LastTestSummary = summary;
		TestResultsChanged?.Invoke();
	}

	public void PostStatus(string message) => StatusMessage?.Invoke(message);

	#region Re-review (head moved since the last pass)

	/// <summary>Head of the previous pass: what the reader compared against last time. Null
	/// on a first pass, or when that head's objects are no longer in the repository.</summary>
	public string? LastPassHead { get; private set; }

	/// <summary>The base that head was read against, so the work of that pass is identified
	/// as a range and not just a tip.</summary>
	public string? LastPassBase { get; private set; }

	/// <summary>Files the interdiff (last pass head -> current head) touched.</summary>
	public IReadOnlySet<string>? TouchedSinceLastPass { get; private set; }

	/// <summary>
	/// Every head this review was read at before the one on screen, newest first, each with
	/// why its commit cannot be read when it cannot. One that is missing stays in the list: a
	/// pass that happened and whose commit is gone is not the same as no pass, and the reader
	/// is owed the difference.
	/// </summary>
	public IReadOnlyList<EarlierPass> EarlierPasses { get; private set; } = [];

	/// <summary>Commits the remote has already refused to hand back, with its reason. Asked
	/// once per run: a head that is gone everywhere would otherwise cost every open and every
	/// reload a fetch that is known to fail.</summary>
	readonly Dictionary<string, string> unfetchable = new(StringComparer.Ordinal);

	async Task<IReadOnlyList<EarlierPass>> ReadEarlierPassesAsync(CancellationToken ct)
	{
		var found = new List<EarlierPass>();
		foreach (var pass in Store.EarlierPasses.Reverse())
			found.Add(new EarlierPass(pass, await MissingCommitAsync(pass.Head, ct)));
		return found;
	}

	/// <summary>Why <paramref name="commit"/> cannot be read, or null when it can - after
	/// fetching it back from the remote if that is what it took.</summary>
	async Task<string?> MissingCommitAsync(string commit, CancellationToken ct)
	{
		if (await Git.HasCommitAsync(commit, ct))
			return null;
		if (unfetchable.TryGetValue(commit, out string? known))
			return known;
		if (Offline)
			return "it is not in this repository, and the review is open offline";
		if (await Git.RestoreCommitAsync(commit, ct) is not { } reason)
		{
			CliLog.Write("action", $"re-review: fetched {commit[..Math.Min(9, commit.Length)]} back from the remote");
			return null;
		}
		return unfetchable[commit] = "it is not in this repository, and the remote did not hand it back: " + reason;
	}

	public bool IsTouchedSinceLastPass(string path) => TouchedSinceLastPass?.Contains(path) ?? false;

	/// <summary>Re-review is not a repeat: viewed flags carry over except for files the new
	/// push touched, so the unviewed set - which drives which files open - becomes exactly
	/// "invalidated plus never seen".</summary>
	async Task ApplyReReviewCarryOverAsync(CancellationToken ct)
	{
		LastPassHead = null;
		LastPassBase = null;
		TouchedSinceLastPass = null;
		EarlierPasses = [];
		Scopes.ForgetSinceLastPassTree();
		if (HeadSha is null)
			return;
		EarlierPasses = await ReadEarlierPassesAsync(ct);
		// The baseline comes from the store rather than from the move this open discovered:
		// a reader who closes the app between two passes still wants the diff against what
		// they read last time.
		if (EarlierPasses.FirstOrDefault() is { } previous)
		{
			if (previous.Missing is null)
			{
				LastPassHead = previous.Pass.Head;
				LastPassBase = previous.Pass.Base;
			}
			else
			{
				StatusMessage?.Invoke($"The head you read last time ({previous.Pass.Head[..9]}) cannot be "
					+ $"compared against: {previous.Missing}");
			}
		}
		if (Store.Superseded is not { } superseded)
			return;
		try
		{
			var changes = await Git.DiffNameStatusAsync(superseded.PreviousHead, HeadSha, ct);
			var touched = changes.Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
			TouchedSinceLastPass = touched;
			var carried = ReReview.CarryOverViewed(superseded.PreviousViewed, touched);
			Store.CarryOverViewed(carried);
			int invalidated = superseded.PreviousViewed.Count(kv => kv.Value) - carried.Count;
			CliLog.Write("action", $"re-review: {superseded.PreviousHead[..9]} -> {HeadSha[..9]}, {touched.Count} touched, {carried.Count} carried, {invalidated} invalidated");
			StatusMessage?.Invoke(
				$"Re-review: head moved {superseded.PreviousHead[..9]} -> {HeadSha[..9]}. " +
				$"{touched.Count} file(s) touched since your last pass; {carried.Count} viewed flag(s) carried over, {invalidated} invalidated.");
		}
		catch (ToolFailedException)
		{
			// The previous head's objects are no longer reachable (pruned after a
			// force-push): fall back to a full re-pass rather than guessing.
			StatusMessage?.Invoke("Re-review: previous head is gone from the object store; viewed flags were reset.");
		}
	}

	/// <summary>Keeps every head this review has been read at in the repository, the one on
	/// screen included: it is the next pass's baseline, and the author's next push unhooks it.</summary>
	async Task PinReviewHeadsAsync(CancellationToken ct)
	{
		if (HeadSha is not { } head)
			return;
		try
		{
			await Git.KeepCommitsAsync([head, .. Store.Passes.Select(p => p.Head)], ct);
		}
		catch (ToolFailedException ex)
		{
			// Losing the pin costs the next pass its comparison point, not this one its review.
			StatusMessage?.Invoke($"Could not pin the reviewed head {head[..9]}: {ExternalTool.Explain(ex)} "
				+ "A later force-push may leave nothing to compare against.");
		}
	}

	/// <summary>The raw interdiff (last pass head -> current head) as a document: what the
	/// scope shows when the reviewed work cannot be replayed onto the current base, and the
	/// commits the rebase brought in cannot be told from the author's own.</summary>
	public async Task OpenInterdiffAsync()
	{
		if (LastPassHead is null || HeadSha is null)
		{
			StatusMessage?.Invoke("No earlier pass is recorded for this review - Stampeded compares against the head you last opened it at, and this is the first.");
			return;
		}
		try
		{
			string patch = await Git.DiffPatchAsync(LastPassHead, HeadSha);
			OpenPatchDocument($"interdiff:{LastPassHead[..9]}", $"interdiff {LastPassHead[..9]}..{HeadSha[..9]}", patch, HeadSha);
		}
		catch (ToolFailedException ex)
		{
			StatusMessage?.Invoke($"Interdiff failed: {ExternalTool.Explain(ex)}");
		}
	}

	#endregion

	#region Review phases: triage

	public Core.Review.TriageTotals ComputeTriage() => Core.Review.TriageEstimate.Compute(Files);

	/// <summary>Commits per file over the last year - churn correlates with defect density,
	/// so a change in a hot spot deserves more triage caution. Computed once per repo.</summary>
	public IReadOnlyDictionary<string, int>? ChurnByFile { get; private set; }

	public event Action? ChurnChanged;

	async Task ComputeChurnAsync()
	{
		if (ChurnByFile is not null)
			return;
		try
		{
			ChurnByFile = await Git.GetChurnAsync("1.year");
			ChurnChanged?.Invoke();
		}
		catch (ToolFailedException)
		{
			// Shallow or odd repos: triage simply shows no churn column.
		}
	}

	static string MemberSimpleName(string display)
	{
		int paren = display.IndexOf('(');
		string noArgs = paren < 0 ? display : display[..paren];
		int dot = noArgs.LastIndexOf('.');
		return dot < 0 ? noArgs : noArgs[(dot + 1)..];
	}

	#endregion

	/// <summary>Opens the side-by-side view of the active file (or a given one).</summary>
	/// <summary>Switches the layout every file is read in, and rebuilds what is open in it.
	/// A file is one document either way, so this replaces the tabs rather than adding to
	/// them.</summary>
	public async Task SetDiffLayoutAsync(bool sideBySide)
	{
		if (DiffLayoutPreference.SideBySide == sideBySide)
			return;
		DiffLayoutPreference.Set(sideBySide);
		CliLog.Write("action", $"diff layout: {(sideBySide ? "side-by-side" : "unified")}");
		await ApplyDiffLayoutAsync();
	}

	/// <summary>Changes how Git matches lines in review diffs and reloads the current review
	/// so file lists, hunks, and open documents all use the same comparison.</summary>
	public async Task SetIgnoreWhitespaceAsync(bool ignoreWhitespace)
	{
		if (IgnoreWhitespacePreference.Enabled == ignoreWhitespace)
			return;
		IgnoreWhitespacePreference.Set(ignoreWhitespace);
		Git.IgnoreWhitespace = ignoreWhitespace;
		if (HeadSha is not null)
			await ReloadReviewAsync();
	}

	/// <summary>Removes cached worktrees except the current review's base and head.</summary>
	public async Task PruneWorktreeCacheAsync()
	{
		// The review's own base and head: inside a scope those are not what BaseSha and
		// HeadSha say, and keeping the scope's instead would delete the worktrees the
		// semantic workspaces are loaded from.
		var keep = new List<string>();
		if (Scopes.ReviewRange is { } range)
			keep.AddRange([range.Base, range.Head]);
		using var busy = Busy.Begin("Pruning cached worktrees", CancellationToken.None, out var ct);
		try
		{
			// A review closed a moment ago may still have servers leaving its worktrees.
			await Task.Run(LspConnection.WaitForGoodbyes, ct);
			int removed = await Worktrees.PruneAsync(keep, ct);
			StatusMessage?.Invoke($"Pruned {removed} cached worktree(s).");
		}
		catch (OperationCanceledException)
		{
			StatusMessage?.Invoke("Pruning stopped. The worktrees it had not reached are still cached.");
		}
	}

	/// <summary>Opens one commit's change to one file as a read-only historical diff tab.</summary>
	public async Task OpenHistoricalDiffAsync(string sha, string path)
	{
		string oldText = "";
		string newText = "";
		try
		{
			newText = await Git.ShowFileAsync(sha, path);
		}
		catch (ToolFailedException)
		{
			// Deleted in this commit, or the path is unknown at it (rename): fall back to
			// the whole commit as text.
			try
			{
				string patch = await Git.ShowCommitAsync(sha);
				OpenPatchDocument($"show:{sha}", $"commit {sha[..9]}", patch, sha);
			}
			catch (ToolFailedException)
			{
			}
			return;
		}
		try
		{
			oldText = await Git.ShowFileAsync($"{sha}^", path);
		}
		catch (ToolFailedException)
		{
			// Added in this commit (or rename): empty old side shows it as all-new.
		}
		var stub = new FileDiff(path, path, FileChangeKind.Modified, false, []);
		var vm = ShowDocument($"hist:{sha}:{path}", () =>
			new DiffDocumentViewModel(stub, DiffDocumentBuilder.Build(oldText, newText)) {
				Title = $"{Path.GetFileName(path)} @ {sha[..9]}",
				Historical = true,
				HistoricalSha = sha,
			});
		CliLog.Write("action", $"historical diff {sha[..9]} {path}");
	}

	/// <summary>Rebases a PR onto its target branch (server-side) without opening a
	/// review, for acting on a PR from the start page. Rewrites the PR branch - explicit
	/// user action only.</summary>
	public async Task RebasePrAsync(int number)
	{
		using var busy = Busy.Begin($"Rebasing #{number}");
		try
		{
			await Host.UpdateBranchAsync(number);
			StatusMessage?.Invoke($"#{number} rebased onto its target branch.");
		}
		catch (ToolFailedException ex)
		{
			StatusMessage?.Invoke($"Rebase of #{number} failed: {ExternalTool.Explain(ex)}");
		}
	}

	/// <summary>Rebases the current PR onto its target branch (server-side), then reopens
	/// the review on the new head. Rewrites the PR branch - explicit user action only.</summary>
	public async Task RebaseCurrentPrOnTargetAsync()
	{
		if (CurrentPr is not { } pr)
			return;
		using var busy = Busy.Begin($"Rebasing #{pr.Number} onto {pr.BaseRefName}");
		try
		{
			await Host.UpdateBranchAsync(pr.Number);
			StatusMessage?.Invoke($"#{pr.Number} rebased onto {pr.BaseRefName}; reloading the review...");
			// The API is asynchronous server-side; give the new head a moment to exist.
			await Task.Delay(TimeSpan.FromSeconds(3));
			await OpenPrAsync(pr.Number);
		}
		catch (ToolFailedException ex)
		{
			StatusMessage?.Invoke($"Rebase failed: {ExternalTool.Explain(ex)}");
		}
	}

	/// <summary>The checkout holding this branch, if it has uncommitted work. Reviewing a
	/// branch you are still editing should show what is on disk, not the last commit.</summary>
	async Task<string?> FindDirtyCheckoutAsync(string headRef, CancellationToken ct)
	{
		try
		{
			foreach (var checkout in await Git.ListWorktreesAsync(ct))
			{
				if (checkout.Branch != headRef || !await Git.IsDirtyAsync(checkout.Path, ct))
					continue;
				if (!await Git.IsBehindBranchAsync(checkout.Path, ct))
					return checkout.Path;
				CliLog.Write("action", $"local range: {checkout.Path} is behind {headRef}; "
					+ "its files are older commits, not uncommitted work, and are not read");
			}
		}
		catch (ToolFailedException)
		{
			// Worktree discovery is an enhancement; a review of the commit still works.
		}
		return null;
	}

	/// <summary>
	/// Points the semantic workspaces at the revision being displayed. They stay loaded
	/// for the review's head - reloading one per commit would mean a checkout and a
	/// solution load each step - so the files this commit touches are overlaid instead,
	/// which is what makes positions, symbols and occurrences agree with the text shown.
	/// </summary>
	internal async Task ApplyScopeSemanticsAsync()
	{
		if (BaseSha is not { } origin || HeadSha is not { } displayed)
			return;
		var headText = new Dictionary<string, string>(StringComparer.Ordinal);
		var originText = new Dictionary<string, string>(StringComparer.Ordinal);
		try
		{
			// Through the one reader rather than a process per file: stepping through a series
			// reads every changed file of every commit twice, and a commit touching fifty
			// files would otherwise spend a hundred processes on it.
			foreach (var file in Files.Where(f => !f.IsBinary))
			{
				if (file.Kind != FileChangeKind.Deleted
					&& await Blobs.ReadAsync(displayed, file.NewPath) is { } head)
				{
					headText[file.NewPath] = head;
				}
				if (file.Kind != FileChangeKind.Added
					&& await Blobs.ReadAsync(origin, file.OldPath) is { } before)
				{
					originText[file.OldPath] = before;
				}
			}
		}
		catch (ToolFailedException ex)
		{
			// Without the overlay the workspaces still answer, but about the review's head
			// rather than what is on screen - which is worth saying rather than leaving the
			// reader to wonder why a symbol resolves oddly.
			StatusMessage?.Invoke($"Semantics for this scope are the review's, not the scope's: {ExternalTool.Explain(ex)}");
			return;
		}
		Semantics?.SetTextOverlay(headText);
		BaseSemantics?.SetTextOverlay(originText);
		foreach (var language in languages)
		{
			language.Head.SetTextOverlay(headText);
			language.Base?.SetTextOverlay(originText);
		}
		SemanticsChanged?.Invoke();
	}

	/// <summary>Back to answering about the review's own head, on the way out of a scope.</summary>
	internal void ClearScopeSemantics()
	{
		foreach (var provider in AllProviders)
			provider.ClearTextOverlay();
	}

	/// <summary>
	/// Points the review at the range a scope is showing. Only <see cref="Scopes"/> calls this:
	/// which range is on screen is its decision, and the four things that describe one have to
	/// move together or the diff, its line index and the state file stop agreeing.
	/// </summary>
	internal void SetScopeContent(string baseSha, string headSha, IReadOnlyList<FileDiff> files)
	{
		BaseSha = baseSha;
		HeadSha = headSha;
		Files = files;
		changed = ChangedLines.From(files);
	}

	/// <summary>
	/// Rebuilds the window around a scope that has just changed what is being read: the change
	/// map goes (it described the last one), the open tabs are reopened on the new content, and
	/// the reader lands back in front of the tab they were in. Entering a scope, stepping
	/// through the series and leaving again all end here, because all three replace the diff
	/// under the same tabs.
	/// </summary>
	internal async Task RebuildForScopeAsync(string logLine)
	{
		ResetChangeMap();
		var open = CaptureOpenDocuments();
		CloseDocumentsExceptStart();
		CliLog.Write("action", logLine);
		// A draft hangs on a line of whatever revision was on screen when it was written, and a
		// scope changes which revision that is. Re-anchored here by content, before anything
		// draws a thread or submits one: awaited, because leaving a scope is the last thing a
		// submission does before posting, and posting a line number belonging to another
		// revision puts the remark on whatever text now sits at that number.
		await Comments.ReattachDraftsAsync(SessionToken);
		ReviewChanged?.Invoke();
		OpenOverview();
		await ReopenDocumentsAsync(open);
		ComputeChangeMapAsync(SessionToken).HandleExceptions();
	}

	/// <summary>Stops background work and releases the semantic providers. Process shutdown uses
	/// the quick path: cached worktrees are a disk-cache concern, and deleting them synchronously
	/// can hold the UI open while the app is trying to exit.</summary>
	public void Shutdown()
		=> ShutdownCoreAsync(cleanupWorktrees: false, cleanupTimeout: null).GetAwaiter().GetResult();

	/// <summary>Stops this workspace before another repository replaces it. Worktrees remain
	/// cached across a repository switch and are removed only on full application exit.</summary>
	public Task ShutdownAsync(bool cleanupWorktrees, TimeSpan? cleanupTimeout = null)
		=> ShutdownCoreAsync(cleanupWorktrees, cleanupTimeout);

	async Task ShutdownCoreAsync(bool cleanupWorktrees, TimeSpan? cleanupTimeout)
	{
		if (shutdown)
			return;
		shutdown = true;
		Factory?.Save();
		Factory?.CloseWindows();
		CliLog.Write("app", cleanupWorktrees
			? "stopping workspace and cleaning review worktrees"
			: "stopping workspace");
		string? headSha = HeadSha;
		string? baseSha = BaseWorktreePath is null ? null : BaseSha;
		sessionCts?.Cancel();
		CliLog.Write("app", "cancelled workspace background work");
		sessionCts?.Dispose();
		sessionCts = null;
		Blobs.Dispose();
		DisposeSemantics();
		CliLog.Write("app", "stopped semantic providers");
		if (cleanupWorktrees)
		{
			using var busy = Busy.Begin("Cleaning review worktrees");
			var cleanup = Task.Run(() => CleanupReviewWorktreesAsync(headSha, baseSha, CancellationToken.None));
			if (cleanupTimeout is null)
			{
				await cleanup;
			}
			else if (await Task.WhenAny(cleanup, Task.Delay(cleanupTimeout.Value)) == cleanup)
			{
				await cleanup;
			}
			else
			{
				CliLog.Write("worktree", $"review worktree cleanup still running after {cleanupTimeout.Value.TotalSeconds:0}s; closing anyway");
			}
		}
		CliLog.Write("app", "workspace stopped");
	}

	/// <summary>Head-side text of a file, or null when the head does not have it.</summary>
	async Task<string?> ReadFileAtHeadAsync(string relPath, CancellationToken ct = default)
	{
		if (DirtyWorktreePath is { } dir)
		{
			string absolute = Path.Combine(dir, relPath);
			if (File.Exists(absolute))
				return await File.ReadAllTextAsync(absolute, ct);
		}
		return HeadSha is { } head ? await Blobs.ReadAsync(head, relPath, ct) : null;
	}

	/// <summary>Head-side text of a file: read from the checkout under review when that is
	/// what the head means, else from the commit.</summary>
	public Task<string> ReadHeadFileAsync(string relPath, CancellationToken ct = default)
	{
		if (DirtyWorktreePath is { } dir)
		{
			string absolute = Path.Combine(dir, relPath);
			if (File.Exists(absolute))
				return File.ReadAllTextAsync(absolute, ct);
		}
		return Git.ShowFileAsync(HeadSha!, relPath, ct);
	}

	/// <summary>
	/// Opens a URL in whatever the desktop uses for it. Each platform has its own opener and
	/// naming only xdg-open meant every link in the app - the pull request, a comment, a
	/// commit - did nothing at all off Linux.
	/// </summary>
	public Task OpenUrlAsync(string url)
	{
		// "start" is a cmd builtin, not a program, and its first quoted argument is the
		// window title - hence the empty one before the URL.
		var (tool, args) = OperatingSystem.IsWindows() ? ("cmd", (string[])["/c", "start", "", url])
			: OperatingSystem.IsMacOS() ? ("open", [url])
			: ("xdg-open", [url]);
		return ExternalTool.RunAsync(tool, args, RepoPath);
	}

	/// <summary>
	/// Shows a folder in the desktop's file manager. Kept apart from opening a URL because the
	/// folder can be one the change under review named: cmd's start would read an ampersand in
	/// it as a second command, and macOS launches a folder called something.app - so Explorer
	/// gets the path itself, and Finder is asked to reveal rather than open.
	/// </summary>
	public Task OpenFolderAsync(string path)
	{
		// Explorer answers 1 after opening the window it was asked for.
		return OperatingSystem.IsWindows() ? ExternalTool.RunAsync("explorer", [path], RepoPath, okExitCodes: [0, 1])
			: OperatingSystem.IsMacOS() ? ExternalTool.RunAsync("open", ["-R", path], RepoPath)
			: ExternalTool.RunAsync("xdg-open", [path], RepoPath);
	}

	/// <summary>Opens a commit on the host in the browser.</summary>
	public Task<string> OpenCommitOnHostAsync(string sha)
		=> OpenOnHostAsync(Host.CommitUrlAsync(sha));

	/// <summary>Opens a pull request on the host in the browser.</summary>
	public Task<string> OpenPrOnHostAsync(int number)
		=> OpenOnHostAsync(Host.PrUrlAsync(number));

	/// <summary>Sends one of the host's own addresses to the platform opener, and says so when
	/// there is none - a clone whose origin is on neither host has no page to show.</summary>
	async Task<string> OpenOnHostAsync(Task<string?> address)
	{
		try
		{
			if (await address is not { Length: > 0 } url)
				return $"This repository is not on {HostName}.";
			await OpenUrlAsync(url);
			return "";
		}
		catch (ToolFailedException ex)
		{
			return $"Could not open {HostName}: {ExternalTool.Explain(ex)}";
		}
	}

	/// <summary>Opens the head (or base) worktree in VS Code, optionally at a file:line,
	/// for full IDE debugging of the reviewed revision. The source clone's .vscode is
	/// linked into the worktree so the user's own launch configs work there.</summary>
	public async Task OpenInVsCodeAsync(bool oldSide, string? relPath = null, int? line = null)
	{
		string? root = oldSide ? await EnsureBaseWorktreeAsync() : WorktreePath;
		if (root is null)
		{
			StatusMessage?.Invoke(oldSide && Scopes.InSinceLastPass
				? "The work since your last pass is read against a tree built for it, not a commit, so "
					+ "there is no base revision to check out. Press 'Whole change' to open the base side."
				: "No worktree yet - open a review first.");
			return;
		}
		LinkVsCodeConfig(root);
		List<string> args = [root];
		if (relPath is not null && line is not null)
			args.AddRange(["--goto", $"{Path.Combine(root, relPath)}:{line}"]);
		await ExternalTool.RunAsync("code", args, root);
		StatusMessage?.Invoke($"VS Code opened on the {(oldSide ? "base" : "head")} worktree.");
	}

	void LinkVsCodeConfig(string worktreeDir)
	{
		string source = Path.Combine(RepoPath, ".vscode");
		string target = Path.Combine(worktreeDir, ".vscode");
		if (!Directory.Exists(source) || Directory.Exists(target) || File.Exists(target))
			return;
		try
		{
			Directory.CreateSymbolicLink(target, source);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			CliLog.WriteException("vscode", "could not link .vscode", ex);
		}
	}

	/// <summary>True for repos with ILSpy's decompiler test-case layout; gates the
	/// fixtures-in-ILSpy action.</summary>
	public bool HasDecompilerTestCases
		=> Directory.Exists(Path.Combine(RepoPath, "ICSharpCode.Decompiler.Tests", "TestCases"));

	/// <summary>ILSpy-specific: opens the compiled fixture assemblies of every test case
	/// this change touches in the ILSpy UI built from the review head, so the reviewer can
	/// inspect the new decompilation interactively. Fixture assemblies are compiled next
	/// to their sources by the decompiler test suite, so a test run must have happened in
	/// the head worktree first.</summary>
	public async Task OpenAffectedFixturesInILSpyAsync()
	{
		if (WorktreePath is not { } root)
		{
			StatusMessage?.Invoke("No head worktree yet - open a review first.");
			return;
		}
		var fixtures = FixtureAssemblies.AffectedFixtures(Files.Select(f => f.Path));
		var assemblies = new List<string>();
		foreach (var (relDir, name) in fixtures)
		{
			string dir = Path.Combine(root, relDir);
			if (!Directory.Exists(dir))
				continue;
			assemblies.AddRange(Directory.EnumerateFiles(dir)
				.Where(f => FixtureAssemblies.IsAssemblyOf(name, Path.GetFileName(f)))
				.Order());
		}
		if (fixtures.Count == 0)
		{
			StatusMessage?.Invoke("This change touches no decompiler test cases.");
			return;
		}
		if (assemblies.Count == 0)
		{
			StatusMessage?.Invoke(
				"No compiled fixture assemblies found - run the decompiler tests first; they compile fixtures next to their sources.");
			return;
		}
		string apphost = Path.Combine(root, "ILSpy", "bin", "Debug", "net10.0",
			OperatingSystem.IsWindows() ? "ILSpy.exe" : "ILSpy");
		if (!File.Exists(apphost))
		{
			StatusMessage?.Invoke("Building ILSpy from the review head (first time only)...");
			try
			{
				// Pruning stays off, matching ILSpy's restore.ps1: its core libraries
				// restore in locked mode and fail against a pruned package graph.
				await ExternalTool.RunAsync("dotnet",
					["build", "ILSpy/ILSpy.csproj", "-p:RestoreEnablePackagePruning=false"],
					root, env: new Dictionary<string, string> { ["OPENSSL_ENABLE_SHA1_SIGNATURES"] = "1" });
			}
			catch (ToolFailedException ex)
			{
				StatusMessage?.Invoke($"ILSpy build failed: {ExternalTool.Explain(ex)}");
				return;
			}
		}
		var psi = new System.Diagnostics.ProcessStartInfo(apphost) {
			WorkingDirectory = root,
			UseShellExecute = false,
		};
		psi.Environment["OPENSSL_ENABLE_SHA1_SIGNATURES"] = "1";
		foreach (var assembly in assemblies)
			psi.ArgumentList.Add(assembly);
		System.Diagnostics.Process.Start(psi);
		StatusMessage?.Invoke(
			$"Opened {assemblies.Count} assembly(ies) of {fixtures.Count} affected fixture(s) in the head-built ILSpy.");
	}

	/// <summary>The start page document; owns the preparation overlay state. One instance
	/// for the workspace's lifetime - it is closed while a review is open and re-added on
	/// Close Review, keeping its subscriptions and the overlay binding intact.</summary>
	public Documents.StartDocumentViewModel? StartPage { get; private set; }

	public void OpenStart()
	{
		// A start page that sat behind a review is showing the branches and pull requests as
		// they were when it was built. Coming back to it - closing the review, or the menu -
		// is exactly when that is stale, so it re-reads. A page being created reads in its
		// own constructor and needs no second pass.
		bool stale = StartPage is not null;
		StartPage ??= new Documents.StartDocumentViewModel(this);
		StartPage.Activate();
		ShowDocument("start", () => StartPage);
		if (stale)
			StartPage.Refresh();
	}

	/// <summary>Ends the review session: background work cancelled, semantics released,
	/// state cleared, every review document closed and the start page back in front.</summary>
	/// <summary>
	/// Ends the review, asking first when drafts were never submitted. They are not lost by
	/// closing - the review's state keeps them, and they are there again when it is reopened
	/// - but someone who meant to send them would rather hear it now than discover it later.
	/// </summary>
	public async Task CloseReviewAsync()
	{
		var drafts = Comments.Drafts;
		if (drafts.Count > 0 && MainWindowOrNull() is { } owner)
		{
			int outdated = drafts.Count(d => d.CurrentLine is null);
			// Let the close button finish processing and the modal window paint before any
			// review cleanup can do synchronous filesystem work.
			await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
				static () => { }, Avalonia.Threading.DispatcherPriority.Render);
			bool close = await new ConfirmWindow("Close review",
				$"{drafts.Count} draft comment(s) have not been submitted"
					+ (outdated > 0 ? $" ({outdated} outdated)" : "") + ".\n\n"
					+ "Closing keeps them: they are stored with the review and will be here when you open it again.",
				"Close review").ShowDialog<bool>(owner);
			if (!close)
			{
				PostStatus($"Review left open; {drafts.Count} draft(s) still unsubmitted.");
				return;
			}
		}
		await CloseReviewCoreAsync();
	}

	/// <summary>
	/// Reads the review again at whatever its head is now. A review is a snapshot: it is taken
	/// when it is opened and nothing behind it moves it, so a push during the read left the
	/// only way to see it as closing the review and opening it again.
	///
	/// It goes through the same open the start page does, at the same PR number or the same
	/// pair of refs, which is what makes it a reload rather than a second thing to keep
	/// correct. Nothing recorded is lost: drafts and viewed flags live with the review, and a
	/// head that moved lands in the re-review carry-over, which keeps the flags of the files
	/// the new head did not touch and says what it invalidated.
	/// </summary>
	public async Task ReloadReviewAsync()
	{
		string? before = HeadSha;
		var open = CaptureOpenDocuments();
		// The range first: a branch review with a pull request attached has both, and reloading
		// it as the pull request would quietly replace the local commits with the pushed ones.
		if (LocalRange is { } local)
			await OpenLocalRangeAsync(local.Base, local.Head, CurrentPr?.Number);
		else if (CurrentPr is { } pr)
			await OpenPrAsync(pr.Number);
		else
			return;
		// A head that moved is reported by the carry-over, which knows what it kept; standing
		// still is the outcome nothing else would mention.
		await ReopenDocumentsAsync(open, rebuild: true);
		if (HeadSha == before)
			PostStatus($"Reloaded: the head is still {before?[..9]}.");
	}

	internal static Avalonia.Controls.Window? MainWindowOrNull()
		=> (Avalonia.Application.Current?.ApplicationLifetime
			as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;

	public void CloseReview() => CloseReviewCoreAsync().HandleExceptions();

	async Task CloseReviewCoreAsync()
	{
		using var busy = Busy.Begin("Closing review");
		// Let the busy indicator paint before cancellation and document teardown run.
		await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
			static () => { }, Avalonia.Threading.DispatcherPriority.Render);
		sessionCts?.Cancel();
		DisposeSemantics();
		CurrentPr = null;
		PrHeadSha = null;
		LocalRange = null;
		Scopes.Reset();
		DirtyWorktreePath = null;
		UncommittedFileCount = 0;
		BaseSha = null;
		HeadSha = null;
		Files = [];
		changed = ChangedLines.Empty;
		Coverage = null;
		Checks = null;
		Comments.Clear();
		LastPassHead = null;
		EarlierPasses = [];
		TouchedSinceLastPass = null;
		ResetChangeMap();
		WorktreePath = null;
		BaseWorktreePath = null;
		// Everything GitHub answered about the review that is going, including how old those
		// answers were. Both opens clear the same things; closing left them to be inherited by
		// whatever opened next.
		Reviewers = null;
		IssueUrlPrefix = null;
		snapshot = null;
		Offline = false;
		OfflineSince = null;
		history.Clear();
		CloseDocumentsExceptStart();
		OpenStart();
		ReviewReset?.Invoke();
		ReviewChanged?.Invoke();
		ReviewersChanged?.Invoke();
		SemanticsChanged?.Invoke();
		CoverageChanged?.Invoke();
		ChecksLoaded?.Invoke();
		CliLog.Write("action", "review closed");
	}

	/// <summary>
	/// The way out of an open that failed after the review's state was already replaced. The
	/// review that was there is gone and the new one is not whole - commits named, nothing
	/// loaded behind them - so neither can be left on screen. Closing is the one state that
	/// describes what the reader has: no review, and the start page to pick one from.
	/// </summary>
	void AbandonHalfOpenedReview(string what, Exception failure)
	{
		CliLog.Write("action", "open failed part-way; closing what it left behind");
		CloseReview();
		// Said here and not left to whoever asked for the open: a reload, a rebase or a
		// startup argument asks too, and none of them has anywhere to say it. The reader is
		// about to be looking at the start page and has to be told why.
		string reason = failure is ToolFailedException tool ? ExternalTool.Explain(tool) : failure.Message;
		StartPage?.ShowFailure(Stampeded.Documents.StartDocumentViewModel.OpenFailedTitle, $"Could not open {what}: {reason}");
	}

	async Task CleanupReviewWorktreesAsync(string? headSha, string? baseSha, CancellationToken ct)
	{
		var shas = new[] { headSha, baseSha }
			.OfType<string>()
			.Distinct(StringComparer.Ordinal)
			.ToList();
		if (shas.Count == 0)
			return;
		try
		{
			// The review's language servers were started in these worktrees and are still
			// being told to leave.
			await Task.Run(LspConnection.WaitForGoodbyes, ct);
			int removed = await Task.Run(() => Worktrees.RemoveAsync(shas, ct), ct);
			if (removed > 0)
				CliLog.Write("worktree", $"removed {removed} review worktree(s)");
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ToolFailedException)
		{
			CliLog.WriteException("worktree", "review worktree cleanup failed", ex);
		}
	}

	/// <summary>What was open before a scope switch or a reload rebuilt the review, so it can
	/// be put back.</summary>
	readonly record struct OpenDocuments(IReadOnlyList<string> Ids, string? Active);

	OpenDocuments CaptureOpenDocuments()
		=> new(
			[.. Documents?.VisibleDockables?.Select(d => d.Id).OfType<string>() ?? []],
			Documents?.ActiveDockable?.Id);

	/// <summary>
	/// Opens again what a rebuild closed, in the order it was open, and puts the reader back in
	/// front of the tab they were in. Switching to commit-by-commit or reloading after a push
	/// keeps the files, not only the review: the alternative is finding the way back to each
	/// one through the Explorer, which is the work the mode was entered to avoid.
	///
	/// A file the new view does not contain stays closed - the commit being read did not touch
	/// it, so there is no diff of it to show. Historical tabs - one commit's change, a patch, an
	/// interdiff - are not reopened either: they are snapshots of something other than the
	/// review, and nothing in the rebuilt review says what they held.
	/// </summary>
	async Task ReopenDocumentsAsync(OpenDocuments open, bool rebuild = false)
	{
		foreach (string id in open.Ids)
		{
			if (id == "review")
			{
				OpenReviewDocument();
				continue;
			}
			// "sbs:" ids were written by builds where side-by-side was a second document per
			// file; they name the same file and reopen as the one document it now has.
			if (!id.StartsWith("diff:", StringComparison.Ordinal) && !id.StartsWith("sbs:", StringComparison.Ordinal))
				continue;
			if (Files.FirstOrDefault(f => f.Path == id[(id.IndexOf(':') + 1)..]) is not { } file)
				continue;
			await OpenFileAsync(file, rebuild: rebuild);
		}
		// Every reopen activates what it opened, so without this the front tab is whichever
		// came last - an arbitrary file. The reader goes back to the tab they were in, or to
		// the overview when the new view has no diff of it: that one says what is now being
		// read, where an unrelated file only looks like the rebuild lost its place.
		if (Factory is null || Documents?.VisibleDockables is not { } tabs)
			return;
		var front = tabs.FirstOrDefault(d => d.Id == open.Active) ?? tabs.FirstOrDefault(d => d.Id == "overview");
		if (front is not null)
		{
			Factory.SetActiveDockable(front);
			Factory.SetFocusedDockable(Documents, front);
		}
	}

	void CloseDocumentsExceptStart()
	{
		if (Documents?.VisibleDockables is null || Factory is null)
			return;
		foreach (var dockable in Documents.VisibleDockables.ToList())
		{
			if (dockable.Id == "start")
				continue;
			if (dockable is Dock.Model.Mvvm.Controls.Document document)
				document.CanClose = true;
			Factory.CloseDockable(dockable);
		}
	}

	void CloseStartPage()
	{
		StartPage?.CancelBackgroundWork();
		if (Documents?.VisibleDockables?.FirstOrDefault(d => d.Id == "start") is { } start && Factory is not null)
			Factory.CloseDockable(start);
	}

	/// <summary>Opens (or refocuses) the review overview document.</summary>
	public void OpenOverview()
	{
		ShowDocument("overview", () => new Documents.OverviewDocumentViewModel(this));
		// So the key that got here also gets back: the overview handles it itself, and only
		// while it holds focus.
		Avalonia.Threading.Dispatcher.UIThread.Post(
			() => global::Stampeded.Documents.OverviewDocumentView.Current?.Focus(),
			Avalonia.Threading.DispatcherPriority.Loaded);
	}

	/// <summary>Closes the document tab in front, which is what its own X does.</summary>
	public void CloseActiveDocument()
	{
		if (Documents?.ActiveDockable is { } active && Factory is not null)
			Factory.CloseDockable(active);
	}

	/// <summary>Every comment of this review under the lines it is about, with the verdict.</summary>
	public void OpenReviewDocument()
		=> ShowDocument("review", () => new Documents.ReviewDocumentViewModel(this) { Title = "Review" });

	/// <summary>Two arbitrary texts side by side (e.g. base-vs-head test run outputs).</summary>
	public void OpenSideBySideText(string id, string title, string leftText, string rightText)
	{
		// Content is per-run: replace any previous document under this id instead of
		// reactivating it with stale text.
		if (Factory is not null && Documents?.VisibleDockables?.OfType<SideBySideDocumentViewModel>()
				.FirstOrDefault(d => d.Id == id) is { } stale)
		{
			Factory.CloseDockable(stale);
		}
		var stub = new FileDiff(title, title, FileChangeKind.Modified, false, []);
		ShowDocument(id, () => new SideBySideDocumentViewModel(stub, DiffDocumentBuilder.BuildPair(leftText, rightText)) {
			Title = title,
		});
	}

	/// <summary>Opens (or activates) a unified patch as a coloured diff tab. Historical:
	/// the document spans several files, so no line of it maps to a blob of the review.</summary>
	public void OpenPatchDocument(string id, string title, string patch, string sha)
	{
		var stub = new FileDiff(title, title, FileChangeKind.Modified, false, []);
		ShowDocument(id, () => new DiffDocumentViewModel(stub, PatchDocumentBuilder.Build(patch)) {
			Title = title,
			Historical = true,
			HistoricalSha = sha,
			IsPatch = true,
		});
	}

	/// <summary>Opens (or activates) a plain text document tab (CI logs, reports, ...).</summary>
	public void OpenTextDocument(string id, string title, string text)
	{
		ShowDocument(id, () => new TextDocumentViewModel(text) { Title = title });
	}

	public async Task OpenAdjacentFileAsync(int delta)
	{
		var order = ReadingOrder;
		if (order.Count == 0)
			return;
		int index = 0;
		var current = CurrentFile;
		if (current is not null)
		{
			int i = order.ToList().FindIndex(f => f.Path == current.Path);
			index = Math.Clamp(i + delta, 0, order.Count - 1);
			if (i >= 0 && index == i)
				return;
		}
		if (await OpenFileAsync(order[index], record: true) is { } opened)
			FocusEditorOf(opened);
	}

	/// <summary>
	/// Puts keyboard focus in a document's editor once the dock has shown it. The single-key
	/// review gestures are handled by the editor, so advancing to the next file without this
	/// leaves them dead until the mouse is used: activating a dockable decides what is
	/// visible, not what the keyboard talks to.
	/// </summary>
	static void FocusEditorOf(Documents.IDiffDocument document)
		=> Avalonia.Threading.Dispatcher.UIThread.Post(
			() => {
				if (document is DiffDocumentViewModel unified)
					global::Stampeded.Documents.DiffDocumentView.ViewFor(unified)?.FocusEditor();
			},
			Avalonia.Threading.DispatcherPriority.Loaded);

	public async Task ToggleViewedAndAdvanceAsync()
	{
		var file = CurrentFile;
		if (file is null)
		{
			// Pressed where there is no file to mark - the overview, or a tab that is not a
			// diff. The key means "on to the next thing to read" wherever it is pressed, and
			// from here that is the first file still unread. With nothing left unread there is
			// nothing to go on to, and opening a file that was already read would be a loop.
			if (FirstUnread() is { } start && await OpenFileAsync(start, record: true) is { } opened)
			{
				FocusEditorOf(opened);
			}
			else if (Files.Count > 0)
			{
				// Nothing left to read is the end of the pass wherever the key was pressed,
				// and what follows a pass is saying something about it.
				OpenReviewDocument();
				StatusMessage?.Invoke($"All {Files.Count} file(s) here are marked viewed.");
			}
			return;
		}
		bool viewed = !Store.IsViewed(file.Path);
		Store.SetViewed(file.Path, viewed);
		ViewedChanged?.Invoke(file.Path, viewed);
		if (!viewed)
			return;
		// The end of what is being read: the last file of the list, or the last one of it that
		// was still unread. Either way there is nothing left below to advance into, and an
		// advance would silently do nothing - leaving 'v' pressed once more to un-view the
		// file just finished.
		var order = ReadingOrder;
		if (order.Count > 0 && (order[^1].Path == file.Path || order.All(f => Store.IsViewed(f.Path))))
		{
			await FinishReadingAsync();
			return;
		}
		await OpenAdjacentFileAsync(1);
	}

	/// <summary>
	/// What follows the last file of what is being read: the next commit while a series is
	/// being stepped through, and the page where a verdict is given when there is nothing after
	/// it. Both keys that reach the end of the list end here - 'v' on the last file and 'n' off
	/// the end of it - so a change reads the same way whichever one walks it, in whichever
	/// scope. The scopes used to disagree: only the commit-by-commit one carried on to what
	/// came next, and only 'v' asked.
	/// </summary>
	public async Task FinishReadingAsync()
	{
		if (Scopes.Commit is not null)
		{
			int unread = Files.Count(f => !Store.IsViewed(f.Path));
			if (Scopes.CommitIndex + 1 < Scopes.Series.Count)
			{
				await Scopes.StepCommitAsync(1);
				// Straight into the next commit's first file. Stepping on its own opens the
				// overview, which is right when the step was asked for - the message is worth
				// reading before the diff - but reading the series through is one continuous
				// pass, and a stop at the overview between every commit is a key pressed for
				// nothing.
				if (ReadingOrder is [var firstOfCommit, ..] && await OpenFileAsync(firstOfCommit, record: true) is { } first)
					FocusEditorOf(first);
				if (unread > 0)
					StatusMessage?.Invoke($"Moved on with {unread} file(s) of that commit still unread.");
				return;
			}
			// The series is read: the next thing is the verdict. Leaving the scope first is
			// part of that - a review is submitted for the whole change, so a verdict page
			// reached while still inside one commit is a page whose buttons cannot work.
			await Scopes.ExitAsync();
			OpenReviewDocument();
			StatusMessage?.Invoke("Last commit read; back to the whole change, where the verdict is given.");
			return;
		}
		OpenReviewDocument();
		int viewed = Files.Count(f => Store.IsViewed(f.Path));
		StatusMessage?.Invoke(viewed == Files.Count
			? $"All {Files.Count} file(s) read; this is where the verdict is given."
			: $"Last file read; {viewed} of {Files.Count} viewed.");
	}

	/// <summary>The file a pass continues at: the first one not marked viewed. Null once every
	/// one of them has been - a pass that is over has nowhere to continue.</summary>
	FileDiff? FirstUnread() => ReadingOrder.FirstOrDefault(f => !Store.IsViewed(f.Path));

	string? fileBeforeOverview;

	/// <summary>
	/// Swaps between the overview and the file being read, one key both ways. Looking up what
	/// the change is about mid-file is a glance, not a navigation: coming back has to land
	/// where it left, and picking the file out of the list again is not that.
	/// </summary>
	public async Task ToggleOverviewAsync()
	{
		if (Documents?.ActiveDockable is OverviewDocumentViewModel)
		{
			var back = Files.FirstOrDefault(f => f.Path == fileBeforeOverview)
				// Nothing to return to (the file went away with a reload, or the overview was
				// the first thing opened): the file to read is the first unread one, or simply
				// the first - this key always lands back in a file.
				?? FirstUnread() ?? Files.FirstOrDefault();
			if (back is not null && await OpenFileAsync(back) is { } opened)
				FocusEditorOf(opened);
			return;
		}
		fileBeforeOverview = CurrentFile?.Path;
		OpenOverview();
	}

	public void SetViewed(string path, bool viewed)
	{
		if (Store.IsViewed(path) == viewed)
			return;
		Store.SetViewed(path, viewed);
		ViewedChanged?.Invoke(path, viewed);
	}

	#region Semantic navigation

	/// <summary>The workspace serving one side of a diff: head for context/added lines,
	/// base for removed lines.</summary>
	public ISemanticProvider? SemanticsFor(bool oldSide) => oldSide ? BaseSemantics : Semantics;

	/// <summary>
	/// The provider for one file of one side. A review is not answered by one thing any more:
	/// C# comes from Roslyn (in this process or a server of its own) and a .py from whatever
	/// Python server was found, so which provider answers depends on what is being asked
	/// about. Files no server here serves fall back to the primary one, which will not know
	/// them and says so the same way it says it about anything else.
	/// </summary>
	public ISemanticProvider? SemanticsFor(bool oldSide, string relPath)
	{
		string extension = Path.GetExtension(relPath);
		foreach (var language in languages)
		{
			if (language.Extensions.Contains(extension))
				return oldSide ? language.Base : language.Head;
		}
		return CSharpExtensions.Contains(extension) ? SemanticsFor(oldSide) : null;
	}

	/// <summary>
	/// What the primary provider is about. Without this a .json or a .md would be handed to
	/// Roslyn, which answers nothing about it - the same silence as "still loading", and the
	/// reader is told the wrong one of the two.
	/// </summary>
	static readonly IReadOnlySet<string> CSharpExtensions =
		new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".cs", ".csx" };

	/// <summary>The servers answering for languages other than the primary one, for a status
	/// line that would otherwise call a review ready while one of them is still starting.</summary>
	public IEnumerable<(string Name, ISemanticProvider Provider)> OtherLanguageProviders(bool oldSide)
		=> languages
			.Select(l => oldSide ? l.Base : l.Head)
			.OfType<ISemanticProvider>()
			.Select(p => (p.StateDetail.Split(':')[0], p));

	/// <summary>Why a file cannot be asked about at all: no server here reads its language,
	/// or one does and this side of the review has no checkout for it.</summary>
	string NoProviderMessage(string relPath, bool oldSide)
	{
		string extension = Path.GetExtension(relPath);
		bool hasHead = languages.Any(l => l.Extensions.Contains(extension))
			|| CSharpExtensions.Contains(extension);
		return hasHead && oldSide
			? $"Nothing reads the base side of {extension} files in this review."
			: $"Nothing here reads {(extension.Length > 0 ? extension : Path.GetFileName(relPath))} files.";
	}

	/// <summary>One language's pair of providers, head and base.</summary>
	sealed record LanguageProviders(IReadOnlySet<string> Extensions, ISemanticProvider Head, ISemanticProvider? Base);

	readonly List<LanguageProviders> languages = [];

	/// <summary>Every provider serving this review, for the things that concern all of them:
	/// scope overlays, disposal, and whether anything is still loading.</summary>
	IEnumerable<ISemanticProvider> AllProviders => new[] { Semantics, BaseSemantics }
		.Concat(languages.SelectMany(l => new[] { l.Head, l.Base }))
		.OfType<ISemanticProvider>();

	/// <summary>Whether C# is answered by the Roslyn language server rather than by a
	/// workspace in this process. Off by default: the out-of-process path is younger, and
	/// the in-process one is what every review has been read with so far.</summary>
	static bool CSharpOutOfProcess
		=> string.Equals(Environment.GetEnvironmentVariable("STAMPEDED_SEMANTICS"), "lsp",
			StringComparison.OrdinalIgnoreCase);

	async Task LoadCSharpInProcessAsync(string baseSha, CancellationToken ct)
	{
		var semantics = new RoslynWorkspaceService();
		Semantics = semantics;
		semantics.StateChanged += () => SemanticsChanged?.Invoke();
		using (Busy.Begin("Loading semantics (head)", ct, out var load))
		{
			string? chosen = BuildSolutionPreference.For(RepoPath);
			try
			{
				await Task.Run(() => semantics.LoadAsync(WorktreePath!, chosen, load), load);
			}
			catch (OperationCanceledException) when (!ct.IsCancellationRequested)
			{
				// Stopped from the busy bar, which is a restore or a solution load called off
				// and not the review: it goes on with what a parse alone can answer.
				StatusMessage?.Invoke("Stopped loading the solution: C# is read from syntax only. "
					+ "Open the review again to load it.");
				await Task.Run(() => semantics.LoadSyntaxOnly(WorktreePath!, ct), ct);
			}
		}
		// The base-side workspace powers navigation FROM removed lines. It is the head's own
		// compilation with the review's files reading as they did before, taken from the
		// object database - the two revisions differ in exactly those files, so a second
		// checkout, restore and design-time build would spend minutes to arrive at the same
		// answers.
		var baseSemantics = new RoslynWorkspaceService();
		BaseSemantics = baseSemantics;
		baseSemantics.StateChanged += () => SemanticsChanged?.Invoke();
		using (Busy.Begin("Reading the base side"))
		{
			var (replaced, removed, added) = await Task.Run(
				() => BaseSideTextsAsync(baseSha, ct), ct);
			// Deriving a Roslyn solution walks the changed documents and projects. Keep that
			// synchronous work off the UI thread; on a large PR it can otherwise stall input
			// while the status bar continues to say "Reading the base side".
			await Task.Run(() => baseSemantics.LoadFrom(semantics, replaced, removed, added), ct);
		}
	}

	/// <summary>
	/// The same two sides, from the Roslyn server. Both come off one connection: the base
	/// side is derived from the head's compilation inside the server, and a URI says which
	/// of the two a request is about.
	/// </summary>
	async Task LoadCSharpOverLspAsync(string baseSha, CancellationToken ct)
	{
		if (LanguageServers.Roslyn() is not { } spec)
		{
			StatusMessage?.Invoke("STAMPEDED_SEMANTICS=lsp, but the Roslyn language server was not found.");
			await LoadCSharpInProcessAsync(baseSha, ct);
			return;
		}
		using var busy = Busy.Begin("Starting the Roslyn language server");
		try
		{
			// The solution the reader picked for this repository, which the server would
			// otherwise choose for itself and possibly differently.
			var connection = await LspConnection.StartAsync(spec, WorktreePath!, ct,
				initializationOptions: new { solution = BuildSolutionPreference.For(RepoPath) });
			var head = new LspSemanticProvider(connection, WorktreePath!, spec.Name);
			head.StateChanged += () => SemanticsChanged?.Invoke();
			Semantics = head;
			var (replaced, removed, added) = await Task.Run(
				() => BaseSideTextsAsync(baseSha, ct), ct);
			// No deadline: the server answers this once its own solution has loaded, and that
			// takes as long as a solution takes. Giving up on it would abandon a base side that
			// was going to arrive.
			await connection.RequestAsync("stampeded/loadBase", new { replaced, removed, added },
				timeout: null, ct);
			BaseSemantics = new LspSemanticProvider(connection, WorktreePath!, spec.Name + " (base)") {
				UriSide = "base",
			};
		}
		catch (ToolFailedException ex)
		{
			StatusMessage?.Invoke($"The Roslyn language server did not start ({ExternalTool.Explain(ex)}); reading in process.");
			await LoadCSharpInProcessAsync(baseSha, ct);
		}
	}

	/// <summary>
	/// A server per other language the review actually touches. Only started for languages
	/// with changed files: a repository with one .py or .cpp in it should not pay for that
	/// server on every review, and a server that is never asked anything is a process nobody
	/// can account for.
	/// </summary>
	async Task LoadOtherLanguagesAsync(CancellationToken ct)
	{
		try
		{
			var extensions = Files.Select(f => Path.GetExtension(f.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
			bool startedAny = false;
			foreach (var (language, languageExtensions) in LanguageServers.ExtensionsByLanguage)
			{
				if (!extensions.Overlaps(languageExtensions))
					continue;
				startedAny = true;
				if (language == "python")
					await LoadPythonAsync(languageExtensions, ct);
				else if (language == "cpp")
					await LoadConfiguredLanguageAsync("C++", LanguageServers.Cpp(RepoPath), languageExtensions, ct);
			}
			if (!startedAny)
			{
				// Said out loud, because the alternative is a reader wondering why a tool that
				// claims to read more than C# is not reading theirs.
				CliLog.Write("semantics", "no extra-language server for this review ("
					+ $"{Files.Count} changed file(s): {string.Join(", ", extensions.Order())})");
			}
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested)
		{
			CliLog.Write("semantics", "extra-language server startup cancelled");
		}
	}

	async Task LoadPythonAsync(IReadOnlySet<string> extensions, CancellationToken ct)
	{
		var spec = LanguageServers.Python();
		if (spec is not null && await TryStartLanguageAsync(spec, extensions, ct, PythonOptions()))
			return;
		// Either there was nothing to start or what there was did not run; both leave the
		// review unable to read its own Python, so a server is installed rather than asked
		// for. It goes into this tool's cache, which is also where it is looked for next time.
		try
		{
			LspServerSpec? installed;
			using (Busy.Begin("Installing a Python language server", ct, out var install))
				installed = await LanguageServers.InstallPythonAsync(RepoPath, install);
			if (installed is not null && await TryStartLanguageAsync(installed, extensions, ct, PythonOptions()))
				return;
		}
		catch (OperationCanceledException) when (!ct.IsCancellationRequested)
		{
			StatusMessage?.Invoke("Stopped installing a Python language server: no Python semantics for this review.");
			return;
		}
		StatusMessage?.Invoke("No Python semantics for this review - see the Log pane");
		Avalonia.Threading.Dispatcher.UIThread.Post(() => Factory?.ShowPane("Log"));
	}

	async Task LoadConfiguredLanguageAsync(string name, LspServerSpec? spec, IReadOnlySet<string> extensions,
		CancellationToken ct)
	{
		if (spec is not null && await TryStartLanguageAsync(spec, extensions, ct))
			return;
		StatusMessage?.Invoke($"No {name} semantics for this review - see the Log pane");
		Avalonia.Threading.Dispatcher.UIThread.Post(() => Factory?.ShowPane("Log"));
	}

	(LanguageOptions Options, Func<string, object?> Settings) PythonOptions()
	{
		// Resolved against the repository rather than the worktree: a virtual environment is not
		// committed, so the checkout under review never has one, and the reader's own does.
		string? interpreter = PythonEnvironment.InterpreterFor(RepoPath);
		return (new LanguageOptions(PythonEnvironment.InitializationOptions(interpreter)),
			section => PythonEnvironment.SettingsFor(section, interpreter));
	}

	sealed record LanguageOptions(object? InitializationOptions = null);

	/// <summary>
	/// Starts one language server per side and hangs both on the review. False when the server
	/// did not run, which is a thing to try another server about rather than to fail on.
	/// </summary>
	async Task<bool> TryStartLanguageAsync(LspServerSpec spec, IReadOnlySet<string> extensions,
		CancellationToken ct, (LanguageOptions Options, Func<string, object?> Settings)? configuration = null)
	{
		var review = ct;
		using var busy = Busy.Begin($"Starting {spec.Name}", review, out ct);
		LspSemanticProvider? head = null;
		LspSemanticProvider? baseSide = null;
		bool attached = false;
		try
		{
			var options = configuration?.Options.InitializationOptions;
			var settings = configuration?.Settings;
			head = new LspSemanticProvider(
				await LspConnection.StartAsync(spec, WorktreePath!, ct, options, settings),
				WorktreePath!, spec.Name);
			head.StateChanged += () => SemanticsChanged?.Invoke();
			// The base side is a second server on a checkout of the base revision: a language
			// server holds one text per file, so the two revisions cannot be one process.
			if (await EnsureBaseWorktreeAsync(ct) is { } baseTree)
			{
				baseSide = new LspSemanticProvider(
					await LspConnection.StartAsync(spec, baseTree, ct, options, settings),
					baseTree, spec.Name + " (base)");
			}
			ct.ThrowIfCancellationRequested();
			languages.Add(new LanguageProviders(extensions, head, baseSide));
			attached = true;
			if (Scopes.InScope)
				await ApplyScopeSemanticsAsync();
			else if (DirtyWorktreePath is not null)
				await ApplyDirtySemanticsAsync(ct);
			else
				SemanticsChanged?.Invoke();
			return true;
		}
		catch (ToolFailedException ex)
		{
			CliLog.WriteException(spec.Name,
				$"did not start. Command was: {spec.Executable} {string.Join(' ', spec.Arguments)}", ex);
			return false;
		}
		catch (OperationCanceledException) when (!review.IsCancellationRequested)
		{
			// Stopped from the busy bar. Answering "it did not run" would have the caller try
			// the next server, or install one, which is the opposite of what was asked for.
			StatusMessage?.Invoke($"Stopped starting {spec.Name}: its language is read without semantics in this review.");
			return true;
		}
		finally
		{
			if (!attached)
			{
				baseSide?.Dispose();
				head?.Dispose();
			}
		}
	}

	void DisposeSemantics()
	{
		foreach (var provider in AllProviders)
			provider.Dispose();
		languages.Clear();
		Semantics = null;
		BaseSemantics = null;
	}

	static bool IsReady(ISemanticProvider? sem)
		=> sem is { State: SemanticState.Ready or SemanticState.SyntaxOnly };

	/// <summary>Whether head-side semantics have finished loading. A review opens as soon as
	/// its diff is read, so the commands that need a compilation are offered only once there
	/// is one: asked earlier they cannot answer "not yet", only "no definition found", which
	/// reads as a fact about the code.</summary>
	public bool SemanticsReady => IsReady(Semantics);

	async Task<SymbolRef?> SymbolAtAsync(bool oldSide, string relPath, int line, int column)
	{
		var sem = SemanticsFor(oldSide, relPath);
		if (sem is null)
		{
			StatusMessage?.Invoke(NoProviderMessage(relPath, oldSide));
			return null;
		}
		if (!IsReady(sem))
		{
			StatusMessage?.Invoke(oldSide
				? "Base-side semantics are still loading; navigation from removed lines is not available yet."
				: "Semantics are still loading; navigation is not available yet.");
			return null;
		}
		int? position = await sem!.GetPositionAsync(relPath, line, column, SessionToken);
		if (position is null)
		{
			CliLog.Write("semantics", $"{relPath}:{line},{column} is not a position "
				+ $"{sem.StateDetail} has a file for");
			return null;
		}
		var symbol = await sem.GetSymbolAtAsync(relPath, position.Value, SessionToken);
		// A command that answers nothing has to say which nothing it was: no symbol under the
		// caret reads exactly like a definition that could not be found, and a reader deciding
		// whether their tool is broken cannot tell those apart from silence.
		if (symbol is null)
			CliLog.Write("semantics", $"nothing to resolve at {relPath}:{line},{column}");
		return symbol;
	}

	/// <summary>Go to definition of the symbol at a blob (line, column). For removed lines
	/// this resolves in the BASE workspace and navigation lands in base-side views.</summary>
	public async Task NavigateToDefinitionAsync(string relPath, int line, int column, bool oldSide, NavEntryOrigin origin)
	{
		var sem = SemanticsFor(oldSide, relPath);
		var symbol = await SymbolAtAsync(oldSide, relPath, line, column);
		if (symbol is null)
			return;
		var location = await sem!.GetDefinitionAsync(symbol, SessionToken);
		if (location is null)
		{
			CliLog.Write("action", $"goto definition: nothing for '{symbol.Name}' at "
				+ $"{relPath}:{line},{column}{(oldSide ? " (base)" : "")}");
			await OpenDecompiledDefinitionAsync(sem, symbol, origin);
			return;
		}
		string? targetRel = sem.ToRelativePath(location.FilePath);
		if (targetRel is null)
		{
			OpenDefinitionOutsideTheTree(location, symbol, origin);
			return;
		}
		CliLog.Write("action", $"goto definition: {targetRel}:{location.Line}{(oldSide ? " (base)" : "")}");
		RecordOrigin(origin);
		await NavigateToFileLineAsync(targetRel, location.Line, oldSide, record: true);
	}

	/// <summary>
	/// A definition in a file the review does not contain: a package in the environment the
	/// project is analysed against, a generated file kept elsewhere. It is opened read-only,
	/// as a decompiled type is, because the alternative was pressing F12 on a call into a
	/// dependency and having nothing at all happen.
	/// </summary>
	void OpenDefinitionOutsideTheTree(SymbolLocation location, SymbolRef symbol, NavEntryOrigin origin)
	{
		if (!File.Exists(location.FilePath))
		{
			StatusMessage?.Invoke($"'{symbol.Name}' is defined in {location.FilePath}, which is not part of this review.");
			return;
		}
		string text;
		try
		{
			text = File.ReadAllText(location.FilePath);
		}
		catch (IOException ex)
		{
			CliLog.WriteException("action", $"reading {location.FilePath} failed", ex);
			StatusMessage?.Invoke($"{location.FilePath} could not be read: {ex.Message}");
			return;
		}
		string id = "source:" + location.FilePath;
		var vm = ShowDocument(id, () => {
			var doc = DiffDocumentViewModel.ForSource(location.FilePath, text);
			doc.Title = Path.GetFileName(location.FilePath);
			doc.TabTooltipOverride = location.FilePath;
			return doc;
		});
		if (vm is null)
			return;
		CliLog.Write("action", $"goto definition: {location.FilePath}:{location.Line} (outside the review)");
		RecordOrigin(origin);
		history.Record(new NavEntry(id, location.Line, false));
		vm.RequestCaret(location.Line);
	}

	/// <summary>Definition view for a symbol without source: decompile its top-level
	/// containing type from the referenced assembly and jump to the member.</summary>
	async Task OpenDecompiledDefinitionAsync(ISemanticProvider sem, SymbolRef symbol, NavEntryOrigin origin)
	{
		// Only a provider with real metadata behind it can answer this; a language server
		// knows about files, and a symbol without source has none.
		var target = sem is IDecompileTargets targets
			? await targets.GetDecompileTargetAsync(symbol, SessionToken)
			: null;
		if (target is null)
		{
			StatusMessage?.Invoke($"'{symbol.Name}' has no source and its defining assembly could not be resolved.");
			return;
		}
		using var busy = Busy.Begin($"Decompiling {target.TypeName}");
		try
		{
			var result = await Task.Run(() => DecompilationService.DecompileType(
				target.AssemblyPath, target.ReflectionName, target.MetadataToken));
			string id = $"decomp:{target.ReflectionName}";
			var vm = ShowDocument(id, () => {
				var doc = DiffDocumentViewModel.ForSource(target.TypeName + ".cs", result.Text);
				doc.Title = target.TypeName + " [decompiled]";
				return doc;
			});
			if (vm is null)
				return;
			CliLog.Write("action", $"decompiled {target.ReflectionName} ({Path.GetFileName(target.AssemblyPath)}) -> line {result.MemberLine}");
			RecordOrigin(origin);
			history.Record(new NavEntry(id, result.MemberLine, false));
			vm.RequestCaret(result.MemberLine);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			CliLog.WriteException("action", $"decompiling {target.ReflectionName} failed", ex);
			StatusMessage?.Invoke($"Decompiling {target.TypeName} failed: {ex.Message}");
			CliLog.WriteException("action", $"decompile {target.ReflectionName} FAILED", ex);
		}
	}

	public async Task ShowReferencesAtAsync(string relPath, int line, int column, bool oldSide)
	{
		var sem = SemanticsFor(oldSide, relPath);
		var symbol = await SymbolAtAsync(oldSide, relPath, line, column);
		if (symbol is null)
			return;
		var hits = await sem!.FindReferencesAsync(symbol, SessionToken);
		var items = hits
			.Select(h => (Rel: sem.ToRelativePath(h.FilePath), Hit: h))
			.Where(x => x.Rel is not null)
			.Select(x => new ReferenceItem(
				x.Rel!, x.Hit.Line, x.Hit.LineText,
				!oldSide && changed.IsAdded(x.Rel!, x.Hit.Line),
				oldSide))
			.ToList();
		ReferencesAvailable?.Invoke(symbol.Name + (oldSide ? " (base)" : ""), items);
		Factory?.ShowPane("References");
	}

	/// <summary>Root of a call graph: the symbol at a blob position, named for display.</summary>
	public sealed record CallRoot(string Display, string RelPath, int Line, int Column, bool OldSide);

	public event Action<CallRoot>? CallGraphRequested;

	public event Action<string>? CallGraphFailed;

	/// <summary>Asks the call-graph pane to root itself at a blob position.</summary>
	public async Task RequestCallGraphAsync(string relPath, int line, int column, bool oldSide)
	{
		var sem = SemanticsFor(oldSide, relPath);
		if (sem is null)
		{
			CallGraphFailed?.Invoke(NoProviderMessage(relPath, oldSide));
			return;
		}
		if (!IsReady(sem))
		{
			CallGraphFailed?.Invoke("Semantics are not loaded yet, so calls cannot be resolved.");
			return;
		}
		var symbol = await sem!.GetSymbolOnLineAsync(relPath, line, column, SessionToken);
		if (symbol is null)
		{
			CallGraphFailed?.Invoke($"No symbol found on {System.IO.Path.GetFileName(relPath)}:{line}.");
			return;
		}
		CallGraphRequested?.Invoke(new CallRoot(symbol.Display, relPath, line, column, oldSide));
	}

	/// <summary>One level of the call hierarchy at a blob position. Paths come back
	/// repo-relative, and nodes outside the worktree (or without source) cannot be
	/// expanded further.</summary>
	public async Task<IReadOnlyList<CallGraphItem>> GetCallsAsync(
		string relPath, int line, int column, bool oldSide, CallDirection direction)
	{
		var sem = SemanticsFor(oldSide, relPath);
		if (!IsReady(sem))
			return [];
		var symbol = await sem!.GetSymbolOnLineAsync(relPath, line, column, SessionToken);
		if (symbol is null)
			return [];
		var nodes = await sem.GetCallsAsync(symbol, direction, SessionToken);
		return nodes
			.Select(n => new CallGraphItem(
				n,
				n.FilePath is null ? null : sem.ToRelativePath(n.FilePath),
				oldSide,
				IsChangedMember(n.FilePath is null ? null : sem.ToRelativePath(n.FilePath), n.Display),
				[.. n.Sites
					.Select(s => (Rel: sem.ToRelativePath(s.FilePath), Site: s))
					.Where(x => x.Rel is not null)
					.Select(x => new CallSiteItem(x.Rel!, x.Site.Line, x.Site.Preview, oldSide))]))
			.ToList();
	}

	/// <summary>Whether this member is one the review changes. The change map names
	/// members in the same display format, so they compare directly.</summary>
	public bool IsChangedMember(string? relPath, string display)
		=> relPath is { Length: > 0 }
			&& ChangeMap.Any(e => e.RelPath == relPath && e.Display == display);

	/// <summary>One call, at a repo-relative position.</summary>
	public sealed record CallSiteItem(string RelPath, int Line, string Preview, bool OldSide);

	/// <summary>A call-graph node paired with the repo-relative paths it lives at.</summary>
	public sealed record CallGraphItem(
		CallNode Node, string? RelPath, bool OldSide, bool IsChanged, IReadOnlyList<CallSiteItem> Sites)
	{
		public bool CanExpand => RelPath is { Length: > 0 };

		public string Display => Sites.Count > 1 ? $"{Node.Display}  ({Sites.Count}x)" : Node.Display;

		public string Detail => RelPath is { Length: > 0 } path
			? $"{Node.ContainingType}  -  {path}:{Node.Line}"
			: $"{Node.ContainingType}  -  no source";
	}

	/// <summary>Occurrences of the symbol at the given blob position within its own file.</summary>
	public async Task<IReadOnlyList<SemanticToken>> FindOccurrencesAsync(string relPath, int line, int column, bool oldSide)
	{
		var sem = SemanticsFor(oldSide, relPath);
		var symbol = await SymbolAtAsync(oldSide, relPath, line, column);
		if (symbol is null)
			return [];
		return await sem!.FindOccurrencesInFileAsync(symbol, relPath, SessionToken);
	}

	/// <summary>
	/// Every file the head revision has, repository-relative, read once per head. The list is
	/// the revision's rather than a checkout's, so it holds before a worktree exists and never
	/// offers a file that only some working tree has.
	/// </summary>
	public async Task<IReadOnlyList<string>> ListHeadFilesAsync(CancellationToken ct = default)
	{
		if (HeadSha is not { } head)
			return [];
		if (headFiles is { } cached && headFilesFor == head)
			return cached;
		try
		{
			var files = await Git.ListFilesAsync(head, ct);
			headFiles = files;
			headFilesFor = head;
			return files;
		}
		catch (ToolFailedException)
		{
			// A revision the object database cannot list is one nothing else could read
			// either; the caller shows what it has.
			return [];
		}
	}

	/// <summary>Source declarations matching a name pattern, for going to one. Answers empty
	/// while semantics are still loading rather than waiting for them: this runs against every
	/// keystroke, and a box that stops responding is worse than one that fills in late.</summary>
	public Task<IReadOnlyList<DeclarationHit>> FindDeclarationsAsync(
		string pattern, int max, CancellationToken ct)
		=> IsReady(Semantics)
			? Semantics!.FindDeclarationsAsync(pattern, max, ct)
			: Task.FromResult<IReadOnlyList<DeclarationHit>>([]);

	IReadOnlyList<string>? headFiles;
	string? headFilesFor;

	/// <summary>Opens (or activates) a file at a blob line. Head side: the review diff when
	/// the file is in the PR, else a head source view. Base side: the review diff mapped via
	/// the old line, else a base source view.</summary>
	public async Task NavigateToFileLineAsync(string relPath, int fileLine, bool oldSide, bool record)
	{
		Documents.IDiffDocument? vm;
		var fileDiff = oldSide
			? Files.FirstOrDefault(f => f.OldPath == relPath)
			: Files.FirstOrDefault(f => f.Path == relPath);
		if (fileDiff is not null)
		{
			vm = await OpenFileAsync(fileDiff);
		}
		else
		{
			// Read from the object database rather than a checkout: the revision is what the
			// file is wanted at, and a review has one of those before it has anywhere on disk.
			string? text = oldSide
				? BaseSha is { } baseSha ? await Blobs.ReadAsync(baseSha, relPath) : null
				: await ReadFileAtHeadAsync(relPath);
			if (text is null)
			{
				StatusMessage?.Invoke($"{relPath} is not in the {(oldSide ? "base" : "head")} revision.");
				return;
			}
			string prefix = oldSide ? "srcbase:" : "src:";
			vm = ShowDocument(prefix + relPath, () => {
				var source = DiffDocumentViewModel.ForSource(relPath, text);
				if (oldSide)
					source.Title = source.Title + " @ base";
				return source;
			});
		}
		if (vm is null)
			return;
		if (record && vm.Id is { Length: > 0 } dockableId)
			history.Record(new NavEntry(dockableId, fileLine, oldSide));
		vm.RequestCaret(fileLine, oldSide);
	}

	public readonly record struct NavEntryOrigin(string DockableId, int BlobLine, bool OldSide);

	void RecordOrigin(NavEntryOrigin origin)
		=> history.Record(new NavEntry(origin.DockableId, origin.BlobLine, origin.OldSide, Scopes.ScopeKey));

	/// <summary>
	/// Writes down where the reader is, before they are taken somewhere else. Where they are
	/// includes the line they had reached, which is why the entry is rewritten rather than
	/// pushed when it is the one already current: an entry recorded when the document opened
	/// says line 1, and coming back to line 1 of a file someone read halfway is not coming
	/// back at all.
	/// </summary>
	internal void RecordCurrentPosition()
	{
		if (Documents?.ActiveDockable?.Id is not { Length: > 0 } id)
			return;
		var caret = Documents.ActiveDockable?.Id == id
			&& Stampeded.Documents.ReviewViews.Active is { } view
			? view.CaretOrigin
			: null;
		var entry = new NavEntry(id, caret?.BlobLine ?? 1, caret?.OldSide ?? false, Scopes.ScopeKey);
		if (history.Current is { } current && current.DockableId == id && current.Scope == entry.Scope)
			history.ReplaceCurrent(entry);
		else
			history.Record(entry);
	}

	/// <summary>Writes down where the reader has arrived, so the next step back returns to
	/// it.</summary>
	internal void RecordArrival(string dockableId, int blobLine = 1, bool oldSide = false)
		=> history.Record(new NavEntry(dockableId, blobLine, oldSide, Scopes.ScopeKey));

	/// <summary>The document in front, whatever it is - what a change of scope is recorded
	/// against when no file is open at all.</summary>
	internal string ActiveDocumentId => Documents?.ActiveDockable?.Id ?? "overview";

	/// <summary>Whether there is anywhere to go, for the entries that offer it.</summary>
	public bool CanGoBack => history.CanNavigateBack;

	public bool CanGoForward => history.CanNavigateForward;

	public Task GoBackAsync() => history.CanNavigateBack ? NavigateToEntryAsync(history.GoBack()) : Task.CompletedTask;

	public Task GoForwardAsync() => history.CanNavigateForward ? NavigateToEntryAsync(history.GoForward()) : Task.CompletedTask;

	async Task NavigateToEntryAsync(NavEntry entry)
	{
		// What was being read when the entry was written, first: a file of one commit shows a
		// different diff in the whole change, and the line recorded belongs to neither.
		await Scopes.RestoreScopeAsync(entry.Scope);
		if (entry.DockableId is "overview" or "start" or "review")
		{
			if (Documents?.VisibleDockables?.FirstOrDefault(d => d.Id == entry.DockableId) is { } known
				&& Factory is not null && Documents is not null)
			{
				Factory.SetActiveDockable(known);
				Factory.SetFocusedDockable(Documents, known);
			}
			else if (entry.DockableId == "overview")
			{
				OpenOverview();
			}
			return;
		}
		if (entry.DockableId.StartsWith("decomp:", StringComparison.Ordinal))
		{
			// Decompiled tabs are only revisited while still open; a closed one would
			// need the assembly path again, which history does not carry.
			var doc = Documents?.VisibleDockables?
				.OfType<DiffDocumentViewModel>()
				.FirstOrDefault(d => d.Id == entry.DockableId);
			if (doc is not null && Factory is not null && Documents is not null)
			{
				Factory.SetActiveDockable(doc);
				Factory.SetFocusedDockable(Documents, doc);
				doc.RequestCaret(entry.BlobLine, entry.OldSide);
			}
			return;
		}
		string relPath = entry.DockableId[(entry.DockableId.IndexOf(':') + 1)..];
		if (entry.DockableId.StartsWith("diff:", StringComparison.Ordinal))
		{
			var fileDiff = Files.FirstOrDefault(f => f.Path == relPath);
			if (fileDiff is not null)
			{
				var vm = await OpenFileAsync(fileDiff);
				vm?.RequestCaret(entry.BlobLine, entry.OldSide);
				return;
			}
		}
		bool oldSide = entry.DockableId.StartsWith("srcbase:", StringComparison.Ordinal);
		string? text = oldSide
			? BaseSha is { } baseSha ? await Blobs.ReadAsync(baseSha, relPath) : null
			: await ReadFileAtHeadAsync(relPath);
		if (text is null)
			return;
		var source = ShowDocument(entry.DockableId, () => {
			var vm = DiffDocumentViewModel.ForSource(relPath, text);
			if (oldSide)
				vm.Title += " @ base";
			return vm;
		});
		source?.RequestCaret(entry.BlobLine, entry.OldSide);
	}

	#endregion

	#region Change map

	public sealed record ChangeMapEntry(string RelPath, string Project, string Kind, string Display, int Line, bool OldSide, string MemberKind = "");

	public IReadOnlyList<ChangeMapEntry> ChangeMap { get; private set; } = [];
	public event Action? ChangeMapChanged;
	bool changeMapComputed;

	/// <summary>True once the change map for this review has been computed - distinguishes
	/// "legitimately empty" from "semantics not ready yet".</summary>
	public bool ChangeMapComputed => changeMapComputed;

	/// <summary>Symbol-level inventory of the diff: which members were added/modified
	/// (head side) or removed (base side). Computed once per review when the respective
	/// semantic workspace is ready.</summary>
	public async Task ComputeChangeMapAsync(CancellationToken ct)
	{
		if (changeMapComputed || Semantics is not { State: SemanticState.Ready or SemanticState.SyntaxOnly } head)
			return;
		changeMapComputed = true;
		using var busy = Busy.Begin("Computing change map", ct, out var map);
		try
		{
			await ComputeChangeMapAsync(head, map);
		}
		catch (OperationCanceledException)
		{
			// Not computed is what lets it be asked for again; computed and empty would say
			// the change touches no member at all.
			changeMapComputed = false;
			if (ct.IsCancellationRequested)
				throw;
			// Stopped from the busy bar: the review is read without one, and whatever was
			// waiting on this goes on.
			StatusMessage?.Invoke("Stopped computing the change map. Reloading the review computes it again.");
		}
	}

	async Task ComputeChangeMapAsync(ISemanticProvider head, CancellationToken ct)
	{
		var entries = new List<ChangeMapEntry>();
		foreach (var file in Files)
		{
			if (!file.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
				continue;
			string project = file.Path.Split('/')[0];
			var baseSem = BaseSemantics is { State: SemanticState.Ready or SemanticState.SyntaxOnly } b ? b : null;
			var added = changed.Added(file.Path);
			var headMembers = added.Count > 0
				? await head.MapLinesToMembersAsync(file.Path, added, ct)
				: [];
			var baseDisplays = baseSem is not null && file.Kind != FileChangeKind.Added
				? await baseSem.ListMemberDisplaysAsync(file.OldPath, ct)
				: new HashSet<string>();
			foreach (var member in headMembers)
			{
				string kind = baseDisplays.Contains(member.Display) ? "Modified" : "Added";
				entries.Add(new ChangeMapEntry(file.Path, project, kind, member.Display, member.FirstLine, false, member.Kind));
			}
			if (baseSem is not null && changed.Removed(file.OldPath) is { Count: > 0 } removed)
			{
				var baseMembers = await baseSem.MapLinesToMembersAsync(file.OldPath, removed, ct);
				var headDisplays = file.Kind != FileChangeKind.Deleted
					? await head.ListMemberDisplaysAsync(file.Path, ct)
					: new HashSet<string>();
				foreach (var member in baseMembers)
				{
					if (!headDisplays.Contains(member.Display))
						entries.Add(new ChangeMapEntry(file.OldPath, project, "Removed", member.Display, member.FirstLine, true, member.Kind));
				}
			}
		}
		// A removed and an added entry sharing a simple name are one member whose
		// SIGNATURE changed, not a removal plus an addition - fold each such pair into
		// the added entry as Modified. Pairing is by simple name (overload-count
		// balanced), so genuinely deleted overloads still surface as Removed.
		var removedByName = entries.Where(e => e.Kind == "Removed")
			.GroupBy(e => MemberSimpleName(e.Display))
			.ToDictionary(g => g.Key, g => new Queue<ChangeMapEntry>(g));
		var folded = new List<ChangeMapEntry>(entries.Count);
		var consumed = new HashSet<ChangeMapEntry>();
		foreach (var entry in entries)
		{
			if (entry.Kind == "Added"
				&& removedByName.TryGetValue(MemberSimpleName(entry.Display), out var partners)
				&& partners.Count > 0)
			{
				consumed.Add(partners.Dequeue());
				folded.Add(entry with { Kind = "Modified" });
			}
			else
			{
				folded.Add(entry);
			}
		}
		entries = folded.Where(e => !consumed.Contains(e)).ToList();
		ChangeMap = entries;
		ChangeMapChanged?.Invoke();
		CliLog.Write("semantics", $"change map: {entries.Count} member(s)");
	}

	void ResetChangeMap()
	{
		changeMapComputed = false;
		ChangeMap = [];
		ChangeMapChanged?.Invoke();
	}

	#endregion

	string? defaultBranch;

	/// <summary>
	/// The repository's default branch ("master", "main", ...). GitHub is asked first,
	/// because it is the authority; git's local `origin/HEAD` is only a clone-time snapshot
	/// and is missing or stale often enough to matter. Cached for the process - a repository
	/// does not change its default branch while it is being reviewed.
	/// </summary>
	public async Task<string> GetDefaultBranchAsync(CancellationToken ct = default)
	{
		if (defaultBranch is { } known)
			return known;
		try
		{
			string branch = await Host.GetDefaultBranchAsync(ct);
			if (string.IsNullOrWhiteSpace(branch))
				throw new RefusedException($"{HostName} did not name a default branch.");
			return defaultBranch = branch;
		}
		catch (Exception ex) when (ex is ToolFailedException or RefusedException)
		{
			string local = await Git.GetDefaultBaseAsync(ct);
			string prefix = await Git.GetRemoteAsync(ct) + "/";
			return defaultBranch = local.StartsWith(prefix, StringComparison.Ordinal)
				? local[prefix.Length..]
				: local;
		}
	}

	/// <summary>The ref to review and rebase against: the default branch as the remote has it.</summary>
	public async Task<string> GetDefaultBaseAsync(CancellationToken ct = default)
		=> await Git.RemoteBranchAsync(await GetDefaultBranchAsync(ct), ct);

	/// <summary>
	/// Takes the current pull request out of draft, and says what happened either way.
	///
	/// Not asked about first, unlike the merge below: this asks for reviews rather than ending
	/// the pull request, and GitHub can put it back. It is still a change everyone sees, so what
	/// it did goes to the status line and to the log.
	/// </summary>
	public async Task<string> MarkReadyForReviewAsync()
	{
		if (CurrentPr is not { } pr)
			return "No pull request is open.";
		if (Offline)
		{
			return $"Offline: this review was opened from a snapshot taken {OfflineSince:g}. "
				+ "Reload (F5) before changing anything on the host.";
		}
		try
		{
			using var busy = Busy.Begin($"Marking #{pr.Number} ready");
			await Host.MarkReadyForReviewAsync(pr.Number);
			// What the review holds has to stop saying draft at the same moment, or everything
			// that reads it from here - the queue's Add button among them - stays wrong until
			// the review is reloaded.
			CurrentPr = pr with { IsDraft = false };
			PrStateChanged?.Invoke();
			CliLog.Write("action", $"marked #{pr.Number} ready for review");
			return $"#{pr.Number} is ready for review; {HostName} has asked for the reviews its rules require.";
		}
		catch (ToolFailedException ex)
		{
			CliLog.WriteException("action", $"marking PR #{pr.Number} ready failed", ex);
			return $"Could not mark #{pr.Number} ready: {ex.Message}";
		}
	}

	/// <summary>
	/// Merges the current pull request after asking, and says what happened either way.
	/// The question names the branches and the method because this is the one command in the
	/// tool that changes what everyone else sees and cannot be taken back from here.
	/// </summary>
	public async Task<string> MergeCurrentPrAsync(string method)
	{
		if (CurrentPr is not { } pr)
			return "No pull request is open.";
		if (Offline)
		{
			return $"Offline: this review was opened from a snapshot taken {OfflineSince:g}. "
				+ "Whether it would merge is not something a snapshot can say; reload (F5) first.";
		}
		Core.PullRequests.MergeState state;
		try
		{
			state = await Host.GetMergeStateAsync(pr.Number);
		}
		catch (ToolFailedException ex)
		{
			CliLog.WriteException("action", "reading the merge state failed", ex);
			return $"Could not read the merge state: {ex.Message}";
		}
		if (!state.CanMerge)
			return $"{HostName} will not merge #{pr.Number} right now: {state.Summary}.";
		if (MainWindowOrNull() is not { } owner)
			return "";
		var dialog = new ConfirmWindow("Merge pull request",
			$"#{pr.Number} {pr.Title}\n\n"
				+ $"{pr.HeadRefName}  ->  {pr.BaseRefName}, by {method}.\n\n"
				+ (LocalHead
					? $"This merges {PrHeadSha![..9]}, what {HostName} has - not the local branch you have "
						+ "been reading, which is ahead of it.\n\n"
					: "")
				+ $"This merges on {HostName}, for everyone. It cannot be undone from here.",
			$"Merge ({method})",
			$"Delete {pr.HeadRefName} after merging",
			DeleteBranchPreference.Load(),
			"Takes the head branch off the remote and out of this clone once it has landed. "
				+ "A branch some checkout still has is left alone, and gh says so.");
		bool merge = await dialog.ShowDialog<bool>(owner);
		bool deleteBranch = dialog.OptionChecked;
		if (!merge)
			return $"#{pr.Number} not merged.";
		// Saved from the merge that went ahead, not from the box being ticked: what is worth
		// remembering is what the reader decided to do, not what they looked at and cancelled.
		DeleteBranchPreference.Save(deleteBranch);
		try
		{
			using var busy = Busy.Begin($"Merging #{pr.Number}");
			await Host.MergePrAsync(pr.Number, method, deleteBranch);
			CliLog.Write("action",
				$"merged #{pr.Number} by {method}{(deleteBranch ? ", deleting " + pr.HeadRefName : "")}");
			return $"#{pr.Number} merged into {pr.BaseRefName} by {method}"
				+ (deleteBranch ? $"; {pr.HeadRefName} deleted." : ".");
		}
		catch (ToolFailedException ex)
		{
			CliLog.WriteException("action", $"merging PR #{pr.Number} failed", ex);
			return $"Merge failed: {ex.Message}";
		}
	}

}
