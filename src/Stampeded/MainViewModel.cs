using CommunityToolkit.Mvvm.ComponentModel;

using Dock.Model.Controls;

using Stampeded.Docking;

namespace Stampeded;

public partial class MainViewModel : ObservableObject
{
	[ObservableProperty]
	IRootDock layout;

	public BusyTracker Busy { get; }

	[ObservableProperty]
	string windowTitle = "Stampeded!";

	/// <summary>What the status bar says about the review, phrase by phrase. Always there,
	/// whether or not anything is running: a bar that appears for a task and goes with it
	/// moves everything above it twice.</summary>
	[ObservableProperty]
	IReadOnlyList<string> stats = [];

	[ObservableProperty]
	bool isShuttingDown;

	[ObservableProperty]
	string shutdownTitle = "Closing Stampeded";

	[ObservableProperty]
	string shutdownText = "Closing Stampeded...";

	/// <summary>Whether the commands that need a compilation can be offered yet; a review is
	/// open and readable long before its semantics have loaded.</summary>
	[ObservableProperty]
	bool semanticsReady;

	/// <summary>
	/// What the menu bar may offer. A command that cannot run is greyed rather than left to
	/// fail silently: with no review open, "Close Review" that does nothing reads as a broken
	/// command instead of an unavailable one.
	/// </summary>
	[ObservableProperty]
	bool hasReview;

	[ObservableProperty]
	bool hasPullRequest;

	[ObservableProperty]
	bool canComment;

	[ObservableProperty]
	bool inScope;

	/// <summary>The whole change is what is being read - which is not the same as no scope
	/// being set: with no review open, nothing is being read at all and the scope marks
	/// belong to none of the three.</summary>
	[ObservableProperty]
	bool wholeChangeActive;

	[ObservableProperty]
	bool inCommitScope;

	[ObservableProperty]
	bool inSinceLastPassScope;

	[ObservableProperty]
	bool canEnterCommitScope;

	[ObservableProperty]
	bool canEnterSinceLastPass;

	/// <summary>What the two scope entries say of themselves, so a greyed one gives its reason
	/// rather than only its name.</summary>
	[ObservableProperty]
	string commitScopeTip = "";

	[ObservableProperty]
	string sinceLastPassTip = "";

	/// <summary>Which point "since last pass" measures from, and whether this review has one
	/// of that kind at all - a review nobody has ticked a file off in has nothing to offer
	/// under the first of them, and the entry says so instead of doing nothing.</summary>
	[ObservableProperty]
	bool passFromMarked;

	[ObservableProperty]
	bool passFromSubmitted;

	[ObservableProperty]
	bool passFromOpened;

	[ObservableProperty]
	bool passFromCommit;

	[ObservableProperty]
	bool hasPassFromMarked;

	[ObservableProperty]
	bool hasPassFromSubmitted;

	[ObservableProperty]
	bool hasPassFromOpened;

	[ObservableProperty]
	bool canChoosePassCommit;

	[ObservableProperty]
	string passFromMarkedTip = "";

	[ObservableProperty]
	string passFromSubmittedTip = "";

	[ObservableProperty]
	string passFromOpenedTip = "";

	[ObservableProperty]
	string passFromCommitTip = "";

	[ObservableProperty]
	bool hasDecompilerTestCases;

	[ObservableProperty]
	Documents.StartDocumentViewModel? startPage;

	/// <summary>Scale of the whole window's content, as it was left last time. Steps are
	/// multiplicative so each press changes the size by as much as the last one appeared to.</summary>
	[ObservableProperty]
	double zoom = ZoomPreference.Load(MinZoom, MaxZoom);

	const double ZoomStep = 1.1;
	const double MinZoom = 0.5;
	const double MaxZoom = 3.0;

	public void ZoomIn() => Zoom = Math.Min(MaxZoom, Zoom * ZoomStep);

	public void ZoomOut() => Zoom = Math.Max(MinZoom, Zoom / ZoomStep);

	public void ZoomReset() => Zoom = 1.0;

	partial void OnZoomChanged(double value)
	{
		ZoomState.Set(value);
		// Written as it changes rather than on the way out: a session that ends by being killed
		// still meant its last zoom.
		ZoomPreference.Save(value);
	}

	/// <summary>Whose pull request it is - "GitHub", "Azure DevOps" - for the menu items that
	/// name the host.</summary>
	public string HostName => App.Workspace?.HostName ?? "GitHub";

	/// <summary>False for the window an app started outside any repository opens on: the
	/// folder under it is only where the app happened to be started, which is neither a recent
	/// repository nor something to put in the title as one.</summary>
	readonly bool hasRepository;

	/// <param name="noRepository">Why there is no repository to open, or null when there is one.</param>
	public MainViewModel(string? noRepository = null)
	{
		hasRepository = noRepository is null;
		// Before anything reads the list. Both views that show it - this menu and the start
		// page - snapshot it while this constructor runs, so a repository recorded at the end
		// of it was missing from both until the next start.
		// The popups are scaled by a transform of their own, which the property setter keeps in
		// step - but nothing set it, so a remembered zoom has to hand it over here.
		ZoomState.Set(Zoom);
		if (hasRepository)
			RecentRepos.Record(Program.RepoPath);
		var workspace = new ReviewWorkspace(Program.RepoPath, Program.Host) { NoRepository = noRepository };
		Busy = workspace.Busy;
		App.Workspace = workspace;
		var factory = new StampededDockFactory(workspace);
		layout = factory.Open();
		workspace.Factory = factory;
		workspace.Documents = factory.Documents;
		workspace.OpenStart();
		StartPage = workspace.StartPage;
		workspace.ReviewChanged += UpdateTitle;
		workspace.ReviewChanged += RefreshReviewState;
		workspace.Scopes.Changed += RefreshReviewState;
		workspace.SemanticsChanged += () =>
			Avalonia.Threading.Dispatcher.UIThread.Post(() => SemanticsReady = workspace.SemanticsReady);
		// Everything a phrase of the status bar is read from. Some of these are raised off the
		// UI thread, and several arrive together when a review opens, so each only asks.
		workspace.ReviewChanged += PostStats;
		workspace.Scopes.Changed += PostStats;
		workspace.ViewedChanged += (_, _) => PostStats();
		workspace.Comments.Changed += PostStats;
		workspace.ChecksLoaded += PostStats;
		workspace.PrStateChanged += PostStats;
		UpdateStats();
		UpdateTitle();
		RefreshReviewState();
	}

	public void ResetLayout()
	{
		if (App.Workspace?.Factory is { } factory)
			Layout = factory.Reset();
	}

	/// <summary>Reads the review's state in one place, on the events that can change it. The
	/// state of the tab in front is not here: it has no event, and the menu reads it when it
	/// opens instead.</summary>
	void RefreshReviewState()
	{
		var workspace = App.Workspace;
		HasReview = workspace is { CurrentPr: not null } or { LocalRange: not null };
		HasPullRequest = workspace?.CurrentPr is not null;
		CanComment = workspace?.Comments.CanComment ?? false;
		InScope = workspace?.Scopes.InScope ?? false;
		WholeChangeActive = HasReview && !InScope;
		InCommitScope = workspace?.Scopes.Commit is not null;
		InSinceLastPassScope = workspace?.Scopes.InSinceLastPass ?? false;
		CanEnterCommitScope = workspace?.Scopes.CanEnterCommit ?? false;
		CanEnterSinceLastPass = workspace?.Scopes.CanEnterSinceLastPass ?? false;
		UpdatePassBaselines(workspace);
		CommitScopeTip = workspace?.Scopes.CommitScopeTip ?? "";
		SinceLastPassTip = workspace?.Scopes.SinceLastPassTip ?? "";
		HasDecompilerTestCases = workspace?.HasDecompilerTestCases ?? false;
		ScopePalette.Set(workspace);
	}

	/// <summary>What each of the three points has to offer, for the entries that choose one.
	/// The list is the scope's, so the menu bar and the button's dropdown say the same thing.</summary>
	void UpdatePassBaselines(ReviewWorkspace? workspace)
	{
		var options = workspace?.Scopes.PassBaselineOptions ?? [];
		PassFromMarked = InUse(PassBaselineKind.MarkedViewed);
		PassFromSubmitted = InUse(PassBaselineKind.SubmittedReview);
		PassFromOpened = InUse(PassBaselineKind.Opened);
		PassFromCommit = InUse(PassBaselineKind.Commit);
		HasPassFromMarked = Available(PassBaselineKind.MarkedViewed);
		HasPassFromSubmitted = Available(PassBaselineKind.SubmittedReview);
		HasPassFromOpened = Available(PassBaselineKind.Opened);
		CanChoosePassCommit = Available(PassBaselineKind.Commit);
		PassFromMarkedTip = Tip(PassBaselineKind.MarkedViewed);
		PassFromSubmittedTip = Tip(PassBaselineKind.SubmittedReview);
		PassFromOpenedTip = Tip(PassBaselineKind.Opened);
		PassFromCommitTip = Tip(PassBaselineKind.Commit);

		PassBaselineOption? Option(PassBaselineKind kind) => options.FirstOrDefault(o => o.Kind == kind);
		bool InUse(PassBaselineKind kind) => Option(kind)?.InUse ?? false;
		bool Available(PassBaselineKind kind) => Option(kind)?.Available ?? false;
		string Tip(PassBaselineKind kind) => Option(kind)?.Tip ?? "";
	}

	void PostStats() => Avalonia.Threading.Dispatcher.UIThread.Post(UpdateStats);

	void UpdateStats()
	{
		var workspace = App.Workspace;
		if (!hasRepository || workspace is null)
		{
			Stats = ["no repository open"];
			return;
		}
		string head = workspace.HeadSha is { Length: >= 7 } sha ? $" at {sha[..7]}" : "";
		string? review = workspace switch {
			{ CurrentPr: { } pr } => $"PR #{pr.Number}{head}",
			{ LocalRange: { } range } => $"{range.Base}..{range.Head}{head}",
			_ => null,
		};
		string? scope = workspace.Scopes switch {
			{ Commit: { } commit } => $"commit {commit.ShortSha}",
			{ InSinceLastPass: true } => "since your last pass",
			_ => null,
		};
		Stats = Core.Review.ReviewStats.Describe(
			$"{Path.GetFileName(Program.RepoPath)} on {workspace.HostName}", review, scope,
			workspace.Files.Count(f => workspace.Store.IsViewed(f.Path)), workspace.Files.Count,
			workspace.Comments.Drafts.Count, workspace.Checks, workspace.Offline);
	}

	void UpdateTitle()
	{
		string repo = hasRepository ? $"{Path.GetFileName(Program.RepoPath)}  ({Program.RepoPath})" : "no repository";
		WindowTitle = App.Workspace switch {
			{ CurrentPr: { } pr } => $"Stampeded!  -  {repo}  -  PR #{pr.Number}",
			{ LocalRange: { } range } => $"Stampeded!  -  {repo}  -  {range.Head}",
			_ => $"Stampeded!  -  {repo}",
		};
	}
}
