using System.Collections.ObjectModel;
using System.Text;

using Avalonia.Threading;

using CliWrap;

using CommunityToolkit.Mvvm.ComponentModel;

using Dock.Model.Mvvm.Controls;

using Stampeded.Core.Infra;
using Stampeded.Core.Roslyn;

namespace Stampeded.Panes;

public sealed partial class RunState : ObservableObject
{
	[ObservableProperty]
	string? selectedProject;

	[ObservableProperty]
	string arguments = "";

	[ObservableProperty]
	string output = "";

	[ObservableProperty]
	string status = "Open a review, pick a startup project, then Run it from the head worktree.";

	[ObservableProperty]
	bool running;
}

/// <summary>
/// Runs a selected executable project from the head worktree (`dotnet run --project X`),
/// so the PR's own build can be exercised interactively during review.
/// </summary>
public class RunPaneViewModel : Tool
{
	readonly ReviewWorkspace workspace;
	readonly StringBuilder outputBuffer = new();
	readonly DispatcherTimer flushTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
	CancellationTokenSource? runCts;

	public ObservableCollection<string> Projects { get; } = [];
	public RunState State { get; } = new();

	public RunPaneViewModel(ReviewWorkspace workspace)
	{
		this.workspace = workspace;
		workspace.ReviewChanged += () => Dispatcher.UIThread.Post(() => DiscoverProjectsAsync().HandleExceptions());
		workspace.SemanticsChanged += () => Dispatcher.UIThread.Post(() => DiscoverProjectsAsync().HandleExceptions());
		flushTimer.Tick += (_, _) => FlushOutput();
	}

	/// <summary>The worktree <see cref="Projects"/> was read from. A review steps through
	/// scopes and its semantics change state many times over one checkout, and each of those
	/// is not a reason to walk it again - least of all a checkout with no project in it,
	/// which an empty list cannot tell from one that was never looked at.</summary>
	string? discoveredIn;

	async Task DiscoverProjectsAsync()
	{
		if (workspace.WorktreePath is not { } worktree)
		{
			// No review: nothing to run, and the next one starts from an empty list.
			discoveredIn = null;
			Projects.Clear();
			return;
		}
		if (worktree == discoveredIn)
			return;
		discoveredIn = worktree;
		// A walk of the whole checkout and a read of every project file in it: on the thread
		// pool, since the checkout is as large as the repository is.
		var (executables, libraries) = await Task.Run(() => ProjectsIn(worktree));
		if (discoveredIn != worktree)
			return;
		Projects.Clear();
		foreach (var project in executables.Concat(libraries))
			Projects.Add(project);
		if (State.SelectedProject is null || !Projects.Contains(State.SelectedProject))
			State.SelectedProject = executables.FirstOrDefault();
		if (Projects.Count > 0)
			State.Status = $"{executables.Count} executable project(s) found in the worktree.";
	}

	static (List<string> Executables, List<string> Libraries) ProjectsIn(string worktree)
	{
		var executables = new List<string>();
		var libraries = new List<string>();
		if (!Directory.Exists(worktree))
			return (executables, libraries);
		foreach (var csproj in Directory.EnumerateFiles(worktree, "*.csproj", SearchOption.AllDirectories))
		{
			if (csproj.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
				|| csproj.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
				continue;
			string relative = csproj[(worktree.Length + 1)..].Replace('\\', '/');
			string content;
			try
			{
				content = File.ReadAllText(csproj);
			}
			catch (IOException)
			{
				continue;
			}
			if (content.Contains("<OutputType>Exe", StringComparison.OrdinalIgnoreCase)
				|| content.Contains("<OutputType>WinExe", StringComparison.OrdinalIgnoreCase))
				executables.Add(relative);
			else
				libraries.Add(relative);
		}
		executables.Sort(StringComparer.Ordinal);
		libraries.Sort(StringComparer.Ordinal);
		return (executables, libraries);
	}

	public void ClearProjectsForNewReview()
	{
		Projects.Clear();
		discoveredIn = null;
	}

	public void Run()
	{
		if (State.Running)
		{
			runCts?.Cancel();
			return;
		}
		if (workspace.WorktreePath is not { } worktree || State.SelectedProject is not { } project)
		{
			State.Status = "Open a review and select a project first.";
			return;
		}
		var cts = runCts = new CancellationTokenSource();
		State.Running = true;
		State.Output = "";
		outputBuffer.Clear();
		flushTimer.Start();
		RunCoreAsync(worktree, project, cts.Token).HandleExceptions();
	}

	async Task RunCoreAsync(string worktree, string project, CancellationToken ct)
	{
		using var busy = workspace.Busy.Begin($"Running {Path.GetFileNameWithoutExtension(project)}", () => runCts?.Cancel());
		try
		{
			while (workspace.Semantics is { State: SemanticState.Restoring or SemanticState.Loading }
				|| workspace.BaseSemantics is { State: SemanticState.Restoring or SemanticState.Loading })
			{
				State.Status = "Waiting for the semantic workspace load to finish before building...";
				await Task.Delay(1000, ct);
			}
			State.Status = $"Running: dotnet run --project {project}";
			CliLog.Write("dotnet", $"run --project {project} (started)");
			var args = new List<string> { "run", "--project", project };
			if (State.Arguments.Trim().Length > 0)
			{
				args.Add("--");
				args.AddRange(State.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries));
			}
			var command = Cli.Wrap("dotnet")
				.WithArguments(args)
				.WithWorkingDirectory(worktree)
				.WithEnvironmentVariables(env => {
					env.Set("OPENSSL_ENABLE_SHA1_SIGNATURES", "1");
					ExternalTool.StripMsBuildLocatorVariables(env);
				})
				.WithValidation(CommandResultValidation.None)
				.WithStandardOutputPipe(PipeTarget.ToDelegate(AppendOutput))
				.WithStandardErrorPipe(PipeTarget.ToDelegate(AppendOutput));
			// Started on the thread pool for the reason ExternalTool.RunAsync gives.
			var result = await Task.Run(async () => await command.ExecuteAsync(ct));
			CliLog.Write("dotnet", $"run --project {project} -> exit {result.ExitCode}");
			State.Status = $"Exited with code {result.ExitCode}.";
		}
		catch (OperationCanceledException)
		{
			State.Status = "Stopped.";
		}
		finally
		{
			State.Running = false;
			flushTimer.Stop();
			FlushOutput();
		}
	}

	void AppendOutput(string line)
	{
		lock (outputBuffer)
			outputBuffer.AppendLine(line);
	}

	void FlushOutput()
	{
		string chunk;
		lock (outputBuffer)
		{
			if (outputBuffer.Length == 0)
				return;
			chunk = outputBuffer.ToString();
			outputBuffer.Clear();
		}
		State.Output += chunk;
	}
}
