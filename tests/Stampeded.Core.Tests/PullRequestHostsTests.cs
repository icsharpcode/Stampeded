using NUnit.Framework;

using Stampeded.Core.Infra;
using Stampeded.Core.PullRequests;

namespace Stampeded.Core.Tests;

public class PullRequestHostsTests
{
	string? oldForced;
	string? oldBitbucketBase;
	readonly List<string> dirs = [];

	[SetUp]
	public void ClearForcedHost()
	{
		oldForced = Environment.GetEnvironmentVariable("STAMPEDED_PR_HOST");
		Environment.SetEnvironmentVariable("STAMPEDED_PR_HOST", null);
		oldBitbucketBase = Environment.GetEnvironmentVariable("STAMPEDED_BITBUCKET_BASE_URL");
		Environment.SetEnvironmentVariable("STAMPEDED_BITBUCKET_BASE_URL", null);
	}

	[TearDown]
	public void RestoreForcedHost()
	{
		Environment.SetEnvironmentVariable("STAMPEDED_PR_HOST", oldForced);
		Environment.SetEnvironmentVariable("STAMPEDED_BITBUCKET_BASE_URL", oldBitbucketBase);
		foreach (string dir in dirs)
			TempDirectory.Delete(dir);
		dirs.Clear();
	}

	[Test]
	public async Task SelectsGitHubFromGithubOrigin()
	{
		string repo = await NewRepoAsync("https://github.com/icsharpcode/ILSpy.git");

		var host = await PullRequestHosts.TryForAsync(repo);

		Assert.That(host?.Name, Is.EqualTo("GitHub"));
	}

	[Test]
	public async Task SelectsGitHubFromGithubSshOrigin()
	{
		string repo = await NewRepoAsync("git@github.com:icsharpcode/ILSpy.git");

		var host = await PullRequestHosts.TryForAsync(repo);

		Assert.That(host?.Name, Is.EqualTo("GitHub"));
	}

	[Test]
	public async Task ReturnsNullWhenOriginDoesNotNameASupportedHost()
	{
		string repo = await NewRepoAsync("https://gitlab.example.com/group/repo.git");

		var host = await PullRequestHosts.TryForAsync(repo);

		Assert.That(host, Is.Null);
	}

	[TestCase("https://github.com/icsharpcode/ILSpy.git", "GitHub")]
	[TestCase("https://dev.azure.com/org/project/_git/repo", "Azure DevOps")]
	[TestCase("ssh://git@git.example.com:7999/PRJ/widgets.git", "Bitbucket Data Center")]
	[TestCase("https://gitlab.example.com/group/repo.git", null)]
	[TestCase(null, null)]
	public async Task TheNameAloneIsTheNameOfTheHostThatAnswers(string? origin, string? expected)
	{
		string repo = await NewRepoAsync(origin);

		string? name = await PullRequestHosts.NameForAsync(repo);

		Assert.Multiple(async () => {
			Assert.That(name, Is.EqualTo(expected));
			Assert.That((await PullRequestHosts.TryForAsync(repo))?.Name, Is.EqualTo(expected));
		});
	}

	[Test]
	public async Task TheNameFollowsTheDefaultRemote()
	{
		string repo = await NewRepoAsync("https://github.com/icsharpcode/ILSpy.git");
		await ExternalTool.RunAsync("git", ["remote", "add", "work", "https://dev.azure.com/org/project/_git/repo"], repo);
		await ExternalTool.RunAsync("git", ["config", "checkout.defaultRemote", "work"], repo);

		Assert.That(await PullRequestHosts.NameForAsync(repo), Is.EqualTo("Azure DevOps"));
	}

	[Test]
	public async Task ReturnsNullWhenOriginIsMissing()
	{
		string repo = await NewRepoAsync(null);

		var host = await PullRequestHosts.TryForAsync(repo);

		Assert.That(host, Is.Null);
	}

	[Test]
	public async Task BitbucketBaseUrlInGitConfigSuppliesTheWebAndApiBase()
	{
		string repo = await NewRepoAsync("ssh://git@git.example.com:7999/PRJ/widgets.git");
		await ExternalTool.RunAsync("git", ["config", "stampeded.bitbucketBaseUrl", "https://bitbucket.example.com/bitbucket/"], repo);

		var host = await PullRequestHosts.TryForAsync(repo);
		string? prUrl = host is null ? null : await host.PrUrlAsync(17);

		Assert.Multiple(() => {
			Assert.That(host?.Name, Is.EqualTo("Bitbucket Data Center"));
			Assert.That(prUrl, Is.EqualTo("https://bitbucket.example.com/bitbucket/projects/PRJ/repos/widgets/pull-requests/17"));
		});
	}

	[Test]
	public async Task BitbucketBaseUrlInTheEnvironmentWinsOverGitConfig()
	{
		string repo = await NewRepoAsync("ssh://git@git.example.com:7999/PRJ/widgets.git");
		await ExternalTool.RunAsync("git", ["config", "stampeded.bitbucketBaseUrl", "https://bitbucket.example.com/bitbucket/"], repo);
		Environment.SetEnvironmentVariable("STAMPEDED_BITBUCKET_BASE_URL", "https://other.example.com/");

		var host = await PullRequestHosts.TryForAsync(repo);
		string? prUrl = host is null ? null : await host.PrUrlAsync(17);

		Assert.That(prUrl, Is.EqualTo("https://other.example.com/projects/PRJ/repos/widgets/pull-requests/17"));
	}

	[Test]
	public async Task ABitbucketAddressNothingAnswersAtSaysHowToStateTheRightOne()
	{
		// Port 1 refuses at once, so this is a real curl failure without a network.
		string repo = await NewRepoAsync("http://127.0.0.1:1/scm/PRJ/widgets.git");
		var host = await PullRequestHosts.TryForAsync(repo);

		var failure = await Assert.ThrowsAsync<ToolFailedException>(async () => await host!.ListOpenPrsAsync());
		string status = ExternalTool.Explain(failure!);

		Assert.Multiple(() => {
			Assert.That(status, Does.StartWith("curl:"));
			Assert.That(status, Does.Contain("http://127.0.0.1:1"));
			Assert.That(status, Does.Contain("STAMPEDED_BITBUCKET_BASE_URL"));
			Assert.That(status, Does.Contain("git config --global stampeded.bitbucketBaseUrl <url>"));
		});
	}

	async Task<string> NewRepoAsync(string? origin)
	{
		string dir = Path.Combine(Path.GetTempPath(), "stampeded-host-" + Guid.NewGuid().ToString("N"));
		dirs.Add(dir);
		Directory.CreateDirectory(dir);
		await ExternalTool.RunAsync("git", ["init"], dir);
		if (origin is not null)
			await ExternalTool.RunAsync("git", ["remote", "add", "origin", origin], dir);
		return dir;
	}
}
