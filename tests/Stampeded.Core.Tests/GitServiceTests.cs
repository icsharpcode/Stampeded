using NUnit.Framework;

using Stampeded.Core.Git;
using Stampeded.Core.Infra;

namespace Stampeded.Core.Tests;

public class GitServiceTests
{
	[Test]
	public async Task EmptyRevisionIsRefusedBeforeGitIsAsked()
	{
		var git = new GitService(TestContext.CurrentContext.WorkDirectory);

		await Assert.ThrowsAsync<RefusedException>(async () => await git.RevParseAsync(""));
		await Assert.ThrowsAsync<RefusedException>(async () => await git.RevParseAsync("origin/"));
		await Assert.ThrowsAsync<RefusedException>(async () => await git.GetMergeBaseAsync("main", ""));
		await Assert.ThrowsAsync<RefusedException>(async () => await git.GetMergeBaseAsync("origin/", "HEAD"));
		await Assert.ThrowsAsync<RefusedException>(async () => await git.FetchBranchAsync(""));
		await Assert.ThrowsAsync<RefusedException>(async () => await git.FetchPrHeadAsync("", 17));
	}

	[Test]
	public async Task TryRevParseTreatsIncompleteRefsAsMissing()
	{
		var git = new GitService(TestContext.CurrentContext.WorkDirectory);

		Assert.That(await git.TryRevParseAsync("origin/"), Is.Null);
	}
}
