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

/// <summary>One thing a row can put on the clipboard. The text is asked for when the item is
/// chosen, because some of it - a pull request's link, a remote's address - is a question to
/// the host or to git, and not worth asking for every menu that is merely opened.</summary>
public sealed record CopyItem(string Label, Func<Task<string?>> Text)
{
	public CopyItem(string label, string text) : this(label, () => Task.FromResult<string?>(text)) { }
}

/// <summary>
/// Whatever names something - a commit, a branch, a pull request, a file, a remote - can be
/// copied from wherever it is shown. The answer hangs on what the row under the pointer stands
/// for, not on the view that lists it, so there is one place that says what a commit offers
/// and every list of commits offers the same.
///
/// The items join the context menu the control already has; where it has none, they are the
/// menu.
/// </summary>
static class CopyMenu
{
	/// <summary>Marks the items this class put into a menu it does not own, so the next
	/// opening can take them out again: the menu is one object for every row of its list.</summary>
	static readonly object Ours = new();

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
		IReadOnlyList<CopyItem> items = [];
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
				// file tree's menu is about files, not about the review the tree sits in.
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

	static void Merge(ContextMenu menu, IReadOnlyList<CopyItem> items, TopLevel top)
	{
		foreach (var stale in menu.Items.OfType<Control>().Where(c => ReferenceEquals(c.Tag, Ours)).ToList())
			menu.Items.Remove(stale);
		if (items.Count == 0)
			return;
		if (menu.Items.Count > 0)
			menu.Items.Add(new Separator { Tag = Ours });
		foreach (var item in items)
		{
			var entry = new MenuItem { Header = "Copy " + item.Label, Tag = Ours };
			entry.Click += (_, _) => CopyAsync(top, item).HandleExceptions();
			menu.Items.Add(entry);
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
	public static IReadOnlyList<CopyItem> For(object? data) => data switch {
		CommitRow { IsUncommitted: false } row => Commit(row.Commit),
		CommitLine { IsUncommitted: false } line => Items(
			("Short Hash", line.ShortSha), ("Subject", line.Subject), ("Message", line.Message)),
		CommitFileRow row => [.. File(PathCopy.ForRelative(row.Path)), .. Items(("Commit Hash", row.Sha))],
		BranchRow row => Branch(row),
		PrSummary pr => PullRequest(pr.Number, pr.Title, pr.HeadRefName, pr.BaseRefName, pr.Author?.Login, pr.HeadRefOid),
		MergeQueueRow row => PullRequest(row.Entry.Pr, row.Entry.Title, null, null, null, row.Entry.HeadSha),
		IssueRef issue => Items(("Issue Number", issue.Number.ToString()), ("Title", issue.Title)),
		CheckRow row => Items(("Check Name", row.Check.Name), ("Link", row.Check.Link)),
		CheckLine line => Items(("Check Name", line.Name), ("Link", line.Link)),
		CommentRow row => [.. Location(row.RelPath, row.Line), .. Items(("Comment", row.Body), ("Link", row.Url))],
		ReviewCommentRow row => [.. Location(row.RelPath, row.Line), .. Items(("Comment", row.Body))],
		ReferenceRow row => Location(row.Item.RelPath, row.Item.Line),
		CallSiteNode node => Location(node.Site.RelPath, node.Site.Line),
		CallMemberNode node => [.. Items(("Name", node.Item.Node.Display)), .. Location(node.Item.RelPath, node.Item.Node.Line)],
		StructureNode node => [.. Items(("Name", node.Text as string)), .. Location(node.RelPath, node.BlobLine)],
		MapNode { Entry: { } entry } => [.. Items(("Name", entry.Display)), .. Location(entry.RelPath, entry.Line)],
		MemberRow { Entry: { } entry } => [.. Items(("Name", entry.Display)), .. Location(entry.RelPath, entry.Line)],
		FileCostRow row => File(PathCopy.ForRelative(row.Path)),
		TestRow row => Items(("Test Name", row.Result.TestName), ("Error Message", row.Result.ErrorMessage)),
		// A row that is nothing but its own text, which is how the list of repositories is
		// kept: a folder, or the address a repository was opened from.
		string text when !text.Any(char.IsWhiteSpace) && Path.IsPathRooted(text) => Repository(text),
		string text when !text.Any(char.IsWhiteSpace) && text.Contains(':') => Items(("URL", text)),
		// The views that are about the review as a whole rather than about one thing in it.
		ExplorerPaneViewModel or OverviewDocumentViewModel or ReviewDocumentViewModel => Review(),
		_ => File(PathCopy.FromDataContext(data)),
	};

	static IReadOnlyList<CopyItem> Items(params (string Label, string? Text)[] pairs)
		=> [.. pairs.Where(p => !string.IsNullOrEmpty(p.Text)).Select(p => new CopyItem(p.Label, p.Text!))];

	static IReadOnlyList<CopyItem> Commit(CommitInfo commit)
		=> Items(("Commit Hash", commit.Sha), ("Short Hash", commit.ShortSha), ("Subject", commit.Subject),
			("Message", commit.Message), ("Author", commit.Author));

	static IReadOnlyList<CopyItem> File(FilePathCopyTarget? file)
		=> file is null ? [] : Items(("File Name", file.Name), ("Path", file.Path), ("Relative Path", file.RelativePath));

	/// <summary>A place in a file: the file's own names, and the path with its line the way a
	/// compiler or an editor's go-to box writes it.</summary>
	static IReadOnlyList<CopyItem> Location(string? relPath, int? line)
	{
		if (string.IsNullOrEmpty(relPath))
			return [];
		return [.. File(PathCopy.ForRelative(relPath)), .. Items(("Path with Line", line is > 0 ? $"{relPath}:{line}" : null))];
	}

	static IReadOnlyList<CopyItem> Branch(BranchRow row)
		=> [.. Items((row.IsStash ? "Stash Name" : "Branch Name", row.Info.Name), ("Commit Hash", row.Info.Sha),
				("Subject", row.Info.Subject), ("Worktree Path", row.WorktreePath)),
			.. row.PrNumber is { } number ? PullRequest(number, null, null, null, null, null) : []];

	static IReadOnlyList<CopyItem> PullRequest(
		int number, string? title, string? head, string? @base, string? author, string? headSha)
	{
		var items = new List<CopyItem> { new("PR Number", number.ToString()) };
		if (App.Workspace is { } workspace)
			items.Add(new("PR Link", () => workspace.Host.PrUrlAsync(number)));
		items.AddRange(Items(("PR Title", title), ("Head Branch", head), ("Base Branch", @base),
			("Author", author), ("Head Commit Hash", headSha)));
		return items;
	}

	static IReadOnlyList<CopyItem> Repository(string path)
		=> [.. Items(("Path", path), ("Folder Name", Path.GetFileName(path))),
			new("Remote URL", async () => await new GitService(path).GetRemoteUrlAsync())];

	/// <summary>What the review on screen is of. Empty until one is open.</summary>
	static IReadOnlyList<CopyItem> Review()
	{
		if (App.Workspace is not { HeadSha: not null } workspace)
			return [];
		var items = new List<CopyItem>();
		if (workspace.CurrentPr is { } pr)
			items.AddRange(PullRequest(pr.Number, pr.Title, pr.HeadRefName, pr.BaseRefName, pr.Author?.Login, null));
		else if (workspace.LocalRange is { } range)
			items.AddRange(Items(("Head Revision", range.Head), ("Base Revision", range.Base)));
		items.AddRange(Items(("Commit Being Read", workspace.Scopes.Commit?.Sha),
			("Head Commit Hash", workspace.HeadSha), ("Base Commit Hash", workspace.BaseSha)));
		items.Add(new("Remote URL", async () => await workspace.Git.GetRemoteUrlAsync()));
		items.AddRange(Items(("Repository Path", workspace.RepoPath), ("Worktree Path", workspace.WorktreePath)));
		return items;
	}
}
