using NUnit.Framework;

using Stampeded.Core.Review;

namespace Stampeded.Core.Tests;

public class ReReviewTests
{
	[Test]
	public void ViewedCarriesOverOnlyForUntouchedFiles()
	{
		var previousViewed = new Dictionary<string, bool> {
			["a.cs"] = true,   // untouched -> carries
			["b.cs"] = true,   // touched -> invalidated
			["c.cs"] = false,  // never viewed -> nothing to carry
		};
		var touched = new HashSet<string> { "b.cs", "d.cs" };

		var carried = ReReview.CarryOverViewed(previousViewed, touched);

		Assert.That(carried, Is.EquivalentTo(new[] { "a.cs" }));
	}

	[Test]
	public void StoreCapturesSupersededStateOnHeadMove()
	{
		string dir = Path.Combine(Path.GetTempPath(), "stampeded-test-" + Guid.NewGuid().ToString("N"));
		try
		{
			var store = new ReviewStateStore(dir);
			store.Open("repo", 1, "sha-one");
			store.SetViewed("a.cs", true);
			Assert.That(store.Superseded, Is.Null);

			store.Open("repo", 1, "sha-two");
			Assert.That(store.Superseded, Is.Not.Null);
			Assert.That(store.Superseded!.Value.PreviousHead, Is.EqualTo("sha-one"));
			Assert.That(store.Superseded!.Value.PreviousViewed["a.cs"], Is.True);
			Assert.That(store.IsViewed("a.cs"), Is.False, "viewed resets at the new head until carried over");

			store.Open("repo", 1, "sha-two");
			Assert.That(store.Superseded, Is.Null, "same head is not a re-review");
		}
		finally
		{
			TempDirectory.Delete(dir);
		}
	}

	[Test]
	public void ThePreviousHeadOutlivesTheOpenThatDiscoveredTheMove()
	{
		// The baseline has to survive closing the app: a reader who comes back tomorrow still
		// wants the diff against what they read yesterday, not a fresh pass over everything.
		string dir = Path.Combine(Path.GetTempPath(), "stampeded-test-" + Guid.NewGuid().ToString("N"));
		try
		{
			var store = new ReviewStateStore(dir);
			store.Open("repo", 1, "sha-one", "base-one");
			store.SetViewed("a.cs", true);
			Assert.That(store.PreviousHead, Is.Null, "a first pass has nothing before it");

			store.Open("repo", 1, "sha-two", "base-two");
			Assert.That(store.PreviousHead, Is.EqualTo("sha-one"));
			Assert.That(store.PreviousBase, Is.EqualTo("base-one"));

			var reopened = new ReviewStateStore(dir);
			reopened.Open("repo", 1, "sha-two", "base-two");

			Assert.That(reopened.Superseded, Is.Null, "the move was already handled");
			Assert.That(reopened.PreviousHead, Is.EqualTo("sha-one"), "but the baseline is still there");
			Assert.That(reopened.PreviousBase, Is.EqualTo("base-one"));
		}
		finally
		{
			TempDirectory.Delete(dir);
		}
	}

	[Test]
	public void StateWrittenBeforeTheBaselineExistedStillLoads()
	{
		string dir = Path.Combine(Path.GetTempPath(), "stampeded-test-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		try
		{
			File.WriteAllText(Path.Combine(dir, "repo_pr1.json"), """
				{
				  "HeadSha": "sha-one",
				  "Viewed": { "a.cs": true },
				  "Drafts": [],
				  "GuideChecks": {}
				}
				""");

			var store = new ReviewStateStore(dir);
			store.Open("repo", 1, "sha-one", "base-one");

			Assert.That(store.IsViewed("a.cs"), Is.True, "an older state file keeps its answers");
			Assert.That(store.PreviousHead, Is.Null);
		}
		finally
		{
			TempDirectory.Delete(dir);
		}
	}

	[Test]
	public void OpeningAReviewIsNotAPassOverIt()
	{
		string dir = Path.Combine(Path.GetTempPath(), "stampeded-test-" + Guid.NewGuid().ToString("N"));
		try
		{
			var store = new ReviewStateStore(dir);
			// Opened at one, ticked a file off; opened at two and only looked around; opened
			// at three. The pass to measure from is one, not two - nothing was read at two.
			store.Open("repo", 1, "sha-one", "base-one");
			store.SetViewed("a.cs", true);
			store.Open("repo", 1, "sha-two", "base-two");
			Assert.That(store.PreviousMarkedHead, Is.EqualTo("sha-one"));
			Assert.That(store.PreviousMarkedBase, Is.EqualTo("base-one"));

			store.Open("repo", 1, "sha-three", "base-three");
			Assert.That(store.PreviousHead, Is.EqualTo("sha-two"), "the head last opened is still recorded");
			Assert.That(store.PreviousMarkedHead, Is.EqualTo("sha-one"), "a pass nobody read does not become one");
		}
		finally
		{
			if (Directory.Exists(dir))
				Directory.Delete(dir, recursive: true);
		}
	}

	[Test]
	public void ASubmittedReviewMarksTheHeadItWasSaidAbout()
	{
		string dir = Path.Combine(Path.GetTempPath(), "stampeded-test-" + Guid.NewGuid().ToString("N"));
		try
		{
			var store = new ReviewStateStore(dir);
			store.Open("repo", 2, "sha-one", "base-one");
			store.RecordReviewSubmitted();
			store.Open("repo", 2, "sha-two", "base-two");

			Assert.That(store.PreviousSubmittedHead, Is.EqualTo("sha-one"));
			Assert.That(store.PreviousSubmittedBase, Is.EqualTo("base-one"));
			Assert.That(store.PreviousMarkedHead, Is.Null, "nothing was ticked off, so nothing was read");
		}
		finally
		{
			if (Directory.Exists(dir))
				Directory.Delete(dir, recursive: true);
		}
	}

	[Test]
	public void CarriedOverFlagsDoNotMakeTheNewHeadAPass()
	{
		string dir = NewDirectory();
		try
		{
			var store = new ReviewStateStore(dir);
			store.Open("repo", 3, "sha-one", "base-one");
			store.SetViewed("a.cs", true);
			// The push is opened, the untouched file is carried over, and nothing is read.
			store.Open("repo", 3, "sha-two", "base-two");
			store.CarryOverViewed(["a.cs"]);
			Assert.That(store.IsViewed("a.cs"), Is.True, "the file still shows as read");

			store.Open("repo", 3, "sha-three", "base-three");
			Assert.That(store.PreviousMarkedHead, Is.EqualTo("sha-one"),
				"the head that was read, not the one the flags were copied to");
		}
		finally
		{
			TempDirectory.Delete(dir);
		}
	}

	[Test]
	public void AFileTickedWhileReadingACommitMarksTheReview()
	{
		string dir = NewDirectory();
		try
		{
			var store = new ReviewStateStore(dir);
			store.Open("repo", 4, "sha-one", "base-one");
			store.OpenCommitScope("repo", "commit-aaaaaaaa");
			store.SetViewed("a.cs", true);

			var reopened = new ReviewStateStore(dir);
			reopened.Open("repo", 4, "sha-two", "base-two");
			Assert.That(reopened.PreviousMarkedHead, Is.EqualTo("sha-one"),
				"reading commit by commit is still reading the review at that head");
			Assert.That(reopened.IsViewed("a.cs"), Is.False, "and the tick itself stays the commit's");
		}
		finally
		{
			TempDirectory.Delete(dir);
		}
	}

	[Test]
	public void AReviewSubmittedWhileReadingACommitIsTheReviews()
	{
		string dir = NewDirectory();
		try
		{
			var store = new ReviewStateStore(dir);
			store.Open("repo", 5, "sha-one", "base-one");
			store.OpenCommitScope("repo", "commit-aaaaaaaa");
			store.RecordReviewSubmitted();

			var reopened = new ReviewStateStore(dir);
			reopened.Open("repo", 5, "sha-two", "base-two");
			Assert.That(reopened.PreviousSubmittedHead, Is.EqualTo("sha-one"));
		}
		finally
		{
			TempDirectory.Delete(dir);
		}
	}

	[Test]
	public void EveryHeadOpenedIsKeptNotJustTheLast()
	{
		string dir = NewDirectory();
		try
		{
			var clock = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
			var store = new ReviewStateStore(dir) { Now = () => clock };
			// Three pushes, each reloaded once: the head that was read is the first, and it
			// has to be there to come back to after the others were merely opened.
			store.Open("repo", 6, "sha-one", "base-one");
			store.SetViewed("a.cs", true);
			foreach (string head in new[] { "sha-two", "sha-three", "sha-four" })
			{
				clock = clock.AddDays(1);
				store.Open("repo", 6, head, "base-" + head);
			}

			Assert.That(store.EarlierPasses.Select(p => p.Head), Is.EqualTo(new[] { "sha-one", "sha-two", "sha-three" }));
			Assert.That(store.EarlierPasses[0].Marked, Is.True);
			Assert.That(store.EarlierPasses[0].At, Is.EqualTo(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero)));
			Assert.That(store.EarlierPasses[1].Marked, Is.False);
			Assert.That(store.Passes[^1].Head, Is.EqualTo("sha-four"));

			// A push taken back is the same pass again, with what was done there.
			clock = clock.AddDays(1);
			store.Open("repo", 6, "sha-one", "base-one");
			Assert.That(store.Passes.Select(p => p.Head), Is.EqualTo(new[] { "sha-two", "sha-three", "sha-four", "sha-one" }));
			Assert.That(store.Passes[^1].Marked, Is.True);

			var reopened = new ReviewStateStore(dir);
			reopened.Open("repo", 6, "sha-one", "base-one");
			Assert.That(reopened.Passes, Has.Count.EqualTo(4), "and all of it is on disk");
		}
		finally
		{
			TempDirectory.Delete(dir);
		}
	}

	[Test]
	public void StateWrittenWithOneSlotPerKindLoadsAsPasses()
	{
		string dir = NewDirectory();
		try
		{
			File.WriteAllText(Path.Combine(dir, "repo_pr7.json"), """
				{
				  "HeadSha": "sha-four",
				  "Viewed": { "a.cs": true },
				  "Drafts": [],
				  "GuideChecks": {},
				  "BaseSha": "base-four",
				  "PreviousHead": "sha-three",
				  "PreviousBase": "base-three",
				  "MarkedHead": "sha-four",
				  "MarkedBase": "base-four",
				  "PreviousMarkedHead": "sha-one",
				  "PreviousMarkedBase": "base-one",
				  "PreviousSubmittedHead": "sha-two",
				  "PreviousSubmittedBase": "base-two"
				}
				""");

			var store = new ReviewStateStore(dir);
			store.Open("repo", 7, "sha-four", "base-four");
			Assert.That(store.IsViewed("a.cs"), Is.True);
			Assert.That(store.PreviousHead, Is.EqualTo("sha-three"));
			Assert.That(store.PreviousMarkedHead, Is.EqualTo("sha-one"));
			Assert.That(store.PreviousMarkedBase, Is.EqualTo("base-one"));
			Assert.That(store.PreviousSubmittedHead, Is.EqualTo("sha-two"));

			// The mark at the head it was written at comes along, and shows once that head is
			// an earlier one.
			store.Open("repo", 7, "sha-five", "base-five");
			Assert.That(store.PreviousMarkedHead, Is.EqualTo("sha-four"));
			Assert.That(store.EarlierPasses.Select(p => p.Head),
				Is.EqualTo(new[] { "sha-one", "sha-two", "sha-three", "sha-four" }));
		}
		finally
		{
			TempDirectory.Delete(dir);
		}
	}

	static string NewDirectory()
	{
		string dir = Path.Combine(Path.GetTempPath(), "stampeded-test-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		return dir;
	}
}
