using Avalonia.Threading;

using CommunityToolkit.Mvvm.ComponentModel;

namespace Stampeded;

/// <summary>One thing the busy bar says is going on, and the way to stop it when there is one.</summary>
public sealed partial class BusyActivity(BusyTracker owner, string label, Action? cancel) : ObservableObject
{
	public string Label { get; } = label;

	/// <summary>False for what cannot be taken back once it has been asked for - a merge, a
	/// push, a request to the host - and once it has been asked to stop: killing a process
	/// tree and unwinding what waited on it is quick, not instant.</summary>
	[ObservableProperty]
	bool canCancel = cancel is not null;

	/// <summary>Between Cancel and the work actually having stopped.</summary>
	[ObservableProperty]
	bool stopping;

	internal Action? CancelAction => cancel;

	public void Cancel() => owner.Cancel(this);
}

/// <summary>
/// Tracks concurrent long-running activities and animates a braille spinner while any
/// are active. Begin() from any thread; UI-bound properties update on the UI thread.
///
/// An activity that can be stopped says how when it begins, and the bar then offers it: a
/// spinner with no way out of it is the difference between waiting and being stuck.
/// </summary>
public sealed partial class BusyTracker : ObservableObject
{
	static readonly string[] Frames = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];

	readonly object gate = new();
	readonly List<BusyActivity> active = [];
	readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(80) };
	int frame;

	[ObservableProperty]
	IReadOnlyList<BusyActivity> activities = [];

	[ObservableProperty]
	bool isBusy;

	/// <summary>The activity the status bar names. The bar has room for one; the rest are
	/// counted beside it and listed when the pointer rests there.</summary>
	[ObservableProperty]
	BusyActivity? first;

	/// <summary>How many activities the bar is not naming, as it says it: "+2 more".</summary>
	[ObservableProperty]
	string more = "";

	[ObservableProperty]
	string spinnerFrame = Frames[0];

	public BusyTracker()
	{
		timer.Tick += (_, _) => SpinnerFrame = Frames[frame = (frame + 1) % Frames.Length];
	}

	/// <summary><paramref name="cancel"/> is what the bar's Cancel does for this activity -
	/// usually the Cancel of the token source the work runs under. It is not called once the
	/// returned scope has been disposed.</summary>
	public IDisposable Begin(string label, Action? cancel = null)
	{
		var activity = new BusyActivity(this, label, cancel);
		lock (gate)
			active.Add(activity);
		Publish();
		return new Scope(this, activity);
	}

	/// <summary>An activity under a token source of its own, linked to <paramref name="ct"/>:
	/// the work runs on <paramref name="token"/>, and whether it was the reader who stopped
	/// it is whether <paramref name="ct"/> is still uncancelled when it throws.</summary>
	public IDisposable Begin(string label, CancellationToken ct, out CancellationToken token)
	{
		var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
		token = source.Token;
		var activity = new BusyActivity(this, label, source.Cancel);
		lock (gate)
			active.Add(activity);
		Publish();
		return new Scope(this, activity, source);
	}

	internal void Cancel(BusyActivity activity)
	{
		lock (gate)
		{
			if (!active.Contains(activity) || !activity.CanCancel)
				return;
		}
		activity.CanCancel = false;
		activity.Stopping = true;
		try
		{
			activity.CancelAction!();
		}
		catch (ObjectDisposedException)
		{
			// The work finished on another thread between the check above and here, and took
			// its token source with it. There is nothing left to stop.
		}
	}

	void Remove(BusyActivity activity)
	{
		lock (gate)
			active.Remove(activity);
		Publish();
	}

	void Publish()
	{
		Dispatcher.UIThread.Post(() => {
			BusyActivity[] now;
			lock (gate)
				now = [.. active];
			Activities = now;
			First = now.FirstOrDefault();
			More = now.Length > 1 ? $"+{now.Length - 1} more" : "";
			bool busy = now.Length > 0;
			IsBusy = busy;
			if (busy)
				timer.Start();
			else
				timer.Stop();
		});
	}

	sealed class Scope(BusyTracker owner, BusyActivity activity, CancellationTokenSource? source = null) : IDisposable
	{
		public void Dispose()
		{
			owner.Remove(activity);
			source?.Dispose();
		}
	}
}
