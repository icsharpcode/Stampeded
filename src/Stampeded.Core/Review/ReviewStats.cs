using Stampeded.Core.PullRequests;

namespace Stampeded.Core.Review;

/// <summary>
/// What the window's status bar says about the review, as short phrases in reading order.
/// Each stands on its own, so the bar can space them rather than punctuate them, and a
/// phrase with nothing to report is left out rather than shown as a zero.
/// </summary>
public static class ReviewStats
{
	/// <param name="review">The pull request or range being read, or null when none is open.</param>
	/// <param name="scope">The part of it being read when that is not the whole change.</param>
	/// <param name="checks">Null until the host has answered; an empty list is an answer.</param>
	public static IReadOnlyList<string> Describe(string repository, string? review, string? scope,
		int viewed, int files, int drafts, IReadOnlyList<CheckRun>? checks, bool offline)
	{
		var parts = new List<string> { repository };
		if (review is null)
		{
			parts.Add("no review open");
			return parts;
		}
		parts.Add(review);
		if (scope is not null)
			parts.Add(scope);
		parts.Add($"{viewed} of {files} file(s) viewed");
		if (drafts > 0)
			parts.Add(drafts == 1 ? "1 draft comment" : $"{drafts} draft comments");
		if (Checks(checks) is { } state)
			parts.Add(state);
		if (offline)
			parts.Add("offline");
		return parts;
	}

	/// <summary>The check runs counted by outcome, worst first, naming only the outcomes that
	/// occurred: "checks: 8 passed" is the common case and should read as one.</summary>
	static string? Checks(IReadOnlyList<CheckRun>? checks)
	{
		if (checks is not { Count: > 0 })
			return null;
		int failed = checks.Count(c => c.Bucket is "fail" or "cancel");
		int pending = checks.Count(c => c.Bucket == "pending");
		int passed = checks.Count(c => c.Bucket == "pass");
		int other = checks.Count - failed - pending - passed;
		var counts = new List<string>();
		if (failed > 0)
			counts.Add($"{failed} failed");
		if (pending > 0)
			counts.Add($"{pending} pending");
		if (passed > 0)
			counts.Add($"{passed} passed");
		if (other > 0)
			counts.Add($"{other} skipped");
		return "checks: " + string.Join(", ", counts);
	}
}
