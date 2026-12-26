using System.Runtime.InteropServices;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

using Stampeded.Core.Bitbucket;
using Stampeded.Core.AzureDevOps;
using Stampeded.Core.GitHub;
using Stampeded.Core.Infra;

using Stampeded.Core.PullRequests;

namespace Stampeded;

public class App : Application
{
	/// <summary>The one review workspace of this app instance; set by MainViewModel.</summary>
	public static ReviewWorkspace? Workspace { get; set; }

	/// <summary>The open review's token, for a view that asks on its behalf.</summary>
	public static CancellationToken SessionToken => Workspace?.SessionToken ?? CancellationToken.None;

	public override void Initialize()
	{
		AvaloniaXamlLoader.Load(this);
	}

	/// <summary>Switches the app to another repository: the current workspace is shut
	/// down and the whole layout is rebuilt over the new path. A path that cannot be opened
	/// leaves what is open as it is, and the status line says why.</summary>
	public static async Task OpenRepositoryAsync(string path, int? prNumber = null)
	{
		if (await TryOpenRepositoryAsync(path, prNumber) is { } problem)
			Workspace?.PostStatus(problem);
	}

	/// <summary>Opens the repository <paramref name="path"/> is in. The answer is why it was
	/// not opened, and null when it was: who is told depends on whether a start page exists
	/// yet to say it on, which only the caller knows.</summary>
	static async Task<string?> TryOpenRepositoryAsync(string path, int? prNumber = null)
	{
		if (Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop
			|| desktop.MainWindow is not MainWindow window)
			return "There is no window to open a repository in.";
		// Asked before git is: a command started in a folder that is not there fails the way
		// a missing git does, and would be reported as one.
		if (!Directory.Exists(path))
			return $"Folder not found: {path}";
		if (!IsRepository(path))
		{
			// A folder inside a checkout opens that checkout, which is what every git command
			// run there acts on. For a folder in no repository at all, git's own sentence is
			// the reason - it tells a plain folder from a checkout it refuses to trust.
			try
			{
				path = Path.GetFullPath(
					(await ExternalTool.RunAsync("git", ["rev-parse", "--show-toplevel"], path)).Trim());
			}
			catch (ToolFailedException ex)
			{
				return $"Cannot open {path}: {ExternalTool.Explain(ex)}";
			}
		}
		CliLog.Write("action", $"open repository {path}");
		var host = await ResolveHostAsync(window, path);
		if (host is null)
			return $"Opening {path} cancelled: no pull-request provider chosen.";
		if (Workspace is { } current)
		{
			if (window.DataContext is MainViewModel vm)
			{
				vm.ShutdownTitle = "Switching Repository";
				vm.ShutdownText = "Stopping the current review...";
				vm.IsShuttingDown = true;
			}
			try
			{
				await current.ShutdownAsync(cleanupWorktrees: false);
			}
			catch (Exception ex)
			{
				CliLog.WriteException("app", $"repository switch cleanup failed; opening {path} anyway", ex);
			}
		}
		Program.RepoPath = path;
		Program.Host = host;
		window.DataContext = new MainViewModel();
		if (prNumber is { } pr)
			await (Workspace?.OpenPrAsync(pr) ?? Task.CompletedTask);
		return null;
	}

	static async Task<IPullRequestHost?> ResolveHostAsync(Window owner, string path)
	{
		var host = await PullRequestHosts.TryForAsync(path);
		if (host is not null)
			return host;
		bool useGitHub = await new ConfirmWindow("Pull Request Provider",
			"Stampeded could not identify this checkout's pull-request provider from its origin remote. "
			+ "Open it with the GitHub provider?\n\n"
			+ "Azure DevOps and Bitbucket need a recognized remote URL so Stampeded can read the organization, project and repository.",
			"Use GitHub").ShowDialog<bool>(owner);
		if (!useGitHub)
		{
			CliLog.Write("host", "provider question declined");
			return null;
		}
		CliLog.Write("host", "provider chosen as GitHub");
		return PullRequestHosts.GitHub(path);
	}

	static bool IsRepository(string path)
		=> Directory.Exists(Path.Combine(path, ".git")) || File.Exists(Path.Combine(path, ".git"));

	/// <summary>
	/// Asks which folder the clone should be made in, offering ~/Projects as a starting point
	/// when it exists. Null when the question is declined - the answer decides where a
	/// repository lands on disk, and there is no sensible default to assume on someone's
	/// behalf.
	/// </summary>
	/// <summary>
	/// An answer for the next folder question, instead of asking it. The picker is the
	/// desktop portal's own dialog and nothing inside this process can drive it, so the two
	/// paths that lead out of it - a folder, or a decline - would otherwise never be walked
	/// by a check. Set by the screenshot harness and consumed by the next question.
	/// </summary>
	internal static (string? Folder, bool Answered) NextFolderAnswer;

	static async Task<string?> AskWhereToCloneAsync(Window window, string name)
	{
		if (NextFolderAnswer.Answered)
		{
			var answer = NextFolderAnswer.Folder;
			NextFolderAnswer = default;
			CliLog.Write("action", $"clone folder answered as {answer ?? "(declined)"}");
			return answer;
		}
		string projects = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Projects");
		var options = new Avalonia.Platform.Storage.FolderPickerOpenOptions {
			Title = $"Clone {name} into which folder?",
			AllowMultiple = false,
		};
		if (Directory.Exists(projects))
			options.SuggestedStartLocation = await window.StorageProvider.TryGetFolderFromPathAsync(new Uri(projects));
		var picks = await window.StorageProvider.OpenFolderPickerAsync(options);
		return picks.Count == 1 ? picks[0].Path.LocalPath : null;
	}

	/// <summary>Opens a repository or pull-request URL of any host: an already-cloned
	/// repository (any remote matched against the current and recent repos) is reused;
	/// otherwise the folder to clone into is asked for, and a blobless partial clone is made
	/// there.</summary>
	public static async Task OpenFromUrlAsync(string input)
	{
		CliLog.Write("action", $"open from URL {input}");
		int? prNumber;
		// Host-specific URLs first: GitHub's grammar also accepts a bare "owner/repo", so it has
		// to be the fallback after hosts whose URL shape names the server too.
		string name, folder;
		Func<string, bool> remoteMatches;
		// The command that makes the clone, given the target directory - which is only known
		// once the reader has said where it goes, and which each of the two spells in its own
		// place on the line.
		Func<string, (string Tool, string[] Args)> clone;
		if (AzureDevOpsUrl.TryParse(input, out string org, out string project, out string adoRepo, out prNumber))
		{
			name = $"{org}/{project}/{adoRepo}";
			folder = adoRepo;
			remoteMatches = remotes => AzureDevOpsUrl.AnyRemoteMatches(remotes, org, project, adoRepo);
			// az has no clone verb, and git's credential helper answers for the login.
			clone = target => ("git", ["clone", "--filter=blob:none",
				$"https://dev.azure.com/{Uri.EscapeDataString(org)}/{Uri.EscapeDataString(project)}"
					+ $"/_git/{Uri.EscapeDataString(adoRepo)}", target]);
		}
		else if (BitbucketUrl.TryParse(input, out string bitbucketBase, out string bitbucketProject,
			out string bitbucketRepo, out prNumber))
		{
			name = $"{bitbucketProject}/{bitbucketRepo}";
			folder = bitbucketRepo;
			remoteMatches = remotes => BitbucketUrl.AnyRemoteMatches(remotes, bitbucketBase, bitbucketProject, bitbucketRepo);
			clone = target => ("git", ["clone", "--filter=blob:none",
				BitbucketUrl.CloneUrlFor(input, bitbucketBase, bitbucketProject, bitbucketRepo), target]);
		}
		else if (GitHubUrl.TryParse(input, out string owner, out string repo, out prNumber))
		{
			name = $"{owner}/{repo}";
			folder = repo;
			remoteMatches = remotes => GitHubUrl.AnyRemoteMatches(remotes, owner, repo);
			clone = target => ("gh", ["repo", "clone", $"{owner}/{repo}", target, "--", "--filter=blob:none"]);
		}
		else
		{
			CliLog.Write("action", $"not a GitHub, Azure DevOps or Bitbucket repository or PR URL: {input}");
			Workspace?.PostStatus($"Not a GitHub, Azure DevOps or Bitbucket repository or PR URL: {input}");
			return;
		}
		var candidates = new List<string> { Program.RepoPath };
		candidates.AddRange(RecentRepos.Load());
		foreach (var candidate in candidates.Distinct())
		{
			try
			{
				// Every remote, not just origin: a checkout that tracks both a repository and
				// a fork of it is the right checkout for a URL naming either.
				string remotes = await ExternalTool.RunAsync(
					"git", ["-C", candidate, "config", "--get-regexp", @"^remote\..*\.url"], candidate);
				if (remoteMatches(remotes))
				{
					CliLog.Write("action", $"{name} is checked out at {candidate}");
					await OpenRepositoryAsync(candidate, prNumber);
					return;
				}
			}
			catch (ToolFailedException)
			{
				// No origin remote or the path is gone; not a match.
			}
		}
		// Nothing local matches, so it has to be cloned - and where a clone goes is the
		// user's business, not a guess about how their disk is arranged.
		if ((Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow is not { } window)
			return;
		string? parent = await AskWhereToCloneAsync(window, name);
		if (parent is null)
		{
			Workspace?.PostStatus($"Opening {name} cancelled: no folder chosen to clone into.");
			return;
		}
		string target = Path.Combine(parent, folder);
		if (Directory.Exists(target) && !IsRepository(target))
			target = Path.Combine(parent, $"{name.Replace('/', '-')}");
		if (!Directory.Exists(target))
		{
			using var stop = new CancellationTokenSource();
			using var busy = Workspace?.Busy.Begin($"Cloning {name}", stop.Cancel);
			Workspace?.PostStatus($"Cloning {name} into {target}...");
			try
			{
				// Blobless partial clone: fast even for large repos; worktree checkouts
				// fetch missing blobs on demand.
				var (tool, args) = clone(target);
				await ExternalTool.RunAsync(tool, args, parent, stop.Token);
			}
			catch (OperationCanceledException)
			{
				// git removes a clone it is interrupted in, and a killed one cannot. The
				// directory did not exist before this, so what is in it is the half-clone.
				if (Directory.Exists(target))
					await Core.Infra.DirectoryTree.DeleteAsync(target);
				Workspace?.PostStatus($"Stopped cloning {name}; {target} was removed again.");
				return;
			}
			catch (ToolFailedException ex)
			{
				CliLog.WriteException("action", $"clone of {name} failed", ex);
				Workspace?.PostStatus($"Clone failed: {ExternalTool.Explain(ex)}");
				return;
			}
		}
		await OpenRepositoryAsync(target, prNumber);
	}

	static Task OpenAutoPrAsync(int pr)
	{
		if (Workspace?.StartPage is { } start)
			start.OpenPrNumber(pr);
		else
			Workspace?.OpenPrAsync(pr).HandleExceptions();
		return Task.CompletedTask;
	}

	/// <summary>
	/// Held for the process's lifetime so the registrations stay alive. A language server is
	/// a child process that outlives an unclean exit: it is told to leave when the window
	/// closes, and this is the other way out - a terminal that sends SIGINT, a session
	/// manager that sends SIGTERM.
	/// </summary>
	static readonly List<IDisposable> signalHandlers = [];

	public override void OnFrameworkInitializationCompleted()
	{
		// Before any window exists, so nothing is built in one theme and repainted in another.
		Themes.ThemeManager.Current.Load();
		CopyMenu.Register();
		if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
		{
			var window = new MainWindow();
			desktop.MainWindow = window;
			desktop.ShutdownRequested += (_, _) => {
				Workspace?.Shutdown();
				Workspace = null;
				Core.Lsp.LspConnection.WaitForGoodbyes();
			};
			foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGHUP })
			{
				signalHandlers.Add(PosixSignalRegistration.Create(signal, context => {
					// Not cancelled: the process is still going to end, and holding it open
					// to finish tidying is how a kill becomes a kill -9.
					Workspace?.Shutdown();
					CliLog.Write("app", $"{context.Signal}: stopped the review's servers");
				}));
			}
			OpenStartupRepositoryAsync(window).HandleExceptions();
		}
		base.OnFrameworkInitializationCompleted();
	}

	static async Task OpenStartupRepositoryAsync(MainWindow window)
	{
		if (await TryOpenRepositoryAsync(Program.RepoPath) is { } problem)
		{
			if (Program.StartupRevision is { Length: > 0 } revision)
				problem = $"No repository to read revision {revision} from. {problem}";
			CliLog.Write("app", $"starting without a repository: {problem}");
			// The start page all the same. It lists the recent repositories and has both ways
			// of opening another, where a window with nothing in it leaves the reader guessing
			// - and on Windows guessing is all there is, because an app started from the shell
			// has no terminal for the log to be read in. The folder under the page has to
			// exist, since whatever is asked of git from there is run in it.
			if (!Directory.Exists(Program.RepoPath))
				Program.RepoPath = Environment.CurrentDirectory;
			Program.Host = PullRequestHosts.GitHub(Program.RepoPath);
			window.DataContext = new MainViewModel(noRepository: problem);
			return;
		}
		if (Workspace is null)
			return;
		if (Program.AutoOpenPr is { } pr)
		{
			// --pr N means "open guided": land the wizard on Triage like Open Guided does.
			await OpenAutoPrAsync(pr);
		}
		else if (Program.StartupRevision is { Length: > 0 } revision)
		{
			await OpenStartupRevisionAsync(revision);
		}
	}

	static async Task OpenStartupRevisionAsync(string revision)
	{
		if (Workspace is not { } workspace)
			return;
		try
		{
			var (baseRef, headRef) = await StartupRangeAsync(workspace, revision);
			CliLog.Write("action", $"startup revision {revision}: opening {baseRef}..{headRef}");
			await workspace.OpenLocalRangeAsync(baseRef, headRef);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			string reason = ex is ToolFailedException failure ? ExternalTool.Explain(failure) : ex.Message;
			CliLog.Write("error", $"startup revision {revision} failed: {reason}");
			string message = $"Could not open startup revision {revision}: {reason}";
			workspace.PostStatus(message);
			workspace.StartPage?.ShowFailure(Documents.StartDocumentViewModel.OpenFailedTitle, message);
		}
	}

	static async Task<(string Base, string Head)> StartupRangeAsync(ReviewWorkspace workspace, string revision)
	{
		string text = revision.Trim();
		int range = text.IndexOf("..", StringComparison.Ordinal);
		if (range >= 0)
		{
			string dots = text[(range + 2)..].StartsWith(".", StringComparison.Ordinal) ? "..." : "..";
			string baseRef = text[..range];
			string headRef = text[(range + dots.Length)..];
			if (baseRef.Length == 0 || headRef.Length == 0)
				throw new RefusedException($"A startup range needs both sides: {revision}");
			return (baseRef, headRef);
		}

		return (await workspace.GetDefaultBaseAsync(), text);
	}
}
