using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Stampeded.Panes;

public partial class MergeQueuePaneView : UserControl
{
	public MergeQueuePaneView()
	{
		InitializeComponent();
	}

	void OnRefresh(object? sender, RoutedEventArgs e)
	{
		if (DataContext is MergeQueuePaneViewModel vm)
			vm.LoadAsync().HandleExceptions();
	}

	void OnEnqueue(object? sender, RoutedEventArgs e)
	{
		if (DataContext is MergeQueuePaneViewModel vm)
			vm.EnqueueCurrentAsync(MergeMethodPreference.Load(), vm.State.DeleteBranch).HandleExceptions();
	}

	void OnBreakLock(object? sender, RoutedEventArgs e)
	{
		if (DataContext is MergeQueuePaneViewModel vm)
			vm.BreakLockAsync().HandleExceptions();
	}

	void OnClear(object? sender, RoutedEventArgs e)
	{
		if (DataContext is MergeQueuePaneViewModel vm)
			vm.ClearAsync().HandleExceptions();
	}

	void OnClearErrors(object? sender, RoutedEventArgs e)
	{
		if (DataContext is MergeQueuePaneViewModel vm)
			vm.ClearErrorsAsync().HandleExceptions();
	}

	void OnRemove(object? sender, RoutedEventArgs e)
	{
		if (DataContext is MergeQueuePaneViewModel vm && QueueList.SelectedItem is MergeQueueRow row)
			vm.RemoveAsync(row).HandleExceptions();
	}

	// The row under the pointer, not the selected one: a double click on the empty part of the
	// list is not a request to open whatever happens to be selected.
	void OnRowDoubleTapped(object? sender, TappedEventArgs e)
	{
		if (DataContext is MergeQueuePaneViewModel vm && (e.Source as StyledElement)?.DataContext is MergeQueueRow row)
			vm.OpenOnHostAsync(row).HandleExceptions();
	}

	void OnUp(object? sender, RoutedEventArgs e) => Move(-1);

	void OnDown(object? sender, RoutedEventArgs e) => Move(1);

	void Move(int delta)
	{
		if (DataContext is MergeQueuePaneViewModel vm && QueueList.SelectedItem is MergeQueueRow row)
			vm.MoveAsync(row, delta).HandleExceptions();
	}
}
