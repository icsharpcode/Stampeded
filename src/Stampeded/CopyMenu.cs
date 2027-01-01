using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

using Stampeded.Core.Git;
using Stampeded.Core.Infra;
using Stampeded.Core.PullRequests;
using Stampeded.Documents;
using Stampeded.Panes;

namespace Stampeded;

/// <summary>One entry a row puts into its context menu.</summary>
public abstract record RowItem;

/// <summary>A way to open what the row names outside this window.</summary>
public sealed record OpenItem(string Header, Func<ReviewWorkspace, Task> Open) : RowItem;

/// <summary>One thing a row can put on the clipboard. The text is asked for when the item is
/// chosen, because some of it - a pull request's link, a remote's address - is a question to
/// the host or to git, and not worth asking for every menu that is merely opened.</summary>
public sealed record CopyItem(string Label, Func<Task<string?>> Text) : RowItem
{
	public CopyItem(string label, string text) : this(label, () => Task.FromResult<string?>(text)) { }
}

/// <summary>
/// Whatever names something - a commit, a branch, a pull request, a file, a remote - can be
/// copied from wherever it is shown. The answer hangs on what the row under the pointer stands
/// for, not on the view that lists it, so there is one place that says what a commit offers
/// and every list of commits offers the same. What is on disk can be opened from the same
/// place: a file in VS Code, and the folder it is in.
///
/// A file is never handed to the desktop to open as it sees fit. It comes from the change
/// under review, and for a script or a program "open" means "run".
///
/// The items join the context menu the control already has; where it has none, they are the
/// menu.
/// </summary>
static class CopyMenu
{
	/// <summary>Marks the items this class put into a menu it does not own, so the next
	/// opening can take them out again: the menu is one object for every row of its list.</summary>
	static readonly object Ours = new();

	const string InVsCode = "Open in VS Code";

	public static void Register()
		=> InputElement.ContextRequestedEvent.AddClassHandler<TopLevel>(OnContextRequested, RoutingStrategies.Tunnel);

	/// <summary>
	/// Runs on the way down to the control that was clicked, which is before any context menu
	/// has looked at the request: late enough to know the row, early enough to change the menu
	/// that is about to open.
	/// </summary>
	static void OnContextRequested(TopLevel top, ContextRequestedEventArgs e)
	{
		if (e.Handled || e.Source is not Control source)
			return;
		IReadOnlyList<RowItem> items = [];
		object? seen = null;
		foreach (var control in source.GetSelfAndVisualAncestors().OfType<Control>())
		{
			// Inside a menu or another popup there is no row to speak for, and a text box or
			// selectable text has a menu of its own that already copies.
			if (control is MenuBase or PopupRoot or OverlayPopupHost || control.ContextFlyout is not null)
				return;
			if (items.Count == 0 && control.DataContext is { } data && !ReferenceEquals(data, seen))
			{
				seen = data;
				items = For(data);
			}
			if (control.ContextMenu is { } existing)
			{
				// What the menu's owner stands for is as far out as the search goes: the
				// file tree's menu is about files, not about the review the tree sits in. The
				// diff's own menu opens VS Code at the line under the pointer, on that line's
				// side, which the file as a whole cannot.
				if (seen is DiffDocumentViewModel && control is AvaloniaEdit.TextEditor)
					items = [.. items.Where(i => i is not OpenItem { Header: InVsCode })];
				Merge(existing, items, top);
				return;
			}
		}
		if (items.Count == 0)
			return;
		var menu = new ContextMenu();
		Merge(menu, items, top);
		if (!e.TryGetPosition(null, out _))
			menu.Placement = PlacementMode.Bottom;
		menu.Open(source);
		e.Handled = true;
	}

	static void Merge(ContextMenu menu, IReadOnlyList<RowItem> items, TopLevel top)
	{
		foreach (var stale in menu.Items.OfType<Control>().Where(c => ReferenceEquals(c.Tag, Ours)).ToList())
			menu.Items.Remove(stale);
		menu.Opening -= HideStraySeparators;
		menu.Opening += HideStraySeparators;
		if (items.Count == 0)
			return;
		if (menu.Items.Count > 0)
			menu.Items.Add(new Separator { Tag = Ours });
		var opens = items.OfType<OpenItem>().ToList();
		foreach (var item in opens)
		{
			var entry = new MenuItem { Header = item.Header, Tag = Ours };
			entry.Click += (_, _) => OpenAsync(item).HandleExceptions();
			menu.Items.Add(entry);
		}
		if (opens.Count > 0 && opens.Count < items.Count)
			menu.Items.Add(new Separator { Tag = Ours });
		foreach (var item in items.OfType<CopyItem>())
		{
			var entry = new MenuItem { Header = "Copy " + item.Label, Tag = Ours };
			entry.Click += (_, _) => CopyAsync(top, item).HandleExceptions();
			menu.Items.Add(entry);
		}
	}

	/// <summary>A view hides the entries that do not apply to the row, which can leave a
	/// separator with nothing on one side of it, or a menu with nothing in it at all.
	/// Subscribed after the view's own handler, so it sees what that one left.</summary>
	static void HideStraySeparators(object? sender, System.ComponentModel.CancelEventArgs e)
	{
		bool any = false;
		Separator? pending = null;
		foreach (var item in ((ContextMenu)sender!).Items.OfType<Control>())
		{
			if (item is Separator separator)
			{
				separator.IsVisible = false;
				if (any)
					pending ??= separator;
			}
			else if (item.IsVisible)
			{
				any = true;
				if (pending is not null)
					pending.IsVisible = true;
				pending = null;
			}
		}
		e.Cancel |= !any;
	}

	static async Task OpenAsync(OpenItem item)
	{
		if (App.Workspace is not { } workspace)
			return;
		try
		{
			await item.Open(workspace);
		}
		catch (ToolFailedException ex)
		{
			workspace.PostStatus($"{item.Header} failed: {ExternalTool.Explain(ex)}");
		}
	}

	static async Task CopyAsync(TopLevel top, CopyItem item)
	{
		string? text;
		try
		{
			text = await item.Text();
		}
		catch (ToolFailedException ex)
		{
			App.Workspace?.PostStatus($"{item.Label} could not be read: {ExternalTool.Explain(ex)}");
			return;
		}
		if (string.IsNullOrEmpty(text) || top.Clipboard is not { } clipboard)
		{
			App.Workspace?.PostStatus($"Nothing to copy: there is no {item.Label} here.");
			return;
		}
		await clipboard.SetTextAsync(text);
		// One line of it: a commit message is copied whole, and a status line is one line.
		string shown = text.Split('\n', 2)[0].TrimEnd();
		App.Workspace?.PostStatus($"Copied {item.Label} to the clipboard: {shown}");
	}

	/// <summary>What a row offers. A row that names nothing answers with nothing, and gets
	/// no menu for it.</summary>
	public static IReadOnlyList<RowItem> For(object? data) => data switch {
		CommitRow { IsUncommitted: false } row => Commit(row.Commit),
		CommitLine { IsUncommitted: false } line => [.. OnHost("Open", w => w.OpenCommitOnHostAsync(line.ShortSha)), .. Items(
			("Short Hash", line.ShortSha), ("Message", line.Message))],
		CommitFileRow row => [.. File(PathCopy.ForRelative(row.Path)), .. Items(("Commit Hash", row.Sha))],
		BranchRow row => Branch(row),
		PrSummary pr => PullRequest(pr.Number, pr.HeadRefName, pr.BaseRefName),
		MergeQueueRow row => PullRequest(row.Entry.Pr),
		IssueRef issue => [.. Link(App.Workspace?.IssueUrlPrefix is { Length: > 0 } prefix ? prefix + issue.Number : null), .. Items(("Issue Number", issue.Number.ToString()), ("Title", issue.Title))],
		CheckRow row => [.. Link(row.Check.Link), .. Items(("Check Name", row.Check.Name), ("Link", row.Check.Link))],
		CheckLine line => [.. Link(line.Link), .. Items(("Check Name", line.Name), ("Link", line.Link))],
		CommentRow row => [.. Location(row.RelPath, row.Line, row.OldSide), .. Link(row.Url),
			.. Items(("Comment", row.Body), ("Link", row.Url))],
		ReviewCommentRow row => [.. Location(row.RelPath, row.Line, row.OldSide), .. Items(("Comment", row.Body))],
		ReferenceRow row => Location(row.Item.RelPath, row.Item.Line, row.Item.OldSide),
		CallSiteNode node => Location(node.Site.RelPath, node.Site.Line, node.Site.OldSide),
		CallMemberNode node => [.. Items(("Name", node.Item.Node.Display)), .. Location(node.Item.RelPath, node.Item.Node.Line, node.Item.OldSide)],
		StructureNode node => [.. Items(("Name", node.Text as string)), .. Location(node.RelPath, node.BlobLine, node.OldSide)],
		MapNode { Entry: { } entry } => [.. Items(("Name", entry.Display)), .. Location(entry.RelPath, entry.Line, entry.OldSide)],
		MemberRow { Entry: { } entry } => [.. Items(("Name", entry.Display)), .. Location(entry.RelPath, entry.Line, entry.OldSide)],
		FileCostRow row => File(PathCopy.ForRelative(row.Path)),
		TestRow row => Items(("Test Name", row.Result.TestName), ("Error Message", row.Result.ErrorMessage)),
		// A row that is nothing but its own text, which is how the list of repositories is
		// kept: a folder, or the address a repository was opened from.
		string text when !text.Contains('\n') && Path.IsPathRooted(text) => Repository(text),
		string text when !text.Any(char.IsWhiteSpace) && text.Contains(':') => Items(("URL", text)),
		FileBrowserPaneViewModel { State.Location: { } worktree } => [.. Worktree(worktree), .. Items(("Path", worktree))],
		// The views that are about the review as a whole rather than about one thing in it.
		ExplorerPaneViewModel or OverviewDocumentViewModel or ReviewDocumentViewModel => Review(),
		_ => File(PathCopy.FromDataContext(data)),
	};

	static IReadOnlyList<RowItem> Items(params (string Label, string? Text)[] pairs)
		=> [.. pairs.Where(p => !string.IsNullOrEmpty(p.Text)).Select(p => new CopyItem(p.Label, p.Text!))];

	static IReadOnlyList<RowItem> Commit(CommitInfo commit)
		=> [.. OnHost("Open", w => w.OpenCommitOnHostAsync(commit.Sha)),
			.. Items(("Commit Hash", commit.Sha), ("Message", commit.Message))];

	/// <summary>An entry for the host's page of something, and the status line for why there
	/// is none to open.</summary>
	static IReadOnlyList<RowItem> OnHost(string verb, Func<ReviewWorkspace, Task<string>> open)
		=> App.Workspace is not { } workspace ? [] : [new OpenItem($"{verb} on {workspace.HostName}", async w => {
			if (await open(w) is { Length: > 0 } problem)
				w.PostStatus(problem);
		})];

	/// <summary>A link somebody else wrote - a check's comes from whatever service ran it - so
	/// only a web page is opened, and nothing the desktop has another handler for.</summary>
	static IReadOnlyList<RowItem> Link(string? url)
		=> Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is ("https" or "http")
			? [new OpenItem("Open Link", w => w.OpenUrlAsync(url!))] : [];

	static IReadOnlyList<RowItem> File(FilePathCopyTarget? file, int? line = null, bool oldSide = false)
		=> file is null ? [] : [.. Opens(file, line, oldSide),
			.. Items(("File Name", Directory.Exists(file.Path) ? null : file.Name), ("Path", file.Path), ("Relative Path", file.RelativePath))];

	/// <summary>How the file or folder can be opened, which takes it being there: a file the
	/// change deletes has a path and nothing at it. A line of the old side is a line of the
	/// base checkout, where the editor has to be sent instead.</summary>
	static IReadOnlyList<RowItem> Opens(FilePathCopyTarget file, int? line, bool oldSide)
	{
		if (oldSide)
			return [new OpenItem("Open Base in VS Code", w => w.OpenInVsCodeAsync(true, file.RelativePath, line ?? 1))];
		if (Directory.Exists(file.Path))
			return [new OpenItem("Open Folder", w => w.OpenFolderAsync(file.Path))];
		if (!System.IO.File.Exists(file.Path))
			return [];
		return [new OpenItem(InVsCode, w => w.OpenInVsCodeAsync(false, file.RelativePath, line ?? 1)),
			new OpenItem("Open Containing Folder", w => w.OpenFolderAsync(Path.GetDirectoryName(file.Path)!))];
	}

	/// <summary>A place in a file: the file's own names, and the path with its line the way a
	/// compiler or an editor's go-to box writes it.</summary>
	static IReadOnlyList<RowItem> Location(string? relPath, int? line, bool oldSide = false)
	{
		if (string.IsNullOrEmpty(relPath))
			return [];
		return [.. File(PathCopy.ForRelative(relPath), line, oldSide), .. Items(("Path with Line", line is > 0 ? $"{relPath}:{line}" : null))];
	}

	static IReadOnlyList<RowItem> Branch(BranchRow row)
		=> [.. row.WorktreePath is { } worktree
				? [new OpenItem("Open Worktree Folder", w => w.OpenFolderAsync(worktree))] : (RowItem[])[],
			.. Items((row.IsStash ? "Stash Name" : "Branch Name", row.Info.Name), ("Commit Hash", row.Info.Sha),
				("Worktree Path", row.WorktreePath)),
			.. row.PrNumber is { } number ? PullRequest(number) : []];

	static IReadOnlyList<RowItem> PullRequest(int number, string? head = null, string? @base = null)
	{
		List<RowItem> items = [.. OnHost("Open PR", w => w.OpenPrOnHostAsync(number)), new CopyItem("PR Number", number.ToString())];
		if (App.Workspace is { } workspace)
			items.Add(new CopyItem("PR Link", () => workspace.Host.PrUrlAsync(number)));
		items.AddRange(Items(("Head Branch", head), ("Base Branch", @base)));
		return items;
	}

	static IReadOnlyList<RowItem> Repository(string path)
		=> [.. Directory.Exists(path) ? [new OpenItem("Open Folder", w => w.OpenFolderAsync(path))] : (RowItem[])[],
			.. Items(("Path", path)),
			new CopyItem("Remote URL", async () => await new GitService(path).GetRemoteUrlAsync())];

	static IReadOnlyList<RowItem> Worktree(string path)
		=> [new OpenItem("Open Worktree in VS Code", w => w.OpenInVsCodeAsync(oldSide: false)),
			new OpenItem("Open Worktree Folder", w => w.OpenFolderAsync(path))];

	/// <summary>What the review on screen is of. Empty until one is open.</summary>
	static IReadOnlyList<RowItem> Review()
	{
		if (App.Workspace is not { HeadSha: not null } workspace)
			return [];
		var items = new List<RowItem>();
		if (workspace.WorktreePath is { } worktree)
			items.AddRange(Worktree(worktree));
		if (workspace.CurrentPr is { } pr)
			items.AddRange(PullRequest(pr.Number, pr.HeadRefName, pr.BaseRefName));
		else if (workspace.LocalRange is { } range)
			items.AddRange(Items(("Head Revision", range.Head), ("Base Revision", range.Base)));
		items.AddRange(Items(("Head Commit Hash", workspace.HeadSha), ("Worktree Path", workspace.WorktreePath)));
		return items;
	}
}
