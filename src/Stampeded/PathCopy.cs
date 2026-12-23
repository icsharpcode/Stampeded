using Stampeded.Core.Diff;
using Stampeded.Documents;
using Stampeded.Panes;

namespace Stampeded;

public sealed record FilePathCopyTarget(string Name, string RelativePath, string Path);

static class PathCopy
{
	public static FilePathCopyTarget? ForRelative(string relativePath)
	{
		if (App.Workspace is not { } workspace || string.IsNullOrWhiteSpace(relativePath))
			return null;
		string root = workspace.WorktreePath ?? workspace.RepoPath;
		string normalized = relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar);
		return new FilePathCopyTarget(System.IO.Path.GetFileName(relativePath), relativePath,
			System.IO.Path.GetFullPath(System.IO.Path.Combine(root, normalized)));
	}

	public static FilePathCopyTarget? ForAbsolute(string absolutePath)
	{
		if (string.IsNullOrWhiteSpace(absolutePath))
			return null;
		string relative = absolutePath;
		if (App.Workspace?.WorktreePath is { } root)
		{
			relative = System.IO.Path.GetRelativePath(root, absolutePath).Replace('\\', '/');
			if (relative.StartsWith("..", StringComparison.Ordinal) || System.IO.Path.IsPathRooted(relative))
				relative = absolutePath;
		}
		return new FilePathCopyTarget(System.IO.Path.GetFileName(absolutePath), relative, absolutePath);
	}

	public static FilePathCopyTarget? FromDataContext(object? data)
		=> data switch {
			FileNode node => ForRelative(node.RelativePath),
			FileEntry entry => ForFile(entry.File),
			FsNode node => ForAbsolute(node.AbsPath),
			DiffDocumentViewModel document when !document.IsPatch => ForFile(document.File),
			SideBySideDocumentViewModel document => ForFile(document.File),
			_ => null,
		};

	static FilePathCopyTarget? ForFile(FileDiff file) => ForRelative(file.Path);
}
