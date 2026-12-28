using Stampeded.Core.Infra;

namespace Stampeded.Core.Lsp;

/// <summary>
/// Which server serves which files, and how to start it.
///
/// Nothing is installed on the reader's behalf and nothing is guessed twice: a server named
/// in the environment wins, then one that is already on PATH, and only then npx - which
/// downloads pyright the first time and says so in the log, because a review that quietly
/// fetches a package from the internet is exactly the kind of thing someone has to be able
/// to explain afterwards.
/// </summary>
public static class LanguageServers
{
	/// <summary>The extensions a language server is worth starting for, per language.</summary>
	public static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> ExtensionsByLanguage =
		new Dictionary<string, IReadOnlySet<string>> {
			["python"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".py", ".pyi" },
			["cpp"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
				".c", ".cc", ".cpp", ".cxx", ".h", ".hh", ".hpp", ".hxx",
			},
			["java"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".java" },
		};

	/// <summary>
	/// The Java server to run, or null when there is none to run: Eclipse JDT LS, which its
	/// distributions put on PATH as <c>jdtls</c>. <c>STAMPEDED_JAVA_LSP</c> overrides the
	/// search with a command line of its own. Either is completed per checkout by
	/// <see cref="JavaAt"/>.
	/// </summary>
	public static LspServerSpec? Java()
	{
		if (FromEnvironment("STAMPEDED_JAVA_LSP") is { } configured)
			return configured with { AnnouncesReadiness = true };
		if (OnPath("jdtls") is not { } jdtls)
		{
			CliLog.Write("jdtls", "no Java language server on PATH - Eclipse JDT LS is the one "
				+ "this looks for, under the name jdtls");
			return null;
		}
		CliLog.Write("jdtls", $"server: {jdtls} (on PATH)");
		return new LspServerSpec("jdtls", jdtls, []) { AnnouncesReadiness = true };
	}

	const string JavaRootMarker = "stampeded-root.txt";

	/// <summary>
	/// The Java server for one checkout. JDT LS keeps what it learned about a project in a
	/// directory of its own, locks it, and takes it for the one it was started in last - so
	/// the two sides of a review, which are two processes on two checkouts, each need theirs.
	/// It is given last, where it wins over one the command line already named.
	///
	/// The directory is under this tool's cache and records which checkout it belongs to, so
	/// the ones whose checkout has since been removed are deleted here instead of collecting,
	/// one per commit ever reviewed.
	/// </summary>
	public static LspServerSpec JavaAt(LspServerSpec spec, string root)
		=> JavaAt(spec, root, CachePath.For("java-lsp"));

	/// <summary>The same, with the directory the indexes are kept under named by the caller.</summary>
	public static LspServerSpec JavaAt(LspServerSpec spec, string root, string cache)
	{
		string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
			System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(root))))[..12];
		string data = Path.Combine(cache, $"{Path.GetFileName(Path.TrimEndingDirectorySeparator(root))}-{key}");
		try
		{
			foreach (string other in Directory.Exists(cache) ? Directory.GetDirectories(cache) : [])
			{
				string marker = Path.Combine(other, JavaRootMarker);
				if (other != data && File.Exists(marker) && !Directory.Exists(File.ReadAllText(marker).Trim()))
				{
					DirectoryTree.Delete(other);
					CliLog.Write("jdtls", $"removed the index of a checkout that is gone: {other}");
				}
			}
			Directory.CreateDirectory(data);
			File.WriteAllText(Path.Combine(data, JavaRootMarker), Path.GetFullPath(root));
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			CliLog.WriteException("jdtls", $"could not tidy {cache}", ex);
		}
		CliLog.Write(spec.Name, $"index for {root}: {data}");
		return spec with { Arguments = [.. spec.Arguments, "-data", data] };
	}

	/// <summary>
	/// The C/C++ server to run, or null when there is none to run. <c>STAMPEDED_CPP_LSP</c>
	/// overrides the search with a command line of its own.
	/// </summary>
	public static LspServerSpec? Cpp(string repoPath)
	{
		if (FromEnvironment("STAMPEDED_CPP_LSP") is { } configured)
			return configured;
		if (OnPath("clangd") is not { } clangd)
		{
			CliLog.Write("clangd", "no C/C++ language server on PATH");
			return null;
		}
		var arguments = new List<string> { "--background-index" };
		if (CompileCommandsDir(repoPath) is { } compileCommandsDir)
			arguments.Add("--compile-commands-dir=" + compileCommandsDir);
		CliLog.Write("clangd", $"server: {clangd} {string.Join(' ', arguments)} (on PATH)");
		return new LspServerSpec("clangd", clangd, [.. arguments]);
	}

	public static string? CompileCommandsDir(string repoPath)
	{
		foreach (string candidate in new[] {
			repoPath,
			Path.Combine(repoPath, "build"),
			Path.Combine(repoPath, "out", "build"),
		}.Concat(Directory.Exists(repoPath)
			? Directory.EnumerateDirectories(repoPath, "cmake-build-*", SearchOption.TopDirectoryOnly)
			: []))
		{
			if (File.Exists(Path.Combine(candidate, "compile_commands.json")))
			{
				CliLog.Write("clangd", $"compile commands: {candidate}");
				return candidate;
			}
		}
		CliLog.Write("clangd", "no compile_commands.json found in the source checkout; clangd will use its fallback flags");
		return null;
	}

	/// <summary>
	/// The Python server to run, or null when there is none to run. <c>STAMPEDED_PYTHON_LSP</c>
	/// overrides the search with a command line of its own ("<c>pylsp</c>",
	/// "<c>npx basedpyright-langserver --stdio</c>").
	/// </summary>
	public static LspServerSpec? Python()
	{
		if (FromEnvironment("STAMPEDED_PYTHON_LSP") is { } configured)
			return configured;
		foreach (var (executable, arguments) in new (string, string[])[] {
			("pyright-langserver", ["--stdio"]),
			("basedpyright-langserver", ["--stdio"]),
			("jedi-language-server", []),
			("pylsp", []),
		})
		{
			if (OnPath(executable) is { } found)
			{
				CliLog.Write("pyright", $"server: {found} {string.Join(' ', arguments)} (on PATH)");
				return new LspServerSpec(Path.GetFileNameWithoutExtension(found), found, arguments);
			}
		}
		if (Installed() is { } ours)
		{
			CliLog.Write("basedpyright", $"server: {ours.Executable} (installed by this tool)");
			return ours;
		}
		if (OnPath("npx") is { } npx)
		{
			CliLog.Write("pyright", "no Python language server on PATH; running it through npx "
				+ "(the first review downloads pyright into the npm cache)");
			// The executable is pyright-langserver, which lives in the pyright package -
			// npx cannot infer the one from the other, and asking it to guess installs
			// nothing and fails with a 404.
			var throughNpx = new LspServerSpec("pyright", npx,
				["--yes", "--package", "pyright", "--", "pyright-langserver", "--stdio"]);
			CliLog.Write("pyright", $"server: {npx} {string.Join(' ', throughNpx.Arguments)}");
			return throughNpx;
		}
		CliLog.Write("pyright", "no Python language server found yet; one can be installed "
			+ "into this tool's own cache");
		return null;
	}

	/// <summary>Where a server this tool installed for itself lives: a virtual environment of
	/// its own, so nothing is added to the reader's Python or to their PATH, and deleting the
	/// directory undoes all of it.</summary>
	static string OwnServerRoot => CachePath.For("python-lsp");

	/// <summary>That server, if the install is there and finished.</summary>
	static LspServerSpec? Installed()
	{
		string executable = Path.Combine(OwnServerRoot, OperatingSystem.IsWindows() ? "Scripts" : "bin",
			OperatingSystem.IsWindows() ? "basedpyright-langserver.exe" : "basedpyright-langserver");
		return File.Exists(executable) ? new LspServerSpec("basedpyright", executable, ["--stdio"]) : null;
	}

	/// <summary>
	/// Installs a Python language server, so that reading Python does not first require the
	/// reader to have installed anything themselves.
	///
	/// basedpyright rather than pyright because it is published as a wheel that carries its
	/// own node, so a Python interpreter is the only thing this needs to find - a machine with
	/// Python but no node gets a working server, which is the case npx cannot serve. It is
	/// pyright underneath, so the review reads the same as it does through any of the others.
	///
	/// Everything it does is a command in the log, and it lands in this tool's cache and
	/// nowhere else, because installing software on someone's machine is exactly the kind of
	/// thing they must be able to see afterwards and undo.
	/// </summary>
	public static async Task<LspServerSpec?> InstallPythonAsync(string repoPath, CancellationToken ct)
	{
		if (Installed() is { } already)
			return already;
		if (PythonEnvironment.InterpreterFor(repoPath) is not { } python)
		{
			CliLog.Write("basedpyright", "no Python interpreter to build a server environment with, "
				+ "so none was installed");
			return null;
		}
		try
		{
			CliLog.Write("basedpyright", $"installing a Python language server into {OwnServerRoot} - "
				+ "once per machine, a few hundred MB, and it brings its own node");
			await ExternalTool.RunAsync(python, ["-m", "venv", OwnServerRoot], repoPath, ct);
			string venvPython = Path.Combine(OwnServerRoot, OperatingSystem.IsWindows() ? "Scripts" : "bin",
				OperatingSystem.IsWindows() ? "python.exe" : "python");
			await ExternalTool.RunAsync(venvPython,
				["-m", "pip", "install", "--disable-pip-version-check", "basedpyright"], repoPath, ct);
		}
		catch (ToolFailedException ex)
		{
			CliLog.WriteException("basedpyright", "install failed", ex);
			return null;
		}
		var installed = Installed();
		CliLog.Write("basedpyright", installed is null
			? $"install finished but there is no server in {OwnServerRoot}"
			: $"installed: {installed.Executable}");
		return installed;
	}

	/// <summary>The Roslyn server built beside the application, for reviewing C# out of
	/// process. Null when it was not deployed next to the executable.</summary>
	public static LspServerSpec? Roslyn()
	{
		if (FromEnvironment("STAMPEDED_CSHARP_LSP") is { } configured)
			return configured;
		CliLog.Write("roslyn-lsp", $"looking for the server beside {AppContext.BaseDirectory}");
		string directory = AppContext.BaseDirectory;
		string executable = Path.Combine(directory,
			OperatingSystem.IsWindows() ? "Stampeded.RoslynLsp.exe" : "Stampeded.RoslynLsp");
		if (File.Exists(executable))
			return new LspServerSpec("roslyn-lsp", executable, []);
		// Running from a source build, where each project has its own output directory.
		string sibling = Path.GetFullPath(Path.Combine(directory, "..", "..", "..", "..",
			"Stampeded.RoslynLsp", "bin", Configuration(directory), "net10.0",
			OperatingSystem.IsWindows() ? "Stampeded.RoslynLsp.exe" : "Stampeded.RoslynLsp"));
		return File.Exists(sibling) ? new LspServerSpec("roslyn-lsp", sibling, []) : null;
	}

	static string Configuration(string directory)
		=> directory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}")
			? "Release"
			: "Debug";

	static LspServerSpec? FromEnvironment(string variable)
	{
		string? command = Environment.GetEnvironmentVariable(variable);
		if (string.IsNullOrWhiteSpace(command))
			return null;
		var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		string executable = OnPath(parts[0]) ?? parts[0];
		string name = Path.GetFileNameWithoutExtension(parts[0]);
		CliLog.Write(name, $"server: {executable} {string.Join(' ', parts[1..])} (from {variable})"
			+ (File.Exists(executable) ? "" : " - WHICH DOES NOT EXIST"));
		return new LspServerSpec(name, executable, parts[1..]);
	}

	/// <summary>The full path of an executable on PATH, or null. Resolved here rather than
	/// left to the process start so the log can say which one was picked.</summary>
	public static string? OnPath(string executable)
	{
		foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? "")
			.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
		{
			foreach (string candidate in ExecutableNames(Path.Combine(directory, executable),
				OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable("PATHEXT")))
			{
				if (File.Exists(candidate))
					return candidate;
			}
		}
		return null;
	}

	/// <summary>
	/// What a bare command name can actually be started as. Everywhere but Windows that is the
	/// name itself; on Windows it is the name plus one of PATHEXT's extensions, and only those.
	///
	/// npm installs a command twice into the same directory - a POSIX shell script under the
	/// bare name, and the <c>.cmd</c> that Windows runs - so a search that stops at the first
	/// existing file finds <c>npx</c>, hands it to CreateProcess and gets "The specified
	/// executable is not a valid application for this OS platform".
	///
	/// The platform and the extension list are arguments rather than read here, so the machine
	/// this matters on does not have to be the machine that runs the test.
	/// </summary>
	public static IEnumerable<string> ExecutableNames(string path, bool windows, string? pathExt)
	{
		if (!windows || Path.GetExtension(path).Length > 0)
		{
			yield return path;
			yield break;
		}
		foreach (string extension in (pathExt ?? ".COM;.EXE;.BAT;.CMD")
			.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
			yield return path + extension;
	}
}
