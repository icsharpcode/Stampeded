using Avalonia.Media;

using CommunityToolkit.Mvvm.ComponentModel;

using Stampeded.Core.PullRequests;

namespace Stampeded.Documents;

/// <summary>One repository the start page lists. Its path is known at once; what it is and
/// where its pull requests live are read from it afterwards, since a listed folder can be on a
/// drive that takes its time.</summary>
public sealed partial class RecentRow(string path) : ObservableObject
{
	public string Path { get; } = path;

	public string Name => System.IO.Path.GetFileName(Path) is { Length: > 0 } name ? name : Path;

	public string? Folder => System.IO.Path.GetDirectoryName(Path);

	public bool IsOpen => RecentRepos.IsOpen(Path);

	[ObservableProperty]
	IImage? kindIcon;

	[ObservableProperty]
	string kind = "";

	[ObservableProperty]
	IImage? hostIcon;

	[ObservableProperty]
	string? hostName;

	public async Task LoadAsync()
	{
		bool worktree = await Task.Run(IsLinkedWorktree);
		Kind = worktree ? "Worktree of another repository" : "Repository";
		KindIcon = worktree ? Images.FolderOpened : Images.Repository;
		HostName = await PullRequestHosts.NameForAsync(Path);
		HostIcon = Images.ForHost(HostName);
	}

	/// <summary>A linked worktree has a file where a clone has its .git directory, naming its
	/// entry under the clone's worktrees. A submodule has such a file too, but one that leads
	/// to modules.</summary>
	bool IsLinkedWorktree()
	{
		string dotGit = System.IO.Path.Combine(Path, ".git");
		try
		{
			return File.Exists(dotGit) && File.ReadAllText(dotGit).Replace('\\', '/').Contains("/worktrees/");
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}
}
