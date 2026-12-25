namespace Stampeded.Core.Infra;

/// <summary>
/// Deleting a directory that may hold links leading out of it.
///
/// A worktree is such a directory. A build leaves links in it - Bazel's bazel-bin and bazel-out
/// are junctions into an output base shared by every checkout, and its install base is reached
/// the same way - and this tool links the source clone's submodules into it itself. Whoever
/// deletes the worktree by walking it has to stop at each of those, or what is deleted is the
/// thing linked to: another checkout's build, a toolchain, the submodule in the user's clone.
///
/// Whether a recursive delete stops there depends on who does it and on the kind of link. A
/// junction is a directory to anything that asks only whether an entry is a directory, which
/// is how a git built without Git for Windows' own patches sees one. So nothing is left to
/// find: the links are taken out first, each as the link it is, and only then is the tree
/// deleted - by this process, not by git.
/// </summary>
public static class DirectoryTree
{
	/// <summary>Deletes the directory and what is in it, and nothing that is only reachable
	/// from it. A path that is itself a link loses the link and keeps its target.</summary>
	public static void Delete(string path)
	{
		var root = new DirectoryInfo(path);
		if (IsLink(root))
		{
			RemoveLink(root);
			return;
		}
		RemoveLinks(path);
		Directory.Delete(path, recursive: true);
	}

	/// <summary>The same, on the thread pool: a built worktree is tens of thousands of files,
	/// and the caller is usually the UI thread. There is no token to stop it with, on purpose.
	/// A tree deleted halfway is not a smaller tree but a broken checkout that still looks
	/// like one, so whoever deletes several asks between them whether to go on.</summary>
	public static Task DeleteAsync(string path) => Task.Run(() => Delete(path));

	/// <summary>Removes every link in the tree - symbolic link, junction, mount point - without
	/// entering any of them, and returns how many there were. What is left holds only its own
	/// files.</summary>
	public static int RemoveLinks(string path)
	{
		int removed = 0;
		var pending = new Stack<string>();
		pending.Push(path);
		while (pending.TryPop(out string? directory))
		{
			foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
			{
				if (IsLink(entry))
				{
					RemoveLink(entry);
					removed++;
				}
				else if (entry is DirectoryInfo && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
				{
					pending.Push(entry.FullName);
				}
				else if (OperatingSystem.IsWindows() && entry.Attributes.HasFlag(FileAttributes.ReadOnly))
				{
					// Windows refuses to delete a read-only file, and a checkout has them
					// whenever the repository or a tool made some. They are this tree's own.
					entry.Attributes &= ~FileAttributes.ReadOnly;
				}
			}
		}
		return removed;
	}

	/// <summary>
	/// A symbolic link or a junction, to a file or a directory, whether or not its target
	/// exists. A reparse point of another kind - a cloud placeholder, say - is not a link: its
	/// contents are its own. It is not entered by <see cref="RemoveLinks"/> either, so the only
	/// thing that ever walks into one is the runtime's own delete, which does not follow links.
	/// </summary>
	static bool IsLink(FileSystemInfo entry)
	{
		if (!entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
			return false;
		try
		{
			return entry.LinkTarget is not null;
		}
		catch (IOException)
		{
			// A link that cannot be read is still not something to walk into.
			return true;
		}
	}

	/// <summary>Windows removes a link to a directory the way it removes a directory, and that
	/// takes the link and leaves the target; everywhere else every link is a file to unlink.</summary>
	static void RemoveLink(FileSystemInfo entry)
	{
		if (OperatingSystem.IsWindows() && entry.Attributes.HasFlag(FileAttributes.Directory))
			Directory.Delete(entry.FullName, recursive: false);
		else
			File.Delete(entry.FullName);
	}
}
