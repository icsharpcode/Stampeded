namespace Stampeded.Core.Infra;

/// <summary>
/// Which solution of a checkout a dotnet command should be pointed at.
///
/// A repository root with more than one solution file is not unusual - a product solution, an
/// installer, an extension - and dotnet refuses to guess between them ("MSB1011"). Naming one
/// is the whole fix, and the choice belongs in one place: the tests and the generated-sources
/// build were picking separately, which is two rules to keep in step.
///
/// The whole tree is searched, not just the root: a repository that keeps its solution under
/// src/ has one all the same, and dotnet run from the root finds nothing there to build. A
/// solution is named by its path from the root, with forward slashes on every platform, so
/// the name a reader chose means the same file wherever it is read back.
/// </summary>
public static class SolutionTarget
{
	/// <summary>
	/// The file name to pass, or null when the checkout has none and dotnet can work it out
	/// alone. A cross-platform solution filter wins off Windows: a full solution usually holds
	/// projects that cannot build there - net472 add-ins, Windows-only test hosts - and the
	/// filter is the repository's own statement of what does.
	/// </summary>
	/// <param name="chosen">A solution named by the reader, which wins whenever the checkout
	/// still has it. The guess below is only a default: which solution a repository is worth
	/// building is a fact about the repository that nobody can derive from its file names.
	/// </param>
	public static string? ForRoot(string root, string? chosen = null)
	{
		if (!Directory.Exists(root))
			return null;
		if (chosen is { Length: > 0 } && Candidates(root).Contains(chosen, StringComparer.Ordinal))
			return chosen;
		// The guess is made among the solutions nearest the root: one at the top is the
		// repository's own statement of what it is, and a sample or a template three folders
		// down should not win over it for being larger.
		var all = Candidates(root);
		if (all.Count == 0)
			return null;
		int depth = all.Min(Depth);
		var nearest = all.Where(name => Depth(name) == depth).ToList();
		if (!OperatingSystem.IsWindows()
			&& nearest.FirstOrDefault(f => f.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase)
				&& Path.GetFileName(f).Contains("xplat", StringComparison.OrdinalIgnoreCase)) is { } crossPlatform)
		{
			return crossPlatform;
		}
		// The largest is the product's own: an installer or extension solution holds a project
		// or two, where the one worth building holds the repository.
		return Largest(root, nearest, ".sln") ?? Largest(root, nearest, ".slnx");
	}

	/// <summary>Every solution and solution filter of a checkout, wherever in it, for a reader
	/// choosing between them: nearest the root first, then by name.</summary>
	public static IReadOnlyList<string> Candidates(string root)
		=> Directory.Exists(root)
			? [.. Files(root).OrderBy(Depth).ThenBy(name => name, StringComparer.Ordinal)]
			: [];

	/// <summary>Whether a checkout has a solution at all. A filter does not count: it is a
	/// selection from a solution, and one whose solution is gone names nothing to build.</summary>
	public static bool HasSolution(string root)
		=> Candidates(root).Any(name => !name.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase));

	/// <summary>
	/// The solution to load semantics from, which is not always the one to build: Roslyn opens
	/// a solution, not a filter, so a checkout whose builds are filtered still has to compile
	/// through the solution the filter names. A filter says which that is, in its own file.
	/// </summary>
	public static string? ForSemantics(string root, string? chosen = null)
	{
		string? target = ForRoot(root, chosen);
		if (target is null || !target.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase))
			return target;
		// A filter names its solution from where the filter is, which is the root only for a
		// filter that sits there.
		string filter = Path.Combine(root, target);
		if (SolutionOfFilter(filter) is { } named
			&& Path.GetFullPath(Path.Combine(Path.GetDirectoryName(filter)!, named)) is var solution
			&& File.Exists(solution))
		{
			return Path.GetRelativePath(root, solution).Replace('\\', '/');
		}
		// A filter naming a solution nobody can find is no worse than having no filter: fall
		// back to the guess, which never answers with one.
		return ForRoot(root);
	}

	/// <summary>The solution a filter is a filter of, read from its "solution": { "path": ... }.
	/// Answers null for anything that does not parse, which is what an unreadable filter is.
	/// </summary>
	static string? SolutionOfFilter(string filterPath)
	{
		try
		{
			using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(filterPath));
			if (!document.RootElement.TryGetProperty("solution", out var solution)
				|| !solution.TryGetProperty("path", out var path)
				|| path.GetString() is not { Length: > 0 } value)
			{
				return null;
			}
			// Written with Windows separators even on repositories that never see Windows.
			return value.Replace('\\', Path.DirectorySeparatorChar);
		}
		catch (Exception e) when (e is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
		{
			return null;
		}
	}

	static readonly string[] Extensions = [".sln", ".slnx", ".slnf"];

	/// <summary>Folders no solution worth offering lives in: build output, which copies
	/// whatever a project carried along, and package stores.</summary>
	static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase) {
		"bin", "obj", "node_modules", "packages",
	};

	static int Depth(string name) => name.Count(c => c == '/');

	// ponytail: walks the tree on every call, and the menu asks each time it opens. Pruned as
	// it is that takes milliseconds in a repository of ordinary size; a tree large enough to
	// notice wants the answer cached per root, or asked of git's index instead.
	static IEnumerable<string> Files(string root)
	{
		// Hidden folders are .git and its kind, and they are told by the leading dot as well
		// as by the attribute: the attribute is the dot on Unix, but on Windows it is a flag
		// that git sets on .git and nothing sets on .vs or .github, or on a .git that was
		// copied rather than cloned. Links are not followed: a junction into a
		// shared output base or another checkout is not part of this tree, and following one
		// can walk a disk.
		var options = new EnumerationOptions {
			RecurseSubdirectories = true,
			IgnoreInaccessible = true,
			AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
		};
		return new System.IO.Enumeration.FileSystemEnumerable<string>(root,
			(ref System.IO.Enumeration.FileSystemEntry entry)
				=> Path.GetRelativePath(root, entry.ToFullPath()).Replace('\\', '/'),
			options) {
			ShouldIncludePredicate = (ref System.IO.Enumeration.FileSystemEntry entry)
				=> !entry.IsDirectory && Extensions.Contains(Path.GetExtension(entry.FileName).ToString(),
					StringComparer.OrdinalIgnoreCase),
			ShouldRecursePredicate = (ref System.IO.Enumeration.FileSystemEntry entry)
				=> !entry.FileName.StartsWith(".") && !SkippedFolders.Contains(entry.FileName.ToString()),
		};
	}

	static string? Largest(string root, IEnumerable<string> names, string extension)
		=> names.Where(name => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
			.OrderByDescending(name => new FileInfo(Path.Combine(root, name)).Length)
			.FirstOrDefault();
}
