using Avalonia.Controls;

using Stampeded.Core.Infra;

namespace Stampeded.Panes;

/// <summary>
/// The dropdown beside the since-last-pass button: which earlier point the scope starts from.
/// The same three the menu bar offers, next to the control that reads them - the answer
/// depends on how the reader works, and a setting they have to go looking for is one they will
/// not know is theirs to make.
/// </summary>
static class PassBaselineFlyout
{
	public static void ShowFor(object? sender)
	{
		if (sender is not Control anchor || App.Workspace is not { } workspace)
			return;
		var menu = new MenuFlyout();
		var scopes = workspace.Scopes;
		var options = scopes.PassBaselineOptions;
		foreach (var option in options.Where(o => o.Kind != PassBaselineKind.Commit))
		{
			var kind = option.Kind;
			menu.Items.Add(Item(option.Header, option.Tip, option.Available, option.InUse, () => {
				scopes.UsePassBaseline(kind);
				scopes.EnterSinceLastPassAsync().HandleExceptions();
			}));
		}
		// With one earlier pass the three entries above already are the list.
		var history = scopes.PassHistory;
		if (history.Count > 1)
		{
			menu.Items.Add(new Separator());
			menu.Items.Add(new MenuItem { Header = "     Every head you read this at", IsEnabled = false });
			foreach (var pass in history)
			{
				string head = pass.Head;
				menu.Items.Add(Item(pass.Header, pass.Tip, pass.Available, pass.InUse, () => {
					if (scopes.UsePass(head))
						scopes.EnterSinceLastPassAsync().HandleExceptions();
				}));
			}
			menu.Items.Add(new Separator());
		}
		if (options.FirstOrDefault(o => o.Kind == PassBaselineKind.Commit) is { } commit)
		{
			menu.Items.Add(Item(commit.Header, commit.Tip, commit.Available, commit.InUse,
				() => PromptCommitAsync(anchor, workspace).HandleExceptions()));
		}
		menu.ShowAt(anchor);
	}

	static MenuItem Item(string header, string tip, bool available, bool inUse, Action choose)
	{
		var item = new MenuItem {
			// The mark says which point the scope will really start from, so a choice
			// that is not on offer here does not look like the one in force.
			Header = (inUse ? "\u2022  " : "     ") + header,
			IsEnabled = available,
		};
		ToolTip.SetTip(item, tip);
		ToolTip.SetShowOnDisabled(item, true);
		item.Click += (_, _) => choose();
		return item;
	}

	static async Task PromptCommitAsync(Control anchor, ReviewWorkspace workspace)
	{
		if (TopLevel.GetTopLevel(anchor) is not Window owner)
			return;
		string? reference = await new TextPromptWindow("Review Changes Since",
			"Git commit-ish to compare this review against:", "Review", "HEAD~1, main, abc123")
			.ShowDialog<string?>(owner);
		if (!string.IsNullOrWhiteSpace(reference)
			&& await workspace.Scopes.UsePassBaselineCommitAsync(reference))
		{
			await workspace.Scopes.EnterSinceLastPassAsync();
		}
	}
}
