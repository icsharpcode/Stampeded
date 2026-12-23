using Stampeded.Core.Bitbucket;
using Stampeded.Core.AzureDevOps;
using Stampeded.Core.Git;
using Stampeded.Core.GitHub;
using Stampeded.Core.Infra;

namespace Stampeded.Core.PullRequests;

/// <summary>Decides which host a checkout's pull requests live on, once per workspace.</summary>
public static class PullRequestHosts
{
	/// <summary>
	/// The host for a checkout, from its remote's URL (see <see cref="GitService.GetRemoteAsync"/>
	/// for which remote that is). GitHub is selected only when the remote says GitHub; callers
	/// decide what to do with a remote that names no supported host.
	/// <c>STAMPEDED_PR_HOST=github|azdo|bitbucket</c> overrides the decision.
	/// </summary>
	public static async Task<IPullRequestHost?> TryForAsync(string repoPath, CancellationToken ct = default)
	{
		var (remote, url) = await RemoteUrlAsync(repoPath, ct);
		string? forced = Environment.GetEnvironmentVariable("STAMPEDED_PR_HOST");
		bool azdo = AzureDevOpsUrl.TryParse(url, out string org, out string project, out string repo, out _);
		bool bitbucket = BitbucketUrl.TryParse(url, out string bitbucketBase, out string bitbucketProject,
			out string bitbucketRepo, out _);
		bool github = GitHubUrl.TryParse(url, out _, out _, out _);
		if (forced is { Length: > 0 })
		{
			CliLog.Write("host", $"STAMPEDED_PR_HOST={forced}");
			azdo = forced.Equals("azdo", StringComparison.OrdinalIgnoreCase);
			bitbucket = forced.Equals("bitbucket", StringComparison.OrdinalIgnoreCase);
			github = forced.Equals("github", StringComparison.OrdinalIgnoreCase);
		}
		if (azdo)
		{
			CliLog.Write("host", $"{remote ?? "the repository"} is Azure DevOps ({org}/{project}/{repo})");
			return new AzureDevOpsService(repoPath, org, project, repo);
		}
		if (github)
		{
			CliLog.Write("host", $"{remote ?? "the repository"} is GitHub");
			return new GitHubService(repoPath);
		}
		if (bitbucket)
		{
			// An SSH remote names the host git talks to, which says nothing about a context
			// path or a web address of another name. Where the two differ the reader says so
			// once, in git's config: --global covers every clone of the one server, and a
			// repository's own entry answers for a second server. The environment variable
			// is for a single run.
			if (Environment.GetEnvironmentVariable(BitbucketService.BaseUrlEnvironmentVariable) is { Length: > 0 } fromEnvironment)
			{
				bitbucketBase = fromEnvironment.TrimEnd('/');
				CliLog.Write("host", $"{BitbucketService.BaseUrlEnvironmentVariable}={bitbucketBase}");
			}
			// Exit 1 is git saying the key is not set, which is an answer, not a failure.
			else if ((await ExternalTool.RunAsync("git", ["config", "--get", BitbucketService.BaseUrlConfigKey],
				repoPath, ct, okExitCodes: [1])).Trim() is { Length: > 0 } fromConfig)
			{
				bitbucketBase = fromConfig.TrimEnd('/');
				CliLog.Write("host", $"git config {BitbucketService.BaseUrlConfigKey}={bitbucketBase}");
			}
			CliLog.Write("host", $"{remote ?? "the repository"} is Bitbucket Data Center ({bitbucketProject}/{bitbucketRepo})");
			return new BitbucketService(repoPath, bitbucketBase, bitbucketProject, bitbucketRepo);
		}
		string source = remote ?? "the repository";
		CliLog.Write("host", url.Length == 0
			? $"{source} does not name a pull-request host"
			: $"{source} does not name a supported pull-request host: {url}");
		return null;
	}

	public static GitHubService GitHub(string repoPath) => new(repoPath);

	static async Task<(string? Remote, string Url)> RemoteUrlAsync(string repoPath, CancellationToken ct)
	{
		string remote;
		try
		{
			remote = await new GitService(repoPath).GetRemoteAsync(ct);
		}
		catch (ToolFailedException)
		{
			// Not a repository, or no remote to tell the host by - a clone that was never pushed
			// anywhere, or a review of local work. The reason is already in the log, and every
			// operation that needs the remote reports it again where it is attempted.
			return (null, "");
		}
		// Exit 1 is git saying the key is not set, which is an answer, not a failure.
		return (remote, (await ExternalTool.RunAsync("git", ["config", "--get", $"remote.{remote}.url"], repoPath, ct,
			okExitCodes: [1])).Trim());
	}
}
