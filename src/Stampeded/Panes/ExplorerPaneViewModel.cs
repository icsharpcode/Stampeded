using Avalonia.Threading;

using CommunityToolkit.Mvvm.ComponentModel;

using Dock.Model.Mvvm.Controls;

namespace Stampeded.Panes;

/// <summary>
/// The left-hand explorer: the review's changed files (viewed, depth, coverage state)
/// above the full worktree tree - one pane, VS Code style, instead of two tabs.
/// </summary>
public partial class ExplorerPaneViewModel : Tool
{
	readonly ReviewWorkspace workspace;
	/// <summary>Whose pull request it is - "GitHub", "Azure DevOps" - for the headers and
	/// tooltips that name the host.</summary>
	public string HostName => workspace.HostName;
	public Avalonia.Media.IImage? HostIcon => Images.ForHost(HostName);

	public PrFilesPaneViewModel Files { get; }
	public FileBrowserPaneViewModel Browser { get; }

	/// <summary>Whether the change is being read one commit at a time; the stepper sits
	/// above the file list because that list is what the commit scopes.</summary>
	[ObservableProperty]
	bool inCommitScope;

	/// <summary>The bar states the reading scope whenever a review is open, so the choice
	/// is visible from where the files are rather than only once it has been made.</summary>
	[ObservableProperty]
	bool hasReview;

	/// <summary>Whether the review is narrowed to anything less than the whole change - by a
	/// commit or by what has changed since the last pass. Both leave the same way.</summary>
	[ObservableProperty]
	bool inScope;

	/// <summary>Whether there is an earlier pass to compare against.</summary>
	[ObservableProperty]
	bool canEnterSinceLastPass;

	/// <summary>Whether reading the change one commit at a time says anything here: a single
	/// commit is the whole change already.</summary>
	[ObservableProperty]
	bool canEnterCommitScope;

	/// <summary>What the two scope commands say of themselves - what they do, or why they
	/// cannot. A disabled control that explains nothing is a control the reader has to guess at.</summary>
	[ObservableProperty]
	string commitScopeTip = "";

	[ObservableProperty]
	string sinceLastPassTip = "";

	/// <summary>The heading over the file list, carrying how far the reading has got: the files
	/// marked viewed over the files there are, so progress is visible without scrolling the list
	/// for its check marks. It counts what the list holds, so in a scope it is the scope's size
	/// and not the review's.</summary>
	[ObservableProperty]
	string changedFilesHeader = "CHANGED FILES";

	/// <summary>What is being read, in two or three words. A scope changes what every list and
	/// every diff in the window means, and a reader who has forgotten which one they are in
	/// reads the wrong thing without noticing - so it is named where the files are, not only
	/// in the sentence describing it.</summary>
	[ObservableProperty]
	string scopeBadge = "";

	[ObservableProperty]
	string commitScopeLine = "Whole change";

	/// <summary>The pull request being read, as it is spoken about - "#4064" - and its title.
	/// Empty for a local review, which has no number to be called by. The window title carries
	/// it too, but the reader is looking at this pane.</summary>
	[ObservableProperty]
	string prNumber = "";

	[ObservableProperty]
	string prTitle = "";

	/// <summary>The hash of the commit in scope, empty for anything that is not one commit -
	/// the whole change, the since-last-pass scope, uncommitted work. It is the name the rest
	/// of the world calls this revision by, so it is worth having where the scope is stated.</summary>
	[ObservableProperty]
	string shortSha = "";

	/// <summary>The message of the commit being read, as it was written. In per-commit mode
	/// it is the author's account of why the change is what it is, which is the thing a
	/// reader wants before the diff - and too long for the one-line scope header.</summary>
	[ObservableProperty]
	string commitMessage = "";

	/// <summary>Whether the review is of a pull request, which is what there is to open on
	/// GitHub; a local range has no page.</summary>
	[ObservableProperty]
	bool hasPullRequest;

	public ExplorerPaneViewModel(ReviewWorkspace workspace)
	{
		this.workspace = workspace;
		Files = new PrFilesPaneViewModel(workspace);
		Browser = new FileBrowserPaneViewModel(workspace);
		workspace.Scopes.Changed += () => Dispatcher.UIThread.Post(UpdateCommitScope);
		workspace.ReviewChanged += () => Dispatcher.UIThread.Post(UpdateCommitScope);
		// A viewed mark changes the count without the review or its scope changing.
		workspace.ViewedChanged += (_, _) => Dispatcher.UIThread.Post(UpdateChangedFilesHeader);
		UpdateCommitScope();
	}

	void UpdateChangedFilesHeader()
	{
		if (workspace.HeadSha is null)
		{
			ChangedFilesHeader = "CHANGED FILES";
			return;
		}
		int viewed = workspace.Files.Count(f => workspace.Store.IsViewed(f.Path));
		ChangedFilesHeader = $"CHANGED FILES  ({viewed} / {workspace.Files.Count})";
	}

	void UpdateCommitScope()
	{
		HasReview = workspace.HeadSha is not null;
		UpdateChangedFilesHeader();
		HasPullRequest = workspace.CurrentPr is not null;
		PrNumber = workspace.CurrentPr is { } current ? $"#{current.Number}" : "";
		PrTitle = workspace.CurrentPr?.Title ?? "";
		InCommitScope = workspace.Scopes.Commit is not null;
		InScope = workspace.Scopes.InScope;
		CanEnterSinceLastPass = workspace.Scopes.CanEnterSinceLastPass;
		CanEnterCommitScope = workspace.Scopes.CanEnterCommit;
		CommitScopeTip = workspace.Scopes.CommitScopeTip;
		SinceLastPassTip = workspace.Scopes.SinceLastPassTip;
		// The working tree is the last entry of the series but is not a commit, and a badge
		// reading "COMMIT 3 OF 3" over "not committed yet" contradicts itself.
		string position = $"{workspace.Scopes.CommitIndex + 1} OF {workspace.Scopes.Series.Count}";
		ScopeBadge = workspace.Scopes.Commit is { } badged
			? badged.IsWorkingTree ? $"UNCOMMITTED, {position}" : $"COMMIT {position}"
			: workspace.Scopes.InSinceLastPass ? "SINCE YOUR LAST PASS"
			: "";
		// How many commits the whole change is spread over: twenty files in one commit and
		// twenty files in twenty are different things to read, and this is the line with room
		// to say so - the section header below it is cut off by this pane's width.
		string spread = workspace.Scopes.CommitCount is { } count and > 0 ? $", {count} commit(s)" : "";
		CommitScopeLine = workspace.Scopes.Commit is { } commit
			? commit.IsWorkingTree
				? $"Uncommitted work, {position.ToLowerInvariant()}: {commit.Subject}"
				: $"Commit {position.ToLowerInvariant()}: {commit.Subject}"
			: workspace.Scopes.InSinceLastPass ? workspace.Scopes.ScopeLine
			: $"Whole change{spread}";
		CommitMessage = workspace.Scopes.Commit?.Message ?? "";
		ShortSha = workspace.Scopes.Commit is { IsWorkingTree: false } inScope ? inScope.ShortSha : "";
	}

	public void EnterCommitScope() => workspace.Scopes.EnterCommitAsync().HandleExceptions();

	public void EnterSinceLastPass() => workspace.Scopes.EnterSinceLastPassAsync().HandleExceptions();

	public void FirstCommit() => workspace.Scopes.FirstCommitAsync().HandleExceptions();

	public void StepCommit(int direction) => workspace.Scopes.StepCommitAsync(direction).HandleExceptions();

	public void LastCommit() => workspace.Scopes.LastCommitAsync().HandleExceptions();

	public void ExitCommitScope() => workspace.Scopes.ExitAsync().HandleExceptions();

	// The verification and close-out commands from the overview page, kept where the reading
	// happens rather than a tab away. Bouncing stays behind in the menu: it belongs to
	// deciding about the change, not to reading it.
	public void OpenInVsCode() => workspace.OpenInVsCodeAsync(oldSide: false).HandleExceptions();

	public void OpenPrOnHost()
	{
		if (workspace.CurrentPr is { } pr)
			workspace.OpenPrOnHostAsync(pr.Number).HandleExceptions();
	}

	public void OpenCommitOnHost()
	{
		if (ShortSha.Length > 0)
			workspace.OpenCommitOnHostAsync(ShortSha).HandleExceptions();
	}

	public void OpenReview() => workspace.OpenReviewDocument();


	public void CloseReview() => workspace.CloseReviewAsync().HandleExceptions();

	public void ReloadReview() => workspace.ReloadReviewAsync().HandleExceptions();
}
