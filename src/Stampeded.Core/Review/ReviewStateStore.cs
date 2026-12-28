using System.Text.Json;
using System.Text.Json.Serialization;

namespace Stampeded.Core.Review;

/// <summary>A drafted comment. <paramref name="InReplyTo"/> is the REST id of the posted
/// comment it answers, which makes it a reply into that thread instead of a new one on the
/// same line; null for a remark of its own.</summary>
public sealed record StoredComment(Guid Id, CommentAnchor Anchor, string Body, DateTimeOffset CreatedAt,
	long? InReplyTo = null);

/// <summary>
/// One head a review was read at. <paramref name="Marked"/> says a file was ticked off there,
/// <paramref name="Submitted"/> that a review was submitted there; a pass that is neither was
/// only opened. <paramref name="At"/> is when the reader was last at this head - opening it,
/// ticking a file, submitting - and null for a pass taken over from a state file that kept
/// no times.
/// </summary>
public sealed record ReviewPass(string Head, string? Base, DateTimeOffset? At = null, bool Marked = false,
	bool Submitted = false);

// Depth carried a per-file review plan that no longer exists. The field stays so state files
// written by an older build still parse; nothing reads or writes it. The same goes for the
// eight Previous*/Marked*/Submitted* slots: they held one pass per kind, each overwritten by
// the next, and are read once to seed Passes.
sealed record ReviewStateFile(string HeadSha, Dictionary<string, bool> Viewed, List<StoredComment>? Drafts, Dictionary<string, bool>? GuideChecks, Dictionary<string, string>? Depth = null, string? BaseSha = null, string? PreviousHead = null, string? PreviousBase = null,
	string? MarkedHead = null, string? MarkedBase = null, string? SubmittedHead = null, string? SubmittedBase = null,
	string? PreviousMarkedHead = null, string? PreviousMarkedBase = null,
	string? PreviousSubmittedHead = null, string? PreviousSubmittedBase = null,
	List<ReviewPass>? Passes = null);

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(ReviewStateFile))]
partial class ReviewStateJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Persists per-PR review progress (viewed files, draft comments) as JSON under the user
/// data directory. Viewed flags reset on a new head SHA; drafts are kept — their content
/// anchors re-attach across force-pushes.
/// </summary>
public sealed class ReviewStateStore
{
	static readonly JsonSerializerOptions JsonOptions = new() {
		WriteIndented = true,
		TypeInfoResolver = ReviewStateJsonContext.Default,
	};

	readonly string directory;
	string? currentPath;
	ReviewStateFile? current;

	/// <summary>
	/// The review's own file, held open behind a scope, and null while the review itself is
	/// what is open.
	///
	/// A scope narrows what is being READ, and keys its own state for it: having read a file in
	/// one commit says nothing about the next commit's change to it, so viewed flags are the
	/// scope's. What is written ABOUT the review is not the scope's - a draft is a remark on
	/// the pull request, posted against a path and a line of it, and there is one pull request
	/// to post it to however the reader chose to walk it.
	/// </summary>
	string? reviewPath;
	ReviewStateFile? reviewState;

	/// <summary>The file the review's own record lives in: the scope's, when no scope is on.</summary>
	ReviewStateFile? Review => reviewState ?? current;

	/// <summary>When opening found state for an OLDER head: that head and its viewed flags.
	/// The caller can carry viewed over for files the new push did not touch (re-review:
	/// invalidate only what changed, do not repeat the whole first pass).</summary>
	public (string PreviousHead, Dictionary<string, bool> PreviousViewed)? Superseded { get; private set; }

	/// <summary>
	/// Every head this review was read at, in the order they were last opened; the last one is
	/// the head being read. All of them are kept: a review reloaded after each of three pushes
	/// has four, and the one the reader actually read is among them whichever it was.
	/// </summary>
	public IReadOnlyList<ReviewPass> Passes => Review?.Passes ?? [];

	/// <summary>The passes before the one being read, oldest first.</summary>
	public IReadOnlyList<ReviewPass> EarlierPasses => Passes.Count > 1 ? [.. Passes.Take(Passes.Count - 1)] : [];

	/// <summary>The head this review was last read at before the current one, or null on a
	/// first pass. Unlike <see cref="Superseded"/> this outlives the open that discovered the
	/// move: a reader who closes the app and comes back still wants the diff against what
	/// they read last time, not a fresh pass over the whole change.</summary>
	public string? PreviousHead => EarlierPasses.LastOrDefault()?.Head;

	/// <summary>The base that head was reviewed against, so the work of that pass can be
	/// identified as base..head however the branch was rewritten since.</summary>
	public string? PreviousBase => EarlierPasses.LastOrDefault()?.Base;

	/// <summary>The head at which the reader last ticked a file off, before the current one -
	/// the last head they can be said to have read rather than merely opened. Null until they
	/// have ticked one off at a head that has since moved.</summary>
	public string? PreviousMarkedHead => EarlierPasses.LastOrDefault(p => p.Marked)?.Head;

	public string? PreviousMarkedBase => EarlierPasses.LastOrDefault(p => p.Marked)?.Base;

	/// <summary>The head at which the reader last submitted a review, before the current one:
	/// the point they last said something to the author about.</summary>
	public string? PreviousSubmittedHead => EarlierPasses.LastOrDefault(p => p.Submitted)?.Head;

	public string? PreviousSubmittedBase => EarlierPasses.LastOrDefault(p => p.Submitted)?.Base;

	/// <summary>The clock a pass is dated by. A test sets it; nothing else has a reason to.</summary>
	public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.Now;

	public ReviewStateStore(string? directory = null)
	{
		this.directory = directory ?? Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "stampeded", "reviews");
	}

	public void Open(string repoKey, int prNumber, string headSha, string? baseSha = null)
		=> OpenReview($"{Sanitize(repoKey)}_pr{prNumber}.json", headSha, baseSha);

	/// <summary>State for reading one commit on its own. Keyed by the commit, so having
	/// read a file in one commit says nothing about the next commit's change to it.</summary>
	public void OpenCommitScope(string repoKey, string commitSha)
		=> OpenScope($"{Sanitize(repoKey)}_commit_{commitSha[..9]}.json", commitSha);

	/// <summary>State for reading the uncommitted work on its own. Keyed by the commit it sits
	/// on rather than by content: what is in the checkout changes with every save, and a file
	/// read there has been read for the tip it was written against.</summary>
	public void OpenWorkingTreeScope(string repoKey, string tipSha)
		=> OpenScope($"{Sanitize(repoKey)}_worktree_{tipSha[..9]}.json", tipSha);

	/// <summary>State for a local base..head review (no PR); keyed by the range text.</summary>
	public void OpenLocal(string repoKey, string rangeKey, string headSha, string? baseSha = null)
		=> OpenReview($"{Sanitize(repoKey)}_local_{Sanitize(rangeKey)}.json", headSha, baseSha);

	/// <summary>Opens a review, which is also the end of any scope that was on: the review's
	/// own file answers for everything again.</summary>
	void OpenReview(string fileName, string headSha, string? baseSha)
	{
		reviewPath = null;
		reviewState = null;
		OpenFile(fileName, headSha, baseSha);
	}

	/// <summary>
	/// Narrows to a part of the review being read. The review's own file stays open behind it,
	/// so what is written about the review still goes there - and stepping from one commit to
	/// the next replaces the scope without disturbing it.
	/// </summary>
	void OpenScope(string fileName, string headSha)
	{
		if (reviewPath is null)
		{
			reviewPath = currentPath;
			reviewState = current;
		}
		OpenFile(fileName, headSha, null);
	}

	void OpenFile(string fileName, string headSha, string? baseSha)
	{
		currentPath = Path.Combine(directory, fileName);
		current = null;
		if (File.Exists(currentPath))
		{
			try
			{
				current = JsonSerializer.Deserialize<ReviewStateFile>(File.ReadAllText(currentPath), JsonOptions);
			}
			catch (JsonException ex)
			{
				// Corrupt state file: start fresh rather than failing the review - but say so,
				// because everything the reader recorded here is about to look like a first
				// pass that never happened.
				Infra.CliLog.WriteException("review", $"unreadable review state {Path.GetFileName(currentPath)}", ex);
			}
		}
		Superseded = null;
		if (current is null)
		{
			// Written straight away, before anything has been read: what the next pass needs
			// from this one is the head it was opened at, and a reader who looks around and
			// comes back tomorrow has still had a pass at this head.
			current = new ReviewStateFile(headSha, [], [], []) {
				BaseSha = baseSha,
				Passes = [new ReviewPass(headSha, baseSha, Now())],
			};
			Save();
			return;
		}
		bool seeded = current.Passes is null;
		var passes = current.Passes ?? SeedPasses(current);
		if (current.HeadSha != headSha)
		{
			Superseded = (current.HeadSha, new Dictionary<string, bool>(current.Viewed));
			// The outgoing pass stays in the list as it was, which is what makes it a baseline
			// the next one can be read against. A head the review has been at before - a push
			// taken back - is that pass again, moved to the end with whatever was done there.
			var returning = passes.Find(p => p.Head == headSha) ?? new ReviewPass(headSha, baseSha);
			passes.RemoveAll(p => p.Head == headSha);
			passes.Add(returning with { Base = baseSha ?? returning.Base, At = Now() });
		}
		else if (baseSha is not null && current.BaseSha != baseSha)
		{
			// The head stayed put while the target branch moved under it, so the same work
			// is now read against a different base.
			passes[^1] = passes[^1] with { Base = baseSha };
		}
		else if (!seeded)
		{
			return;
		}
		// Persisted now: reopening before the next SetViewed must not re-read the old head
		// from disk and report a second supersede.
		current = current with {
			HeadSha = headSha,
			Viewed = current.HeadSha == headSha ? current.Viewed : [],
			BaseSha = baseSha ?? (current.HeadSha == headSha ? current.BaseSha : null),
			Passes = passes,
			PreviousHead = null,
			PreviousBase = null,
			MarkedHead = null,
			MarkedBase = null,
			SubmittedHead = null,
			SubmittedBase = null,
			PreviousMarkedHead = null,
			PreviousMarkedBase = null,
			PreviousSubmittedHead = null,
			PreviousSubmittedBase = null,
		};
		Save();
	}

	/// <summary>The passes a state file with one slot per kind knew of, ending with the head it
	/// was at. The slots kept no order among themselves; the head last opened is known to be the
	/// most recent of them, and goes last before the current one.</summary>
	static List<ReviewPass> SeedPasses(ReviewStateFile file)
	{
		var passes = new List<ReviewPass>();
		Add(file.PreviousMarkedHead, file.PreviousMarkedBase, marked: true, submitted: false);
		Add(file.PreviousSubmittedHead, file.PreviousSubmittedBase, marked: false, submitted: true);
		Add(file.PreviousHead, file.PreviousBase, marked: false, submitted: false);
		Add(file.HeadSha, file.BaseSha, file.MarkedHead == file.HeadSha, file.SubmittedHead == file.HeadSha);
		return passes;

		void Add(string? head, string? baseSha, bool marked, bool submitted)
		{
			if (head is null)
				return;
			var known = passes.Find(p => p.Head == head) ?? new ReviewPass(head, baseSha);
			passes.RemoveAll(p => p.Head == head);
			passes.Add(known with {
				Base = known.Base ?? baseSha,
				Marked = known.Marked || marked,
				Submitted = known.Submitted || submitted,
			});
		}
	}

	/// <summary>Changes the pass being read, in <paramref name="file"/>'s own list.</summary>
	static void UpdatePass(ReviewStateFile? file, Func<ReviewPass, ReviewPass> change)
	{
		if (file?.Passes is { Count: > 0 } passes)
			passes[^1] = change(passes[^1]);
	}

	public bool IsViewed(string path)
		=> current?.Viewed.GetValueOrDefault(path) ?? false;

	public void SetViewed(string path, bool viewed)
	{
		if (current is null)
			return;
		current.Viewed[path] = viewed;
		// Ticking a file off is the act that makes this head a pass. Unticking is not: it says
		// the reader wants to look again, not that they never did.
		if (viewed)
		{
			var now = Now();
			UpdatePass(current, pass => pass with { Marked = true, At = now });
			// Read one commit at a time, the tick goes to that commit's own file - and the
			// review has been read at this head all the same. Without this a reader who only
			// ever works commit by commit never has a pass to come back to.
			if (reviewState is not null)
			{
				UpdatePass(reviewState, pass => pass with { Marked = true, At = now });
				SaveReview();
			}
		}
		Save();
	}

	/// <summary>Ticks off files the reader read at an earlier head and the push since did not
	/// touch. They show as read, and the head is no more a pass for it: nothing was read here.</summary>
	public void CarryOverViewed(IEnumerable<string> paths)
	{
		if (current is null)
			return;
		foreach (var path in paths)
			current.Viewed[path] = true;
		Save();
	}

	/// <summary>Records that a review was submitted at the head being read, so a later pass can
	/// be measured from what the author was last told.</summary>
	public void RecordReviewSubmitted()
	{
		// The review's record and not a scope's: a review submitted while reading one commit
		// was still said about the pull request.
		var now = Now();
		UpdatePass(Review, pass => pass with { Submitted = true, At = now });
		SaveReview();
	}

	public bool GetGuideCheck(string stageId)
		=> current?.GuideChecks?.GetValueOrDefault(stageId) ?? false;

	public void SetGuideCheck(string stageId, bool value)
	{
		if (current is null)
			return;
		if (current.GuideChecks is null)
			current = current with { GuideChecks = [] };
		current.GuideChecks![stageId] = value;
		Save();
	}

	public IReadOnlyList<StoredComment> Drafts => Review?.Drafts ?? [];

	public void AddDraft(StoredComment draft)
	{
		if (Review is not { } review)
			return;
		if (review.Drafts is null)
			SetReview(review = review with { Drafts = [] });
		review.Drafts!.Add(draft);
		SaveReview();
	}

	/// <summary>Rewrites a draft's text. Its anchor and the time it was written stay: it is
	/// the same remark, said better.</summary>
	public void UpdateDraft(Guid id, string body)
	{
		if (Review?.Drafts is not { } drafts)
			return;
		int index = drafts.FindIndex(d => d.Id == id);
		if (index < 0)
			return;
		drafts[index] = drafts[index] with { Body = body };
		SaveReview();
	}

	public void RemoveDraft(Guid id)
	{
		if (Review?.Drafts is not { } drafts)
			return;
		drafts.RemoveAll(d => d.Id == id);
		SaveReview();
	}

	/// <summary>Replaces the review's record, wherever it is being held.</summary>
	void SetReview(ReviewStateFile updated)
	{
		if (reviewState is null)
			current = updated;
		else
			reviewState = updated;
	}

	void Save() => Write(currentPath, current);

	/// <summary>Writes the review's own record, which is a different file from the one open
	/// while a scope is on.</summary>
	void SaveReview() => Write(reviewPath ?? currentPath, Review);

	static void Write(string? path, ReviewStateFile? state)
	{
		if (state is null || path is null)
			return;
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		// Written beside the file and moved into place: this is rewritten in full on every
		// toggled flag, and a write interrupted half way leaves JSON that reads as a review
		// nobody ever started - drafts, depth marks and the previous head with it.
		string temporary = path + ".tmp";
		File.WriteAllText(temporary, JsonSerializer.Serialize(state, JsonOptions));
		File.Move(temporary, path, overwrite: true);
	}

	static string Sanitize(string key)
	{
		var invalid = Path.GetInvalidFileNameChars();
		return new string(key.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
	}
}
