using System.Globalization;

using Stampeded.Core.Git;
using Stampeded.Core.Infra;
using Stampeded.Core.Review;

namespace Stampeded;

/// <summary>
/// What of the review is being read: the whole change, one commit of it at a time, or only the
/// work that arrived since the reader's last pass. All three show a range of the same review,
/// so they share one way in and one way out - the button has always said "Whole change", and
/// that is what it means whichever narrowing was on.
///
/// The workspace owns what a review IS; this owns which part of it is on screen. It is given
/// the workspace because narrowing means re-reading the diff, re-keying the review state and
/// re-opening the tabs, none of which a scope can do for itself.
/// </summary>
/// <summary>What an earlier pass is measured from.</summary>
public enum PassBaselineKind
{
	/// <summary>The head where the reader last ticked a file off. Opening a review is not
	/// reading it, so this is what "your last pass" means unless the reader says otherwise.</summary>
	MarkedViewed,

	/// <summary>The head where the reader last submitted a review - what the author was last
	/// told about.</summary>
	SubmittedReview,

	/// <summary>The head the review was last opened at, whether or not anything came of it.</summary>
	Opened,

	/// <summary>A commit named by the reader for this review.</summary>
	Commit,
}

/// <summary>One of the points a pass can be measured from, as the entries offering them need
/// it: what to call it, what it would show or what is missing, and whether it is the one in
/// use. Named whether or not this review has one - an entry that vanishes teaches nobody what
/// it was for.</summary>
public sealed record PassBaselineOption(PassBaselineKind Kind, string Header, string Tip, bool Available, bool InUse);

/// <summary>An earlier point this review can be read against: the pass's head and the base it
/// was read against, so the work of that pass is a range and not just a tip. <paramref name="At"/>
/// is when the reader was last there, where that is known.</summary>
public sealed record PassBaseline(PassBaselineKind Kind, string Head, string? Base, DateTimeOffset? At = null)
{
	public string Label => Kind switch {
		PassBaselineKind.MarkedViewed => "the last file you ticked off",
		PassBaselineKind.SubmittedReview => "your last submitted review",
		PassBaselineKind.Commit when At is { } at => "your pass of " + EarlierPass.Day(at),
		PassBaselineKind.Commit => "the chosen commit",
		_ => "the last time you opened it",
	};
}

/// <summary>A head the review was read at before the one on screen, and why its commit cannot
/// be read - null when it can.</summary>
public sealed record EarlierPass(ReviewPass Pass, string? Missing)
{
	public string ShortHead => Pass.Head[..Math.Min(9, Pass.Head.Length)];

	/// <summary>What the reader did there, the way a list entry says it.</summary>
	public string What => (Pass.Marked, Pass.Submitted) switch {
		(true, true) => "ticked off, review submitted",
		(true, false) => "ticked off",
		(false, true) => "review submitted",
		_ => "opened",
	};

	/// <summary>The day and the head, or the head alone for a pass no time was kept for.</summary>
	public string DatedHead => Pass.At is { } at ? $"{Day(at)}, {ShortHead}" : ShortHead;

	public static string Day(DateTimeOffset at) => at.ToLocalTime().ToString("d MMM", CultureInfo.InvariantCulture);
}

/// <summary>One earlier pass as the list of them offers it.</summary>
public sealed record PassHistoryEntry(string Head, string Header, string Tip, bool Available, bool InUse);

public sealed class ReviewScopes(ReviewWorkspace workspace)
{
	/// <summary>
	/// The commit being read on its own, when the change is being worked through one
	/// commit at a time instead of as a single diff. A well-made series is the author's
	/// own decomposition of the change, and following it is usually easier than reading
	/// every logic change at once.
	/// </summary>
	public CommitInfo? Commit { get; private set; }

	/// <summary>The commits of the review, oldest first - the order they were written in.</summary>
	public IReadOnlyList<CommitInfo> Series { get; private set; } = [];

	public int CommitIndex { get; private set; }

	/// <summary>The commits of the series that have been on screen since it was entered. A
	/// verdict given from inside the series has to say how much of it was read, and nothing
	/// else knows: every commit keys its own viewed flags, so neither the whole change's flags
	/// nor the one being read say anything about the others.</summary>
	readonly HashSet<string> readCommits = [];

	/// <summary>
	/// Why an approval given from here would be an approval of unread code, or null when it
	/// would not. Only while the series is what is on screen: a reader who has gone back to the
	/// whole change is looking at all of it, whatever order they read it in before, and holding
	/// a restored per-commit mode against them for the rest of the review would refuse the
	/// approval of someone who did read everything.
	/// </summary>
	public string? UnreadSeries
	{
		get
		{
			int unread = Series.Count - readCommits.Count;
			return Commit is null || Series.Count == 0 || unread <= 0
				? null
				: $"This change is being read one commit at a time, and {unread} of its {Series.Count} "
					+ "commit(s) have not been on screen. Approving from here would approve what you have "
					+ "not read: step through the rest, or press 'Whole change' to read it as one diff. "
					+ "A comment or a change request can be submitted from here as it is.";
		}
	}

	/// <summary>How much of the series has been read in this pass, for a verdict given from
	/// inside it. Empty when the reader is not reading a series at all.</summary>
	public string SeriesProgress
		=> Commit is null || Series.Count == 0 ? ""
			: readCommits.Count >= Series.Count
				? $"You had read all {Series.Count} commit(s) of it."
				: $"You had read {readCommits.Count} of its {Series.Count} commit(s) - "
					+ $"{Series.Count - readCommits.Count} never came up on screen.";

	/// <summary>
	/// The tree the review is diffed against while only the work since the reader's last
	/// pass is in scope: everything they already read, replayed onto the current base. A
	/// tree and not a commit on purpose - after a rebase there is no commit whose diff to
	/// the head is the author's own edits, because the rebase mixed the new base into every
	/// one of them.
	/// </summary>
	public string? SinceLastPassBase { get; private set; }

	public bool InSinceLastPass => SinceLastPassBase is not null;

	/// <summary>True while the review is narrowed to anything less than the whole change.</summary>
	public bool InScope => Commit is not null || InSinceLastPass;

	/// <summary>What the reader is being shown, for the panes that head the file list. Empty
	/// when the whole change is in scope.</summary>
	public string ScopeLine { get; private set; } = "";

	public event Action? Changed;

	(string Base, string Head)? fullRange;

	/// <summary>The range the review is of. BaseSha and HeadSha stop describing it while a
	/// single commit is in scope - they move to that commit - so anything that talks about
	/// the review as a whole has to ask here instead.</summary>
	public (string Base, string Head)? ReviewRange
		=> fullRange ?? (workspace.BaseSha is { } b && workspace.HeadSha is { } h ? (b, h) : null);

	/// <summary>
	/// Why the change cannot be read one commit at a time, or null when it can. A control that
	/// is simply dead says nothing about itself, so the reason is what the control carries -
	/// and it is the same sentence <see cref="EnterCommitAsync"/> would answer with, so what is
	/// promised before the press and what is said after it cannot drift apart.
	/// </summary>
	public string? CommitScopeRefusal
	{
		get
		{
			if (workspace.HeadSha is null)
				return "No review is open.";
			// Null until the series has been read: how many commits there are cannot be guessed,
			// and refusing on a count nobody has counted would disable the button on every open.
			if (knownCommitCount is not { } commits)
				return null;
			// The uncommitted work is a step of its own, so a checkout that has some is one
			// longer than its history.
			bool uncommitted = workspace.DirtyWorktreePath is not null;
			int steps = commits + (uncommitted ? 1 : 0);
			return steps switch {
				0 => "This review has no commits to step through.",
				1 when uncommitted => "This review is uncommitted work and nothing else, so stepping through "
					+ "it would show the one change you are already looking at.",
				1 => "This change is a single commit, so reading it commit by commit is reading the whole "
					+ "change - which is what you are looking at.",
				_ => null,
			};
		}
	}

	public bool CanEnterCommit => CommitScopeRefusal is null;

	/// <summary>What the commit-by-commit control says of itself: what it would do, or why it
	/// cannot do it here.</summary>
	public string CommitScopeTip => CommitScopeRefusal
		?? "Commit by commit - read the change one commit at a time, in the order it was written";

	const string PreferredBaselineFile = "pass-baseline.txt";

	static readonly PassBaselineKind[] RecordedKinds =
		[PassBaselineKind.MarkedViewed, PassBaselineKind.SubmittedReview, PassBaselineKind.Opened];

	/// <summary>
	/// Which earlier point the reader wants to be measured from. The default is the head they
	/// last ticked a file off at: opening a review, looking around and closing it again is not
	/// a pass over it, and reading against one would show nothing. The answer is how a reader
	/// works rather than something about one review, so it is remembered between runs.
	/// </summary>
	public PassBaselineKind PreferredPassBaseline { get; private set; }
		= Enum.TryParse<PassBaselineKind>(UserData.Read(PreferredBaselineFile), out var remembered)
			&& RecordedKinds.Contains(remembered)
			? remembered
			: PassBaselineKind.MarkedViewed;

	/// <summary>A reader-supplied baseline for "since last pass": a commit they named, or one
	/// earlier pass picked out of the list. It is kept only for the open review - either is
	/// likely meaningless on the next one.</summary>
	PassBaseline? customPassBaseline;

	/// <summary>The most recent earlier pass of one kind, whether or not its commit can still
	/// be read. An older pass of the same kind does not stand in for it: that would be a
	/// different comparison under the same name.</summary>
	EarlierPass? Recorded(PassBaselineKind kind)
		=> workspace.EarlierPasses.FirstOrDefault(p => kind switch {
			PassBaselineKind.MarkedViewed => p.Pass.Marked,
			PassBaselineKind.SubmittedReview => p.Pass.Submitted,
			_ => true,
		});

	/// <summary>
	/// The pass to read against: the one the reader asked for, or the next one recorded. A
	/// review that has been opened and never read has only the head it was opened at, and
	/// saying so beats offering nothing.
	/// </summary>
	public PassBaseline? PassBaseline
	{
		get
		{
			if (PreferredPassBaseline == PassBaselineKind.Commit && customPassBaseline is { } custom)
				return custom;
			foreach (var kind in RecordedKinds.OrderBy(k => k == PreferredPassBaseline ? 0 : 1))
			{
				if (Recorded(kind) is { Missing: null } found)
					return new PassBaseline(kind, found.Pass.Head, found.Pass.Base, found.Pass.At);
			}
			return null;
		}
	}

	/// <summary>Why the pass in use is not the one the reader prefers, or null when it is. The
	/// scope reads from the next best point rather than refusing, and has to say that it did.</summary>
	string? SubstitutionNote
	{
		get
		{
			if (PreferredPassBaseline == PassBaselineKind.Commit || PassBaseline is not { } used
				|| used.Kind == PreferredPassBaseline)
				return null;
			string wanted = new PassBaseline(PreferredPassBaseline, "", null).Label;
			return Recorded(PreferredPassBaseline) is { } recorded
				? $"Not from {wanted}: that was at {recorded.ShortHead}, and {recorded.Missing}"
				: $"Not from {wanted}: there is none at an earlier head of this review.";
		}
	}

	/// <summary>The points, in the order they are offered.</summary>
	public IReadOnlyList<PassBaselineOption> PassBaselineOptions
	{
		get
		{
			var inUse = PassBaseline?.Kind;
			var options = new[] {
				(Kind: PassBaselineKind.MarkedViewed, Header: "The last file you ticked off",
					Missing: "No file has been ticked off at an earlier head of this review yet."),
				(Kind: PassBaselineKind.SubmittedReview, Header: "Your last submitted review",
					Missing: "No review has been submitted at an earlier head of this review yet."),
				(Kind: PassBaselineKind.Opened, Header: "The last time you opened it",
					Missing: "This review has only ever been opened at the head you are reading."),
			}.Select(entry => {
				var found = Recorded(entry.Kind);
				string label = new PassBaseline(entry.Kind, "", null).Label;
				return new PassBaselineOption(entry.Kind,
					found switch {
						null => entry.Header,
						{ Missing: null } => $"{entry.Header}  ({found.DatedHead})",
						_ => $"{entry.Header}  ({found.ShortHead} is missing)",
					},
					found switch {
						// Never happened, and happened at a commit that is gone, are different
						// answers to "why is this greyed out" - only one of them is the reader's.
						null => entry.Missing,
						{ Missing: { } missing } => $"Recorded at {found.DatedHead}, but {missing}",
						_ => $"Read what changed since {label} ({found.DatedHead})",
					},
					found is { Missing: null }, inUse == entry.Kind);
			});
			var custom = customPassBaseline;
			bool customInUse = PreferredPassBaseline == PassBaselineKind.Commit && custom is not null;
			return [.. options, new PassBaselineOption(PassBaselineKind.Commit, "Git commit...",
				custom is null
					? "Name a commit-ish to read what changed since it."
					: $"Read what changed since commit {custom.Head[..9]}",
				workspace.HeadSha is not null && workspace.DirtyWorktreePath is null,
				customInUse && workspace.EarlierPasses.All(p => p.Pass.Head != custom!.Head))];
		}
	}

	/// <summary>
	/// Every earlier pass, newest first. The three named points each resolve to one of these;
	/// the list is for the reader who wants a different one - the push before last, the head
	/// they read on Monday - and for seeing which of them can no longer be read, and why.
	/// </summary>
	public IReadOnlyList<PassHistoryEntry> PassHistory
	{
		get
		{
			string? chosen = PreferredPassBaseline == PassBaselineKind.Commit ? customPassBaseline?.Head : null;
			return [.. workspace.EarlierPasses.Select(pass => new PassHistoryEntry(pass.Pass.Head,
				$"{pass.DatedHead}  -  {pass.What}",
				pass.Missing is { } missing
					? $"You {pass.What} at {pass.ShortHead}, but {missing}"
					: $"Read what changed since {pass.ShortHead}, which you {pass.What}",
				pass.Missing is null && workspace.DirtyWorktreePath is null,
				chosen == pass.Pass.Head))];
		}
	}

	/// <summary>
	/// What is being read, as a history entry has to remember it: which commit of the series,
	/// the work since the last pass, or the whole change. An entry recorded in one scope is
	/// only where the reader was if that scope is back on screen.
	/// </summary>
	public string? ScopeKey => Commit is { } commit ? "commit:" + commit.Sha : InSinceLastPass ? "pass" : null;

	/// <summary>Puts back the scope an entry was recorded in. Nothing to do when it is already
	/// on - stepping back within one commit must not re-enter it and rebuild the window.</summary>
	public async Task RestoreScopeAsync(string? key)
	{
		if (key == ScopeKey)
			return;
		if (key is null)
			await ExitAsync();
		else if (key == "pass")
			await EnterSinceLastPassAsync();
		else if (key.StartsWith("commit:", StringComparison.Ordinal))
			await GoToCommitAsync(key["commit:".Length..]);
	}

	/// <summary>Reads one commit of the series by name, entering the scope if it is not on.
	/// A commit that is no longer in the series - the branch was rewritten under the reader -
	/// leaves the scope as it is rather than jumping somewhere arbitrary.</summary>
	public async Task GoToCommitAsync(string sha)
	{
		if (Commit is null)
		{
			await EnterCommitAsync(sha);
			return;
		}
		int index = SeriesIndexOf(sha);
		if (index >= 0 && index != CommitIndex)
			await ApplyCommitAsync(index);
	}

	int SeriesIndexOf(string sha)
	{
		for (int i = 0; i < Series.Count; i++)
		{
			if (Series[i].Sha == sha)
				return i;
		}
		return -1;
	}

	/// <summary>Reads the next pass from a different point. Entering the scope again is what
	/// shows it - the replay of a different pass is a different tree.</summary>
	public void UsePassBaseline(PassBaselineKind kind)
	{
		PreferredPassBaseline = kind;
		UserData.Write(PreferredBaselineFile, kind.ToString());
		Changed?.Invoke();
	}

	/// <summary>Reads the next pass from one particular earlier head, for this review only.
	/// False when that pass is not one that can be read.</summary>
	public bool UsePass(string head)
	{
		if (workspace.EarlierPasses.FirstOrDefault(p => p.Pass.Head == head) is not { Missing: null } found)
			return false;
		customPassBaseline = new PassBaseline(PassBaselineKind.Commit, found.Pass.Head, found.Pass.Base, found.Pass.At);
		PreferredPassBaseline = PassBaselineKind.Commit;
		Changed?.Invoke();
		return true;
	}

	/// <summary>Sets the commit the since-last-pass scope should start from. The revision is
	/// resolved before it is kept, so later scoping reads the same commit even if a branch name
	/// moves.</summary>
	public async Task<bool> UsePassBaselineCommitAsync(string reference, CancellationToken ct = default)
	{
		if (string.IsNullOrWhiteSpace(reference))
			return false;
		try
		{
			string commit = await workspace.Git.RevParseAsync($"{reference.Trim()}^{{commit}}", ct);
			customPassBaseline = new PassBaseline(PassBaselineKind.Commit, commit, null);
			PreferredPassBaseline = PassBaselineKind.Commit;
			Changed?.Invoke();
			return true;
		}
		catch (Exception ex) when (ex is ToolFailedException or RefusedException)
		{
			workspace.PostStatus($"'{reference}' is not a commit Git can read here.");
			return false;
		}
	}

	/// <summary>Why the work since the reader's last pass cannot be read on its own, or null
	/// when it can.</summary>
	public string? SinceLastPassRefusal
	{
		get
		{
			if (PassBaseline is null && workspace.EarlierPasses.FirstOrDefault() is { } gone)
			{
				// Every pass is missing, or one that could be read would have been the answer.
				return $"No earlier pass of this review can be read. The last one was at {gone.ShortHead}, "
					+ $"and {gone.Missing}";
			}
			if (PassBaseline is null)
			{
				return "No earlier pass is recorded for this review - a pass is a head you ticked a "
					+ "file off at, submitted a review at, or at least opened, and this is the first.";
			}
			if (workspace.DirtyWorktreePath is not null)
			{
				return "This review includes uncommitted work, which was never part of a pass; "
					+ "there is nothing to compare it against.";
			}
			return ReviewRange is null ? "No review is open." : null;
		}
	}

	public bool CanEnterSinceLastPass => SinceLastPassRefusal is null;

	/// <summary>What the since-last-pass control says of itself: what it would show, or why
	/// there is nothing for it to show.</summary>
	public string SinceLastPassTip => SinceLastPassRefusal
		?? $"Since last pass - only what changed since {PassBaseline!.Label} ({PassBaseline.Head[..9]}); "
			+ "after a rebase, the author's own edits without the commits it brought in"
			+ (SubstitutionNote is { } note ? "\n" + note : "");

	/// <summary>
	/// Forgets what was in scope. A review that has just been opened is the whole change by
	/// definition, and everything a scope holds belongs to the review it was entered from: the
	/// range it would return to, the commits it steps through, the tree it diffs against. Left
	/// behind, they describe a review that is no longer on screen, and the way out of a scope
	/// leads back to it.
	/// </summary>
	public void Reset()
	{
		cachedCommitsRange = null;
		cachedCommits = [];
		cachedCommitStats = null;
		knownCommitCount = null;
		Commit = null;
		Series = [];
		CommitIndex = 0;
		readCommits.Clear();
		SinceLastPassBase = null;
		ScopeLine = "";
		sinceLastPassTree = null;
		customPassBaseline = null;
		fullRange = null;
	}

	#region The commits of the range

	(string Base, string Head)? cachedCommitsRange;
	IReadOnlyList<CommitInfo> cachedCommits = [];
	IReadOnlyDictionary<string, (int Added, int Removed)>? cachedCommitStats;

	/// <summary>How many commits the review has, once something has asked. Null before that:
	/// nothing counts them for their own sake, so what the count decides has to wait for the
	/// first reader of the series rather than pay for a log of its own.</summary>
	int? knownCommitCount;

	/// <summary>How many commits the review range holds, once something has asked for them.
	/// Null until then - saying nothing beats saying zero about a question not yet put to
	/// git.</summary>
	public int? CommitCount => knownCommitCount;

	/// <summary>
	/// The commits of the review, newest first, fetched once per range. Everything that shows
	/// the series - the overview, the commits pane, the per-commit reader - was asking git for
	/// it separately, and asking again on every step through it, although stepping changes
	/// which commit is being read and not which commits there are. On a large repository that
	/// was most of a second per step.
	/// </summary>
	public async Task<IReadOnlyList<CommitInfo>> GetRangeCommitsAsync(CancellationToken ct = default)
	{
		if (ReviewRange is not { } range)
			return [];
		if (cachedCommitsRange != range)
		{
			cachedCommits = await workspace.Git.LogAsync(
				$"{range.Base}..{range.Head}", null, follow: false, limit: 200, ct);
			cachedCommitStats = null;
			cachedCommitsRange = range;
			// Whether reading the change commit by commit means anything is decided by how many
			// commits it has, and the control offering it is enabled from that - so the answer
			// has to be announced when it arrives, not only when a scope changes.
			if (knownCommitCount != cachedCommits.Count)
			{
				knownCommitCount = cachedCommits.Count;
				Changed?.Invoke();
			}
		}
		return cachedCommits;
	}

	/// <summary>Lines added and removed per commit of the range, from one pass over it.</summary>
	public async Task<IReadOnlyDictionary<string, (int Added, int Removed)>> GetRangeCommitStatsAsync(
		CancellationToken ct = default)
	{
		// The commits first: reading them is what decides whether the cache still describes
		// this range, and it drops the stats with them when it does not.
		await GetRangeCommitsAsync(ct);
		if (cachedCommitStats is { } cached)
			return cached;
		if (ReviewRange is not { } range)
			return new Dictionary<string, (int, int)>();
		return cachedCommitStats = await workspace.Git.GetCommitStatsAsync(range.Base, range.Head, ct);
	}

	#endregion

	#region One commit at a time

	/// <summary>The file the way a review was last read is remembered in, and the two things it
	/// can say. Kept for the reader rather than for the review: someone who works through a series
	/// commit by commit means it for the next branch too, and a mode that has to be chosen again
	/// on every open is one nobody chooses twice.</summary>
	const string PreferredScopeFile = "scope-mode.txt";
	const string CommitMode = "commit";
	const string WholeMode = "whole";

	/// <summary>
	/// Opens the review the way the last one was left. A change that cannot be read commit by
	/// commit - a single commit, or none - opens as itself and says nothing about it: the reader
	/// asked for a series where there is one, not for a refusal on every small branch.
	/// </summary>
	public async Task RestorePreferredAsync(CancellationToken ct = default)
	{
		if (workspace.HeadSha is null)
			return;
		// A reader quick enough to narrow the review while the log this needs was still being
		// read is already where they mean to be; re-entering would send them back to the first
		// commit of a series they have started stepping through.
		if (InScope)
			return;
		if (UserData.Read(PreferredScopeFile) != CommitMode)
			return;
		// Asked for here rather than left to EnterCommitAsync: it announces why it will not
		// narrow, which is worth saying to a reader who just pressed the button and not to one
		// who set the mode on some other branch a week ago.
		await GetRangeCommitsAsync(ct);
		ct.ThrowIfCancellationRequested();
		if (!CanEnterCommit)
			return;
		workspace.PostStatus("Reading commit by commit, the way you left the last review.");
		await EnterCommitAsync();
	}

	/// <summary>Reads the review one commit at a time, starting at the named commit or else at
	/// the oldest. Entered at the commit that is wanted rather than moved to it afterwards:
	/// every commit applied counts as read, and is a stop for Back.</summary>
	public async Task EnterCommitAsync(string? sha = null)
	{
		// The two scopes are alternatives, not layers: the since-last-pass scope diffs
		// against a tree, which has no history for a commit list to come from.
		if (InSinceLastPass)
			await ExitAsync(record: false);
		if (ReviewRange is not { } range)
			return;
		if (Series.Count == 0)
		{
			// Oldest first: the series is meant to be read in the order it was written - and the
			// uncommitted work last, because it is written on top of all of it.
			var written = (await GetRangeCommitsAsync()).Reverse();
			Series = workspace.DirtyWorktreePath is null
				? [.. written]
				: [.. written, CommitInfo.WorkingTree];
		}
		// Asked after the series has been read, because that is when the count is known - a
		// change of one commit turns the offer down here and the control down through the same
		// answer.
		if (CommitScopeRefusal is { } refusal)
		{
			workspace.PostStatus(refusal);
			return;
		}
		int index = sha is null ? 0 : SeriesIndexOf(sha);
		if (sha is not null && index < 0)
		{
			workspace.PostStatus($"Commit {sha[..Math.Min(9, sha.Length)]} is not part of this review's series.");
			return;
		}
		UserData.Write(PreferredScopeFile, CommitMode);
		fullRange ??= range;
		await ApplyCommitAsync(index);
	}

	public Task StepCommitAsync(int direction)
		=> Commit is null
			? Task.CompletedTask
			: ApplyCommitAtAsync(Math.Clamp(CommitIndex + direction, 0, Series.Count - 1));

	public Task FirstCommitAsync()
		=> Commit is null ? Task.CompletedTask : ApplyCommitAtAsync(0);

	public Task LastCommitAsync()
		=> Commit is null ? Task.CompletedTask : ApplyCommitAtAsync(Series.Count - 1);

	Task ApplyCommitAtAsync(int index)
		=> index == CommitIndex ? Task.CompletedTask : ApplyCommitAsync(index);

	async Task ApplyCommitAsync(int index)
	{
		// Where the reader is, before the window is rebuilt around another commit: stepping
		// through a series is navigation, and Back has to lead out of it the way in.
		workspace.RecordCurrentPosition();
		var commit = Series[index];
		CommitIndex = index;
		Commit = commit;
		readCommits.Add(commit.Sha);
		string repoKey = Path.GetFileName(workspace.RepoPath);
		if (commit.IsWorkingTree)
		{
			// Against the tip, which is the last commit of the series: what is left once every
			// commit has been read is exactly what the checkout has on top of them. Both ends of
			// the range are that commit - the working tree is not one, and the head side is read
			// from the checkout's files rather than from the object database.
			string tip = (fullRange ?? ReviewRange)?.Head ?? workspace.HeadSha!;
			workspace.SetScopeContent(tip, tip,
				await workspace.Git.DiffWorkingTreeAsync(workspace.DirtyWorktreePath!, tip));
			workspace.Store.OpenWorkingTreeScope(repoKey, tip);
		}
		else
		{
			// The parent came with the commit: asking git for it is a process per step, and the
			// log that listed the series already said what each one was written on top of.
			string parent = commit.FirstParent
				?? await workspace.Git.RevParseAsync($"{commit.Sha}^", CancellationToken.None);
			workspace.SetScopeContent(parent, commit.Sha, await workspace.Git.DiffAsync(parent, commit.Sha));
			workspace.Store.OpenCommitScope(repoKey, commit.Sha);
		}
		// The semantic workspaces stay on the review's head: they describe where the code
		// ends up, which is the right frame for navigating out of a commit being read.
		await workspace.ApplyScopeSemanticsAsync();
		Changed?.Invoke();
		await workspace.RebuildForScopeAsync($"commit scope {index + 1}/{Series.Count} {commit.ShortSha}");
		workspace.RecordArrival(workspace.ActiveDocumentId);
	}

	#endregion

	#region Only what changed since the last pass

	/// <summary>The replay is a pure function of (base, last pass head), so it is computed
	/// once and kept for as long as that head is the one being read against.</summary>
	(string Head, string Tree)? sinceLastPassTree;
	IReadOnlyList<string> sinceLastPassConflicts = [];

	/// <summary>Forgets the replayed tree: what it is worth depends on the head the last pass
	/// ended at, which is what re-reading the review's state has just re-established.</summary>
	public void ForgetSinceLastPassTree()
	{
		sinceLastPassTree = null;
		sinceLastPassConflicts = [];
	}

	/// <summary>
	/// Narrows the review to what changed since the reader's last pass: the same scoping the
	/// per-commit reader gets, over the author's own edits rather than one commit.
	///
	/// Viewed flags, depth marks and drafts stay in the review's own state file, unlike the
	/// per-commit scope which keys its own. That is deliberate: this scope's head IS the
	/// review's head at the same revision, so a file read here has genuinely been read for
	/// the review - the same bargain the re-review carry-over already makes for the files a
	/// push did not touch.
	/// </summary>
	public async Task EnterSinceLastPassAsync()
	{
		if (SinceLastPassRefusal is { } refusal)
		{
			workspace.PostStatus(refusal);
			return;
		}
		workspace.RecordCurrentPosition();
		// Leaving whatever scope was on is part of entering this one, not a step of its own:
		// history would otherwise lead back through a whole change nobody asked to see.
		if (InScope)
			await ExitAsync(record: false);
		if (PassBaseline is not { } baseline || ReviewRange is not { } range)
			return;
		string previous = baseline.Head;
		string baselineName = baseline.Kind == PassBaselineKind.Commit ? "the chosen commit" : "your last pass";
		using var busy = workspace.Busy.Begin($"Diffing against {baselineName}", CancellationToken.None, out var ct);
		IReadOnlyList<string> replayConflicts = sinceLastPassTree?.Head == previous
			? sinceLastPassConflicts
			: [];
		if (sinceLastPassTree?.Head != previous)
		{
			sinceLastPassTree = null;
			sinceLastPassConflicts = [];
			try
			{
				var replay = await workspace.Git.ReplayTreeAsync(range.Base, previous, baseline.Base, ct);
				replayConflicts = replay.ConflictedPaths;
				if (replay.Tree is { } replayed)
				{
					sinceLastPassTree = (previous, replayed);
					sinceLastPassConflicts = replay.ConflictedPaths;
				}
			}
			catch (ToolFailedException ex)
			{
				workspace.PostStatus($"Rebase-diff failed: {ExternalTool.Explain(ex)} "
					+ "See the Log pane for command output and conflict details.");
				return;
			}
			catch (OperationCanceledException)
			{
				// Only the replay can be stopped: it is the one step here whose length depends
				// on how much history lies between the two passes, and nothing has changed yet.
				workspace.PostStatus($"Stopped diffing against {baselineName}; the review is as it was.");
				return;
			}
		}
		if (sinceLastPassTree is null)
		{
			workspace.PostStatus($"The work at {previous[..9]} does not replay onto {range.Base[..9]} "
				+ "with the available conflict resolution. Showing the raw interdiff instead; it may include "
				+ "changes brought in by the rebase. See the Log pane for details.");
			await workspace.OpenInterdiffAsync();
			return;
		}
		string replayedTree = sinceLastPassTree.Value.Tree;
		var files = await workspace.Git.DiffAsync(replayedTree, range.Head);
		if (files.Count == 0)
		{
			workspace.PostStatus($"Nothing has changed since {baseline.Label} at {previous[..9]}"
				+ (await workspace.Git.IsAncestorAsync(previous, range.Head) ? "." : " - the branch was only rebased."));
			return;
		}
		bool rewritten = !await workspace.Git.IsAncestorAsync(previous, range.Head);
		// Counted while the workspace still holds the whole change: a reader who works through a
		// scope where everything is ticked can otherwise approve a change they never read, and
		// this is what the review still owes them.
		int wholeChange = workspace.Files.Count;
		int neverViewed = workspace.Files.Count(f => !workspace.Store.IsViewed(f.Path));
		fullRange ??= range;
		SinceLastPassBase = replayedTree;
		workspace.SetScopeContent(replayedTree, range.Head, files);
		string conflictHint = replayConflicts.Count > 0
			? $" Rebase conflicts in {replayConflicts.Count} path(s) were resolved using the current base."
			: "";
		ScopeLine = $"Since {baseline.Label} at {previous[..9]}{(rewritten ? ", head rewritten" : "")}: "
			+ $"{files.Count} file(s). Whole change: {neverViewed} of {wholeChange} file(s) never viewed."
			+ conflictHint;
		await workspace.ApplyScopeSemanticsAsync();
		workspace.PostStatus(ScopeLine);
		Changed?.Invoke();
		await workspace.RebuildForScopeAsync($"since-last-pass scope {previous[..9]} -> {range.Head[..9]} "
			+ $"({baseline.Kind}, {(rewritten ? "rewritten" : "fast-forward")}), base tree {replayedTree[..9]}, "
			+ $"{files.Count} file(s)");
		workspace.RecordArrival(workspace.ActiveDocumentId);
	}

	#endregion

	/// <summary>Back to reading the whole change at once, out of whichever scope was on.
	/// One exit for both: the button has always said "Whole change", and that is what it
	/// means whether a commit or the work since the last pass was being read.</summary>
	public async Task ExitAsync(bool record = true)
	{
		if (fullRange is not { } range)
			return;
		if (record)
			workspace.RecordCurrentPosition();
		UserData.Write(PreferredScopeFile, WholeMode);
		Commit = null;
		SinceLastPassBase = null;
		ScopeLine = "";
		workspace.ClearScopeSemantics();
		fullRange = null;
		workspace.SetScopeContent(range.Base, range.Head,
			workspace.DirtyWorktreePath is { } dirty
				? await workspace.Git.DiffWorkingTreeAsync(dirty, range.Base)
				: await workspace.Git.DiffAsync(range.Base, range.Head));
		// A branch read as a local range keeps the state file it was opened with even when it
		// has a pull request: the review was keyed by the range, and coming back out of a scope
		// under the pull request's key would continue it in a file that knows none of it.
		if (workspace.LocalRange is null && workspace.CurrentPr is { } pr)
			workspace.Store.Open(Path.GetFileName(workspace.RepoPath), pr.Number, range.Head, range.Base);
		else
			// Keyed by the refs the review was opened with, exactly as OpenLocalRangeAsync
			// keyed it: a key built from SHAs instead names a state file nobody wrote, and
			// the review's own - its viewed flags, depth marks and drafts - is orphaned.
			workspace.Store.OpenLocal(
				Path.GetFileName(workspace.RepoPath), LocalRangeKey(range), range.Head, range.Base);
		Changed?.Invoke();
		await workspace.RebuildForScopeAsync("scope off");
		if (record)
			workspace.RecordArrival(workspace.ActiveDocumentId);
	}

	/// <summary>The key a local review's state file is named by: the range as it was opened,
	/// falling back to the resolved commits when the review was not opened from refs.</summary>
	string LocalRangeKey((string Base, string Head) range)
		=> workspace.LocalRange is { } local
			? $"{local.Base}..{local.Head}"
			: $"{range.Base[..9]}..{range.Head[..9]}";
}
