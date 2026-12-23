using System.Collections.ObjectModel;

using CommunityToolkit.Mvvm.ComponentModel;

using Avalonia.Media;

using Dock.Model.Mvvm.Controls;

using Stampeded.Core.Git;
using Stampeded.Core.Infra;

namespace Stampeded.Panes;

public sealed partial class CommitsState : ObservableObject
{
	[ObservableProperty]
	string status = "Open a review to list its commits.";

	/// <summary>The selected commit's whole message. The list can only show the subject,
	/// and a commit whose reasoning lives in its body says nothing there.</summary>
	[ObservableProperty]
	string selectedMessage = "";

	[ObservableProperty]
	CommitRow? selectedCommit;

	/// <summary>The row of the commit the review is narrowed to, null while it is not narrowed
	/// to one.</summary>
	[ObservableProperty]
	CommitRow? currentCommit;
}

public sealed partial class CommitRow(CommitInfo commit, bool isUncommitted = false) : ObservableObject
{
	public CommitInfo Commit => commit;

	public bool IsUncommitted => isUncommitted;

	/// <summary>Whether this is the commit the review is narrowed to. It changes on a row that
	/// stays in the list, so that stepping through the series moves the mark and nothing else.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(Display), nameof(Weight))]
	bool isCurrent;

	public string Display
	{
		get
		{
			string mark = IsCurrent ? "> " : "  ";
			if (IsUncommitted)
				return $"{mark}uncommitted   {Commit.Subject}";
			string author = Commit.Author.Length > 14 ? Commit.Author[..14] : Commit.Author;
			return $"{mark}{Commit.ShortSha}  {Commit.Date}  {author,-14}  {Commit.Subject}";
		}
	}

	public FontWeight Weight => IsUncommitted || IsCurrent ? FontWeight.SemiBold : FontWeight.Normal;
}

/// <summary>A file within a commit, or - when the sha is empty - within the working tree.</summary>
public sealed record CommitFileRow(string Sha, char Status, string Path)
{
	public string Display => $"{Status}  {Path}";

	public bool IsUncommitted => Sha.Length == 0;
}

/// <summary>
/// The review range's commits, newest first; selecting one lists its files, and opening
/// a file shows that commit's change as a historical diff. Reading the change as its
/// commit narrative is an understanding overlay - the review scope stays the full range, and
/// the list stays the whole series when the review is narrowed to one commit or to the last
/// pass: it is where the reader sees what else there is.
/// </summary>
public class CommitsPaneViewModel : Tool
{
	readonly ReviewWorkspace workspace;

	public ObservableCollection<CommitRow> Commits { get; } = [];
	public ObservableCollection<CommitFileRow> CommitFiles { get; } = [];
	public CommitsState State { get; } = new();
	public string HostName => workspace.HostName;
	public bool CanReviewCommits => workspace.Scopes.CanEnterCommit;

	public CommitsPaneViewModel(ReviewWorkspace workspace)
	{
		this.workspace = workspace;
		workspace.ReviewChanged += () => LoadAsync().HandleExceptions();
	}

	async Task LoadAsync()
	{
		// Gathered and swapped in at the end: the review announces itself more than once as
		// the parts of it arrive, and a clear before the awaits lets two runs both fill the list.
		var rows = new List<CommitRow>();
		// The rows already listed are marked before git is asked for anything: a step through
		// the series lists the same commits, and its mark should not wait for the re-read.
		MarkCurrent();
		if (workspace.Scopes.ReviewRange is null)
		{
			ShowRows(rows);
			return;
		}
		// With a commit selected, the line describes that commit.
		if (State.SelectedCommit is null)
			State.Status = "Loading commits...";
		try
		{
			// The working tree leads the list when the review's head is one: it sits on top
			// of every commit below it.
			if (workspace.DirtyWorktreePath is { } dirty)
			{
				var pending = await workspace.Git.DiffWorkingTreeAsync(dirty, "HEAD");
				if (pending.Count > 0)
				{
					rows.Add(new CommitRow(
						new CommitInfo("", "uncommitted", "", "", $"{pending.Count} file(s) not committed"),
						isUncommitted: true));
				}
			}
			var commits = await workspace.Scopes.GetRangeCommitsAsync();
			foreach (var commit in commits)
				rows.Add(new CommitRow(commit));
			ShowRows(rows);
			if (State.SelectedCommit is null)
			{
				State.Status = $"{commits.Count} commit(s) in the review range"
					+ (rows.Count > commits.Count ? ", plus uncommitted work" : "")
					+ ". Select one to see its files.";
			}
		}
		catch (ToolFailedException ex)
		{
			ShowRows(rows);
			State.Status = ExternalTool.Explain(ex);
		}
	}

	/// <summary>
	/// Puts the rows on screen. An unchanged list is left alone, which keeps the selection, its
	/// files and the scroll position; a changed one selects the same commit again if it is still
	/// there.
	/// </summary>
	void ShowRows(List<CommitRow> rows)
	{
		if (!rows.Select(r => r.Commit).SequenceEqual(Commits.Select(r => r.Commit)))
		{
			// Read before the list is emptied, which clears the selection through the binding.
			string? selected = State.SelectedCommit?.Commit.Sha;
			Commits.Replace(rows);
			State.SelectedCommit = rows.FirstOrDefault(r => r.Commit.Sha == selected);
			if (State.SelectedCommit is null)
			{
				CommitFiles.Clear();
				State.SelectedMessage = "";
			}
		}
		else if (State.SelectedCommit is { IsUncommitted: true } row)
		{
			// The same number of uncommitted files does not mean the same files.
			SelectCommit(row);
		}
		MarkCurrent();
	}

	void MarkCurrent()
	{
		string? current = workspace.Scopes.Commit?.Sha;
		foreach (var row in Commits)
			row.IsCurrent = row.Commit.Sha == current;
		State.CurrentCommit = Commits.FirstOrDefault(r => r.IsCurrent);
	}

	public void SelectCommit(CommitRow row)
	{
		State.SelectedMessage = row.IsUncommitted ? "" : row.Commit.Message;
		if (row.IsUncommitted)
			LoadUncommittedFilesAsync().HandleExceptions();
		else
			LoadFilesAsync(row.Commit).HandleExceptions();
	}

	async Task LoadUncommittedFilesAsync()
	{
		var rows = new List<CommitFileRow>();
		if (workspace.DirtyWorktreePath is not { } dirty)
		{
			CommitFiles.Replace(rows);
			return;
		}
		var files = await workspace.Git.DiffWorkingTreeAsync(dirty, "HEAD");
		foreach (var file in files)
		{
			char status = file.Kind switch {
				Core.Diff.FileChangeKind.Added => 'A',
				Core.Diff.FileChangeKind.Deleted => 'D',
				Core.Diff.FileChangeKind.Renamed => 'R',
				_ => 'M',
			};
			rows.Add(new CommitFileRow("", status, file.Path));
		}
		CommitFiles.Replace(rows);
		State.Status = $"Uncommitted in {dirty}  -  {files.Count} file(s); double-click to open.";
	}

	async Task LoadFilesAsync(CommitInfo commit)
	{
		var rows = new List<CommitFileRow>();
		try
		{
			var files = await workspace.Git.DiffNameStatusAsync($"{commit.Sha}^", commit.Sha);
			foreach (var (status, path) in files)
				rows.Add(new CommitFileRow(commit.Sha, status, path));
			State.Status = $"{commit.ShortSha} {commit.Subject}  -  {files.Count} file(s); double-click to open.";
		}
		catch (ToolFailedException)
		{
			// Root commits have no parent; show the whole commit instead.
			State.Status = $"{commit.ShortSha} has no parent; open it as text via double-click.";
		}
		CommitFiles.Replace(rows);
	}

	public void OpenFile(CommitFileRow row)
	{
		// Uncommitted files have no commit to diff against a parent; the review's own diff
		// of that file already shows the working tree.
		if (row.IsUncommitted)
			workspace.NavigateToFileLineAsync(row.Path, 1, oldSide: false, record: true).HandleExceptions();
		else
			workspace.OpenHistoricalDiffAsync(row.Sha, row.Path).HandleExceptions();
	}

	public void ReviewCommit(CommitRow row)
	{
		if (!row.IsUncommitted && row.Commit.Sha.Length > 0)
			workspace.Scopes.GoToCommitAsync(row.Commit.Sha).HandleExceptions();
	}

	public void OpenCommitOnHost(CommitRow row)
	{
		if (!row.IsUncommitted && row.Commit.Sha.Length > 0)
			workspace.OpenCommitOnHostAsync(row.Commit.Sha).HandleExceptions();
	}
}
