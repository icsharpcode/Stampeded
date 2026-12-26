using Avalonia;

using Stampeded.Core.PullRequests;

namespace Stampeded;

internal static class Program
{
	/// <summary>The repository under review: -C, an explicit path argument, or the CWD;
	/// changed at runtime by "Open Repository".</summary>
	public static string RepoPath { get; set; } = Environment.CurrentDirectory;

	/// <summary>
	/// Which host the repository's pull requests live on. A property of the repository, like
	/// <see cref="RepoPath"/> beside it: decided from origin's URL when the window opens, and
	/// again whenever another repository is opened.
	/// </summary>
	public static IPullRequestHost Host { get; set; } = null!;

	/// <summary>PR to open right after startup (--pr N), for scripted/diagnostic runs.</summary>
	public static int? AutoOpenPr { get; private set; }

	/// <summary>A git revision or range to open from the startup repository.</summary>
	public static string? StartupRevision { get; private set; }

	const string Usage = """
		Usage: {0} [-C <repository>] [--pr <number>] [<repository> | <revision>]

		Opens a repository for review: the one named, or the one in the current directory.

		  <repository>      a directory - the git repository to open
		  <revision>        anything that is not a directory - a commit or branch, reviewed
		                    against the default branch, or a range such as main..HEAD
		  -C <repository>   the repository to open, for use together with a revision
		  --pr <number>     open this pull request once the window is up
		  -h, --help        print this and exit

		Environment switches are listed in docs/architecture.md.
		""";

	[System.Runtime.InteropServices.DllImport("kernel32.dll")]
	static extern bool AttachConsole(int processId);

	[STAThread]
	public static void Main(string[] args)
	{
		// Before anything else: an option nobody handled used to be ignored, so asking for
		// help opened a window on whatever the current directory was and said nothing.
		if (args.Any(a => a is "-h" or "--help" or "-?" or "/?"))
		{
			// A Windows GUI executable starts without a console even from a shell. The
			// parent's (-1) is where the text has to go; redirected output needs no console.
			if (OperatingSystem.IsWindows())
				AttachConsole(-1);
			Console.WriteLine(Usage, Path.GetFileNameWithoutExtension(Environment.ProcessPath) ?? "Stampeded");
			return;
		}
		Console.CancelKeyPress += (_, e) => {
			e.Cancel = true;
			App.Workspace?.Shutdown();
			Environment.Exit(130);
		};
		// Process-wide so every child process inherits it - git, gh, dotnet restore/test
		// AND the MSBuild build hosts MSBuildWorkspace spawns, which no per-invocation
		// environment override reaches. Needed for legacy SHA-1 signatures with the
		// local OpenSSL setup.
		Environment.SetEnvironmentVariable("OPENSSL_ENABLE_SHA1_SIGNATURES", "1");
		// Must run before any Roslyn workspace assembly loads, so MSBuild resolves from
		// the installed SDK.
		Microsoft.Build.Locator.MSBuildLocator.RegisterDefaults();
		int prIndex = Array.IndexOf(args, "--pr");
		if (prIndex >= 0 && prIndex + 1 < args.Length && int.TryParse(args[prIndex + 1], out int pr))
			AutoOpenPr = pr;
		int repoIndex = Array.IndexOf(args, "-C");
		if (repoIndex >= 0 && repoIndex + 1 < args.Length)
			RepoPath = Path.GetFullPath(args[repoIndex + 1]);
		// The value of --pr is not the repository, which is what taking the first argument that
		// does not start with a dash made of "--pr 4013 /path/to/repo": the number became the
		// path, and the window opened on a repository that does not exist.
		int prValueIndex = prIndex >= 0 ? prIndex + 1 : -1;
		int repoValueIndex = repoIndex >= 0 ? repoIndex + 1 : -1;
		var repoArg = args
			.Where((a, i) => !a.StartsWith('-') && i != prValueIndex && i != repoValueIndex)
			.FirstOrDefault();
		if (repoArg is not null)
		{
			string path = Path.GetFullPath(repoArg, RepoPath);
			// A rooted path that is not there is still a path - no revision is spelled like
			// one - and it is reported as a folder that was not found. Read as a revision it
			// became a bad revision of whichever repository the app was started in.
			if (Directory.Exists(path) || Path.IsPathRooted(repoArg))
				RepoPath = path;
			else
				StartupRevision = repoArg;
		}
		BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
	}

	public static AppBuilder BuildAvaloniaApp()
	{
		var builder = AppBuilder.Configure<App>()
			.UsePlatformDetect()
			.With(new X11PlatformOptions { OverlayPopups = true })
			.LogToTrace();
		// Third-party styles (e.g. Markdown.Avalonia's code spans) name Windows
		// fonts outright; an unresolvable family name aborts the layout pass, so
		// map the usual suspects to the fontconfig monospace alias. Only where
		// fontconfig exists: on Windows the named fonts are real and the aliases
		// are the unresolvable ones - with them in place even the default
		// typeface fails to produce a glyph typeface and no window ever shows.
		if (!OperatingSystem.IsWindows())
			builder = builder.With(new Avalonia.Media.FontManagerOptions {
				FontFamilyMappings = new Dictionary<string, Avalonia.Media.FontFamily> {
					["Consolas"] = new("monospace"),
					["Menlo"] = new("monospace"),
					["Monaco"] = new("monospace"),
					["Courier New"] = new("monospace"),
					["Cascadia Code"] = new("monospace"),
					["Segoe UI"] = new("sans-serif"),
				},
			});
		return builder;
	}
}
