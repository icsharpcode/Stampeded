using System.ComponentModel;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

using Stampeded.Controls;

namespace Stampeded.Panes;

public partial class CommitsPaneView : UserControl
{
	public CommitsPaneView()
	{
		InitializeComponent();
	}

	CommitsPaneViewModel? viewModel;

	protected override void OnDataContextChanged(EventArgs e)
	{
		base.OnDataContextChanged(e);
		if (viewModel is not null)
			viewModel.State.PropertyChanged -= OnStateChanged;
		viewModel = DataContext as CommitsPaneViewModel;
		if (viewModel is not null)
			viewModel.State.PropertyChanged += OnStateChanged;
	}

	protected override void OnLoaded(RoutedEventArgs e)
	{
		base.OnLoaded(e);
		RevealCurrentCommit();
	}

	void OnStateChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName == nameof(CommitsState.CurrentCommit))
			RevealCurrentCommit();
	}

	/// <summary>A series is read oldest first and listed newest first, so the mark starts at the
	/// bottom of the list, where a short pane does not show it. Posted, because rows that have
	/// just been added have no height to scroll by yet.</summary>
	void RevealCurrentCommit()
		=> Dispatcher.UIThread.Post(() => {
			if (viewModel?.State.CurrentCommit is { } row)
				CommitList.ScrollRowIntoView(row);
		}, DispatcherPriority.Loaded);

	void OnCommitSelected(object? sender, SelectionChangedEventArgs e)
	{
		if (DataContext is CommitsPaneViewModel vm && CommitList.SelectedItem is CommitRow row)
			vm.SelectCommit(row);
	}

	void OnCommitOpened(object? sender, TappedEventArgs e)
	{
		// The row under the pointer rather than the selected one: two quick clicks on the
		// scroll bar are a double tap on the list as well.
		if (DataContext is CommitsPaneViewModel vm && (e.Source as Control)?.DataContext is CommitRow row)
			vm.ReviewCommit(row);
	}

	void OnFileOpened(object? sender, TappedEventArgs e)
	{
		if (DataContext is CommitsPaneViewModel vm && FilesList.SelectedItem is CommitFileRow row)
			vm.OpenFile(row);
	}

	void OnCommitMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
	{
		var row = CommitList.SelectedItem as CommitRow;
		bool hasCommit = row is { IsUncommitted: false } && row.Commit.Sha.Length > 0;
		ReviewCommitItem.IsEnabled = hasCommit && DataContext is CommitsPaneViewModel { CanReviewCommits: true };
		OpenCommitOnHostItem.IsEnabled = hasCommit;
	}

	void OnReviewCommit(object? sender, RoutedEventArgs e)
	{
		if (DataContext is CommitsPaneViewModel vm && CommitList.SelectedItem is CommitRow row)
			vm.ReviewCommit(row);
	}

	void OnOpenCommitOnHost(object? sender, RoutedEventArgs e)
	{
		if (DataContext is CommitsPaneViewModel vm && CommitList.SelectedItem is CommitRow row)
			vm.OpenCommitOnHost(row);
	}
}
