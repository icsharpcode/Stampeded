using Stampeded.Core.Infra;

namespace Stampeded.Core.Git;

/// <summary>
/// Detached worktrees for review heads, under the user cache directory so the user's own
/// checkout is never disturbed. One worktree per (repo, sha); reused when it exists.
/// </summary>
public sealed class WorktreeManager(string repoPath)
{
	static string CacheRoot => CachePath.For("worktrees");

	/// <summary>What a revision's worktree is called under the cache: the first nine characters
	/// of whatever resolved it. Abbreviated revisions reach this too - a scope carries whatever
	/// it was given - and slicing one of those blindly throws where the answer is the revision
	/// itself.</summary>
	static string DirectoryName(string sha) => sha.Length > 9 ? sha[..9] : sha;

	/// <summary>Deletes cached worktrees of this repo except those for the given SHAs,
	/// then prunes git's registrations. Returns the number of directories removed.</summary>
	public async Task<int> PruneAsync(IReadOnlyCollection<string> keepShas, CancellationToken ct = default)
	{
		string repoDir = Path.Combine(CacheRoot, Path.GetFileName(repoPath));
		int removed = 0;
		if (Directory.Exists(repoDir))
		{
			var keep = keepShas.Select(DirectoryName).ToHashSet();
			foreach (var dir in Directory.EnumerateDirectories(repoDir))
			{
				if (keep.Contains(Path.GetFileName(dir)))
					continue;
				if (ct.IsCancellationRequested)
					break;
				await DirectoryTree.DeleteAsync(dir);
				removed++;
			}
		}
		// Also when the deleting was cut short: git has to agree with the disk about the
		// directories that did go.
		await ExternalTool.RunAsync("git", ["worktree", "prune"], repoPath, CancellationToken.None);
		ct.ThrowIfCancellationRequested();
		return removed;
	}

	/// <summary>
	/// Keeps the named worktrees and the <paramref name="recent"/> most recently used others,
	/// and deletes the rest. A worktree is a copy of the whole tree plus what building it
	/// leaves behind, and one is made for every revision ever reviewed - left alone they are
	/// the largest thing this tool puts on a disk, and the ones worth keeping are the few a
	/// reader comes back to.
	///
	/// A directory in use by something outside this process - an editor opened on it, a test
	/// run, a launched application - keeps working after its deletion on the platforms that
	/// allow it, and is recreated the next time it is asked for.
	/// </summary>
	public async Task<int> PruneToRecentAsync(
		IReadOnlyCollection<string> keepShas, int recent, CancellationToken ct = default)
	{
		string repoDir = Path.Combine(CacheRoot, Path.GetFileName(repoPath));
		if (!Directory.Exists(repoDir))
		{
			await ExternalTool.RunAsync("git", ["worktree", "prune"], repoPath, ct);
			return 0;
		}
		var pinned = keepShas.Select(DirectoryName).ToHashSet();
		var survivors = Directory.EnumerateDirectories(repoDir)
			.Where(d => !pinned.Contains(Path.GetFileName(d)))
			.OrderByDescending(Directory.GetLastWriteTimeUtc)
			.Take(recent)
			.Select(Path.GetFileName)
			.OfType<string>();
		return await PruneAsync([.. pinned, .. survivors], ct);
	}

	/// <summary>Deletes the cached worktrees for the named revisions, then prunes git's
	/// registrations. Returns the number of directories removed.</summary>
	public async Task<int> RemoveAsync(IReadOnlyCollection<string> shas, CancellationToken ct = default)
	{
		string repoDir = Path.Combine(CacheRoot, Path.GetFileName(repoPath));
		if (!Directory.Exists(repoDir))
			return 0;
		var names = shas.Select(s => s.Length > 9 ? s[..9] : s).ToHashSet(StringComparer.Ordinal);
		int removed = 0;
		foreach (var dir in Directory.EnumerateDirectories(repoDir))
		{
			if (!names.Contains(Path.GetFileName(dir)))
				continue;
			if (ct.IsCancellationRequested)
				break;
			await DirectoryTree.DeleteAsync(dir);
			removed++;
		}
		await ExternalTool.RunAsync("git", ["worktree", "prune"], repoPath, CancellationToken.None);
		ct.ThrowIfCancellationRequested();
		return removed;
	}

	public async Task<string> GetOrCreateAsync(string sha, CancellationToken ct = default)
	{
		string dir = Path.GetFullPath(Path.Combine(CacheRoot, Path.GetFileName(repoPath), DirectoryName(sha)));
		if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, ".git")))
		{
			// Reuse counts as use: what the cache keeps is what a reader comes back to, not
			// what was built in most recently.
			Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow);
			LinkSubmodulesFromSource(dir);
			return dir;
		}
		Directory.CreateDirectory(Path.GetDirectoryName(dir)!);
		// A stale registration for a deleted directory blocks re-adding; prune first.
		await ExternalTool.RunAsync("git", ["worktree", "prune"], repoPath, ct);
		try
		{
			await ExternalTool.RunAsync("git", ["worktree", "add", "--detach", dir, sha], repoPath, ct);
		}
		catch (OperationCanceledException)
		{
			// A checkout killed halfway already has the .git file that makes it look like a
			// finished one to the test above, and would be handed out as such next time.
			if (Directory.Exists(dir))
				await DirectoryTree.DeleteAsync(dir);
			throw;
		}
		LinkSubmodulesFromSource(dir);
		return dir;
	}

	/// <summary>
	/// `git worktree add` leaves submodules as empty stubs; share the source clone's
	/// checkouts via symlinks so worktree test runs find their fixtures (e.g. ILSpy's
	/// heavyweight ILSpy-tests submodule with its offline nuget cache).
	/// </summary>
	void LinkSubmodulesFromSource(string worktreeDir)
	{
		string gitmodules = Path.Combine(worktreeDir, ".gitmodules");
		if (!File.Exists(gitmodules))
			return;
		foreach (var line in File.ReadAllLines(gitmodules))
		{
			string trimmed = line.Trim();
			if (!trimmed.StartsWith("path", StringComparison.Ordinal))
				continue;
			int eq = trimmed.IndexOf('=');
			if (eq < 0)
				continue;
			string rel = trimmed[(eq + 1)..].Trim();
			string source = Path.Combine(repoPath, rel);
			string target = Path.Combine(worktreeDir, rel);
			bool sourcePopulated = Directory.Exists(source) && Directory.EnumerateFileSystemEntries(source).Any();
			bool targetPopulated = (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
				|| File.Exists(target); // already a symlink or file
			if (!sourcePopulated || targetPopulated)
				continue;
			try
			{
				if (Directory.Exists(target))
					Directory.Delete(target);
				Directory.CreateSymbolicLink(target, source);
				CliLog.Write("worktree", $"linked submodule {rel} from source clone");
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				CliLog.WriteException("worktree", $"could not link submodule {rel}", ex);
			}
		}
	}
}
