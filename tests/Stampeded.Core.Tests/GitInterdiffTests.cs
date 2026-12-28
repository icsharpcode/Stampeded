using NUnit.Framework;

using Stampeded.Core.Git;
using Stampeded.Core.Infra;

namespace Stampeded.Core.Tests;

/// <summary>
/// The diff a reader wants after a force-push: what the author changed, and not the commits
/// the rebase brought in with the new base. Real repositories, because the interesting
/// behaviour is git's - a merge whose base is one revision and whose sides are another.
/// </summary>
public class GitInterdiffTests
{
	string repo = "";
	readonly List<string> temporaryDirectories = [];

	[SetUp]
	public async Task CreateRepository()
	{
		repo = NewDirectory();
		await Git(repo, "init", "--quiet", "--initial-branch=main");
		await Git(repo, "config", "user.name", "Test");
		await Git(repo, "config", "user.email", "test@example.com");
		await Commit("base.txt", "base\n");
	}

	[TearDown]
	public void RemoveTemporaryDirectories()
	{
		foreach (var dir in temporaryDirectories)
		{
			TempDirectory.Delete(dir);
		}
		temporaryDirectories.Clear();
	}

	/// <summary>
	/// The reviewed pass, then a rebase onto an upstream commit plus an edit of the author's
	/// own - the shape of every force-push worth reading.
	/// </summary>
	async Task<(string OldBase, string OldHead, string NewBase, string NewHead)> RebasedWithUpstreamWork()
	{
		string oldBase = await RevParse("HEAD");
		await Git(repo, "checkout", "--quiet", "-b", "topic");
		await Commit("feature.cs", "class Feature { int One() => 1; }\n");
		string oldHead = await RevParse("HEAD");

		await Git(repo, "checkout", "--quiet", "main");
		await Commit("upstream.cs", "class Upstream { }\n");
		string newBase = await RevParse("HEAD");

		await Git(repo, "checkout", "--quiet", "topic");
		await Git(repo, "rebase", "--quiet", "main");
		await File.WriteAllTextAsync(Path.Combine(repo, "feature.cs"), "class Feature { int Two() => 2; }\n");
		await Git(repo, "commit", "--quiet", "--all", "--amend", "-m", "add feature.cs");
		return (oldBase, oldHead, newBase, await RevParse("HEAD"));
	}

	[Test]
	public async Task TheReplayHidesTheCommitsARebaseBroughtIn()
	{
		var (oldBase, oldHead, newBase, newHead) = await RebasedWithUpstreamWork();
		var git = new GitService(repo);

		string? tree = (await git.ReplayTreeAsync(newBase, oldHead, oldBase)).Tree;

		Assert.That(tree, Is.Not.Null, "the work replays onto the new base without conflicts");
		var files = await git.DiffAsync(tree!, newHead);
		Assert.That(files.Select(f => f.Path), Is.EquivalentTo(new[] { "feature.cs" }));
	}

	[Test]
	public async Task ThePlainInterdiffShowsWhatTheReplayHides()
	{
		// The control for the test above: without the replay, the rebase's upstream commit is
		// in the diff, which is the whole reason merge-tree is used.
		var (_, oldHead, _, newHead) = await RebasedWithUpstreamWork();
		var git = new GitService(repo);

		var files = await git.DiffAsync(oldHead, newHead);

		Assert.That(files.Select(f => f.Path), Does.Contain("upstream.cs"));
	}

	[Test]
	public async Task AnAmendWithoutARebaseReplaysToThePlainInterdiff()
	{
		string baseSha = await RevParse("HEAD");
		await Git(repo, "checkout", "--quiet", "-b", "topic");
		await Commit("feature.cs", "one\n");
		string oldHead = await RevParse("HEAD");
		await File.WriteAllTextAsync(Path.Combine(repo, "feature.cs"), "two\n");
		await Git(repo, "commit", "--quiet", "--all", "--amend", "-m", "add feature.cs");
		string newHead = await RevParse("HEAD");
		var git = new GitService(repo);

		string? tree = (await git.ReplayTreeAsync(baseSha, oldHead, baseSha)).Tree;
		var replayed = await git.DiffAsync(tree!, newHead);
		var plain = await git.DiffAsync(oldHead, newHead);

		Assert.That(replayed.Select(f => f.Path), Is.EquivalentTo(plain.Select(f => f.Path)));
	}

	[Test]
	public async Task ConflictingHunksFavorTheNewBaseButKeepOtherOldWork()
	{
		await File.WriteAllTextAsync(Path.Combine(repo, "base.txt"),
			"one\nsame\ncontext-a\ncontext-b\ncontext-c\ntail\nend\n");
		await Git(repo, "commit", "--quiet", "--all", "--amend", "-m", "prepare merge base");
		string oldBase = await RevParse("HEAD");
		await Git(repo, "checkout", "--quiet", "-b", "topic");
		await File.WriteAllTextAsync(Path.Combine(repo, "base.txt"),
			"one\nold pass\ncontext-a\ncontext-b\ncontext-c\nauthor tail\nend\n");
		await Git(repo, "commit", "--quiet", "--all", "-m", "topic edit");
		string oldHead = await RevParse("HEAD");

		await Git(repo, "checkout", "--quiet", "main");
		await File.WriteAllTextAsync(Path.Combine(repo, "base.txt"),
			"one\nnew base\ncontext-a\ncontext-b\ncontext-c\ntail\nend\n");
		await Git(repo, "commit", "--quiet", "--all", "-m", "upstream edit");
		string newBase = await RevParse("HEAD");
		var git = new GitService(repo);

		var replay = await git.ReplayTreeAsync(newBase, oldHead, oldBase);

		Assert.That(replay.Tree, Is.Not.Null);
		Assert.That(replay.ResolvedConflictsUsingOnto, Is.True);
		Assert.That(replay.ConflictedPaths, Does.Contain("base.txt"));
		string content = await Git(repo, "show", $"{replay.Tree}:base.txt");
		Assert.That(content, Is.EqualTo(
			"one\nnew base\ncontext-a\ncontext-b\ncontext-c\nauthor tail\nend\n"));
	}

	[Test]
	public async Task ModifyDeleteConflictKeepsTheNewBaseDeletion()
	{
		string oldBase = await RevParse("HEAD");
		await Git(repo, "checkout", "--quiet", "-b", "topic");
		await File.WriteAllTextAsync(Path.Combine(repo, "base.txt"), "old pass\n");
		await Git(repo, "commit", "--quiet", "--all", "-m", "modify file");
		string oldHead = await RevParse("HEAD");

		await Git(repo, "checkout", "--quiet", "main");
		await Git(repo, "rm", "--quiet", "base.txt");
		await Git(repo, "commit", "--quiet", "-m", "delete file upstream");
		string newBase = await RevParse("HEAD");
		var git = new GitService(repo);

		var replay = await git.ReplayTreeAsync(newBase, oldHead, oldBase);

		Assert.That(replay.Tree, Is.Not.Null);
		Assert.That(replay.ResolvedConflictsUsingOnto, Is.True);
		Assert.That(replay.ConflictedPaths, Does.Contain("base.txt"));
		Assert.That(await git.DiffAsync(newBase, replay.Tree!), Is.Empty);
	}

	[Test]
	public async Task AncestryTellsAddedCommitsFromRewrittenOnes()
	{
		await Git(repo, "checkout", "--quiet", "-b", "topic");
		await Commit("feature.cs", "one\n");
		string first = await RevParse("HEAD");
		await Commit("second.cs", "two\n");
		string added = await RevParse("HEAD");
		var git = new GitService(repo);

		Assert.That(await git.IsAncestorAsync(first, added), Is.True, "commits added on top");

		await Git(repo, "commit", "--quiet", "--amend", "-m", "rewritten");
		string rewritten = await RevParse("HEAD");

		Assert.That(await git.IsAncestorAsync(first, rewritten), Is.True, "the first commit is still there");
		Assert.That(await git.IsAncestorAsync(added, rewritten), Is.False, "the amended one is not");
	}

	[Test]
	public async Task APinnedHeadSurvivesAForcedRefUpdateAndCollection()
	{
		// What a force-push does to the head a reader compared against: the ref that named it
		// is moved, and nothing else in the repository mentions it.
		await Git(repo, "checkout", "--quiet", "-b", "topic");
		await Commit("feature.cs", "one\n");
		string reviewed = await RevParse("HEAD");
		await Git(repo, "update-ref", "refs/stampeded/pr/1", reviewed);
		var git = new GitService(repo);
		await git.KeepCommitsAsync([reviewed]);

		await File.WriteAllTextAsync(Path.Combine(repo, "feature.cs"), "two\n");
		await Git(repo, "commit", "--quiet", "--all", "--amend", "-m", "rewritten");
		await Git(repo, "update-ref", "refs/stampeded/pr/1", await RevParse("HEAD"));
		await Git(repo, "reflog", "expire", "--expire=now", "--expire-unreachable=now", "--all");
		await Git(repo, "gc", "--quiet", "--prune=now");

		Assert.That(await git.HasCommitAsync(reviewed), Is.True);
	}

	[Test]
	public async Task EveryPassHeadSurvivesThreeForcePushesAndCollection()
	{
		// One review, read at each of three heads the author then pushed over. A ref named
		// for a role - "the previous head" - would have been moved twice by now.
		await Git(repo, "checkout", "--quiet", "-b", "topic");
		await Commit("feature.cs", "zero\n");
		var git = new GitService(repo);
		var read = new List<string>();
		foreach (string content in new[] { "one\n", "two\n", "three\n" })
		{
			await File.WriteAllTextAsync(Path.Combine(repo, "feature.cs"), content);
			await Git(repo, "commit", "--quiet", "--all", "--amend", "-m", "pushed again");
			read.Add(await RevParse("HEAD"));
			await git.KeepCommitsAsync(read);
		}
		await File.WriteAllTextAsync(Path.Combine(repo, "feature.cs"), "four\n");
		await Git(repo, "commit", "--quiet", "--all", "--amend", "-m", "pushed again");
		await Git(repo, "reflog", "expire", "--expire=now", "--expire-unreachable=now", "--all");
		await Git(repo, "gc", "--quiet", "--prune=now");

		foreach (string head in read)
			Assert.That(await git.HasCommitAsync(head), Is.True, head);
	}

	[Test]
	public async Task AMissingHeadIsFetchedBackFromTheRemoteBySha()
	{
		// The remote still has the head the author pushed over, as a host does for a long
		// while; this clone never had it, or collected it.
		string clone = NewDirectory();
		await Git(clone, "clone", "--quiet", repo, ".");
		await Git(repo, "checkout", "--quiet", "-b", "topic");
		await Commit("feature.cs", "one\n");
		string pushedOver = await RevParse("HEAD");
		await File.WriteAllTextAsync(Path.Combine(repo, "feature.cs"), "two\n");
		await Git(repo, "commit", "--quiet", "--all", "--amend", "-m", "rewritten");

		var git = new GitService(clone);
		Assert.That(await git.HasCommitAsync(pushedOver), Is.False);

		Assert.That(await git.RestoreCommitAsync(pushedOver), Is.Null);

		Assert.That(await git.HasCommitAsync(pushedOver), Is.True);
		// Kept, too: fetched into nothing it would be collected again before it was read.
		await Git(clone, "gc", "--quiet", "--prune=now");
		Assert.That(await git.HasCommitAsync(pushedOver), Is.True);
	}

	[Test]
	public async Task ACommitGoneFromTheRemoteIsReportedWithGitsReason()
	{
		string clone = NewDirectory();
		await Git(clone, "clone", "--quiet", repo, ".");
		var git = new GitService(clone);

		string? reason = await git.RestoreCommitAsync("0123456789abcdef0123456789abcdef01234567");

		Assert.That(reason, Is.Not.Null.And.Not.Empty, "nobody has it, and that is said rather than thrown");
	}

	string NewDirectory()
	{
		string dir = Path.Combine(Path.GetTempPath(), "stampeded-test-" + Guid.NewGuid().ToString("N")[..8]);
		Directory.CreateDirectory(dir);
		temporaryDirectories.Add(dir);
		return dir;
	}

	async Task Commit(string fileName, string content)
	{
		await File.WriteAllTextAsync(Path.Combine(repo, fileName), content);
		await Git(repo, "add", fileName);
		await Git(repo, "commit", "--quiet", "-m", "add " + fileName);
	}

	Task<string> Git(string dir, params string[] args) => ExternalTool.RunAsync("git", args, dir);

	async Task<string> RevParse(string reference) => (await Git(repo, "rev-parse", reference)).Trim();
}
