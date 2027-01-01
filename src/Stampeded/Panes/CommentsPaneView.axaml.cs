using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Stampeded.Panes;

public partial class CommentsPaneView : UserControl
{
	public CommentsPaneView()
	{
		InitializeComponent();
	}

	CommentsPaneViewModel? Vm => DataContext as CommentsPaneViewModel;

	void OnAddDraft(object? s, RoutedEventArgs e) => Vm?.AddDraft();

	void OnSelectionChanged(object? s, SelectionChangedEventArgs e) => OpenSelected();

	void OnGoTo(object? s, RoutedEventArgs e) => OpenSelected();

	void OpenSelected()
	{
		if (Vm is { } vm && CommentList.SelectedItem is CommentRow row)
			vm.Open(row);
	}

	/// <summary>Offers only what the selected comment can be: a draft can be deleted, and only
	/// a posted one has a thread to resolve.</summary>
	void OnCommentMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
	{
		var row = CommentList.SelectedItem as CommentRow;
		GoToItem.IsVisible = row is not null;
		DeleteDraftItem.IsVisible = row?.IsDraft == true;
		// One entry per direction rather than a toggle: which one is offered says what the
		// thread is now, without the reader having to read the row's badge first.
		ResolveItem.IsVisible = row is { CanResolve: true, IsResolved: false };
		UnresolveItem.IsVisible = row is { CanResolve: true, IsResolved: true };
		ResolveAllItem.IsVisible = Vm?.HasUnresolvedThreads == true;
	}

	void OnResolve(object? s, RoutedEventArgs e)
	{
		if (Vm is { } vm && CommentList.SelectedItem is CommentRow row)
			vm.SetResolved(row, resolved: true);
	}

	void OnUnresolve(object? s, RoutedEventArgs e)
	{
		if (Vm is { } vm && CommentList.SelectedItem is CommentRow row)
			vm.SetResolved(row, resolved: false);
	}

	void OnResolveAll(object? s, RoutedEventArgs e) => Vm?.ResolveAll();

	void OnDelete(object? s, RoutedEventArgs e)
	{
		if (Vm is { } vm && CommentList.SelectedItem is CommentRow row)
			vm.RemoveSelected(row);
	}

	void OnRefresh(object? s, RoutedEventArgs e) => Vm?.Refresh();

	void OnApprove(object? s, RoutedEventArgs e) => Vm?.Submit("APPROVE");

	void OnRequestChanges(object? s, RoutedEventArgs e) => Vm?.Submit("REQUEST_CHANGES");

	void OnComment(object? s, RoutedEventArgs e) => Vm?.Submit("COMMENT");
}
