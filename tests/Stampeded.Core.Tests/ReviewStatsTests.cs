using NUnit.Framework;

using Stampeded.Core.PullRequests;
using Stampeded.Core.Review;

namespace Stampeded.Core.Tests;

public class ReviewStatsTests
{
	static CheckRun Check(string bucket) => new("build", "COMPLETED", bucket, null, null);

	[Test]
	public void NothingOpenSaysSoAndNothingElse()
	{
		Assert.That(ReviewStats.Describe("repo", null, null, 0, 0, 3, [Check("fail")], true),
			Is.EqualTo(new[] { "repo", "no review open" }));
	}

	[Test]
	public void OnlyWhatThereIsToReportIsNamed()
	{
		Assert.That(ReviewStats.Describe("repo", "PR #7 at abc1234", null, 2, 5, 0, null, false),
			Is.EqualTo(new[] { "repo", "PR #7 at abc1234", "2 of 5 file(s) viewed" }));
	}

	[Test]
	public void ChecksAreCountedWorstFirstAndZeroesLeftOut()
	{
		var parts = ReviewStats.Describe("repo", "PR #7 at abc1234", "commit 1234567", 5, 5, 1,
			[Check("pass"), Check("fail"), Check("cancel"), Check("pending"), Check("skipping"), Check("pass")], true);
		Assert.That(parts, Is.EqualTo(new[] {
			"repo", "PR #7 at abc1234", "commit 1234567", "5 of 5 file(s) viewed", "1 draft comment",
			"checks: 2 failed, 1 pending, 2 passed, 1 skipped", "offline",
		}));
		Assert.That(ReviewStats.Describe("repo", "x", null, 0, 1, 0, [Check("pass")], false)[^1],
			Is.EqualTo("checks: 1 passed"));
	}
}
