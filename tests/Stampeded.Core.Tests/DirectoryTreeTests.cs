using NUnit.Framework;

using Stampeded.Core.Infra;

namespace Stampeded.Core.Tests;

/// <summary>
/// Deleting a tree deletes the tree. What a link in it leads to belongs to somebody else: a
/// build tool's shared output, a submodule in the user's clone.
/// </summary>
public class DirectoryTreeTests
{
	string root = "";
	string tree = "";
	string outside = "";

	[SetUp]
	public void CreateTree()
	{
		root = Path.Combine(Path.GetTempPath(), "stampeded-tree-" + Guid.NewGuid().ToString("N")[..8]);
		tree = Path.Combine(root, "tree");
		outside = Path.Combine(root, "outside");
		Directory.CreateDirectory(Path.Combine(tree, "src"));
		Directory.CreateDirectory(Path.Combine(outside, "install"));
		File.WriteAllText(Path.Combine(tree, "src", "a.txt"), "the tree's own");
		File.WriteAllText(Path.Combine(outside, "install", "tool.txt"), "somebody else's");
	}

	[TearDown]
	public void RemoveTree() => TempDirectory.Delete(root);

	[TestCase("link", Description = "a link at the top of the tree")]
	[TestCase("src/deep/link", Description = "a link further down")]
	public void LeavesWhatASymbolicLinkLeadsTo(string where)
	{
		string link = Path.Combine(tree, where);
		Directory.CreateDirectory(Path.GetDirectoryName(link)!);
		Directory.CreateSymbolicLink(link, outside);

		DirectoryTree.Delete(tree);

		Assert.Multiple(() => {
			Assert.That(Directory.Exists(tree), Is.False);
			Assert.That(File.ReadAllText(Path.Combine(outside, "install", "tool.txt")), Is.EqualTo("somebody else's"));
		});
	}

	// Bazel's bazel-bin and bazel-out are junctions, and a junction answers "is this a
	// directory" with yes - which is all a walk that follows it ever asked.
	[Test]
	[Platform("Win", Reason = "a junction is an NTFS reparse point")]
	public async Task LeavesWhatAJunctionLeadsTo()
	{
		await ExternalTool.RunAsync("cmd", ["/c", "mklink", "/J", Path.Combine(tree, "bazel-out"), outside], root);

		DirectoryTree.Delete(tree);

		Assert.Multiple(() => {
			Assert.That(Directory.Exists(tree), Is.False);
			Assert.That(File.ReadAllText(Path.Combine(outside, "install", "tool.txt")), Is.EqualTo("somebody else's"));
		});
	}

	[Test]
	public void TakesOutEveryLinkAndNothingElse()
	{
		Directory.CreateSymbolicLink(Path.Combine(tree, "to-directory"), outside);
		File.CreateSymbolicLink(Path.Combine(tree, "src", "to-file"), Path.Combine(outside, "install", "tool.txt"));
		Directory.CreateSymbolicLink(Path.Combine(tree, "to-nothing"), Path.Combine(root, "never-existed"));

		int removed = DirectoryTree.RemoveLinks(tree);

		Assert.Multiple(() => {
			Assert.That(removed, Is.EqualTo(3));
			Assert.That(Directory.EnumerateFileSystemEntries(tree, "*", SearchOption.AllDirectories)
				.Select(p => Path.GetRelativePath(tree, p).Replace('\\', '/')),
				Is.EquivalentTo(new[] { "src", "src/a.txt" }));
			Assert.That(File.Exists(Path.Combine(outside, "install", "tool.txt")), Is.True);
		});
	}

	[Test]
	public void APathThatIsItselfALinkLosesTheLinkOnly()
	{
		string link = Path.Combine(root, "link-to-outside");
		Directory.CreateSymbolicLink(link, outside);

		DirectoryTree.Delete(link);

		Assert.Multiple(() => {
			Assert.That(Directory.Exists(link), Is.False);
			Assert.That(File.Exists(Path.Combine(outside, "install", "tool.txt")), Is.True);
		});
	}

	[Test]
	public void DeletesAReadOnlyFile()
	{
		string file = Path.Combine(tree, "src", "a.txt");
		File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);

		DirectoryTree.Delete(tree);

		Assert.That(Directory.Exists(tree), Is.False);
	}
}
