using System.Collections.ObjectModel;

using CommunityToolkit.Mvvm.ComponentModel;

using Dock.Model.Mvvm.Controls;

using Stampeded.Core.PullRequests;
using Stampeded.Core.Infra;

namespace Stampeded.Panes;

public sealed partial class ChecksState : ObservableObject
{
	[ObservableProperty]
	string status = "Open a pull request to load its checks.";
}

public sealed record CheckRow(CheckRun Check)
{
	public string Icon => Check.Bucket switch {
		"pass" => "[ok]",
		"fail" => "[X] ",
		"pending" => "[..]",
		"skipping" => "[--]",
		_ => "[??]",
	};

	public string Display => $"{Icon} {Check.Name}{(string.IsNullOrEmpty(Check.Workflow) ? "" : $"  ({Check.Workflow})")}";
}

/// <summary>
/// CI check runs for the open PR's head; double-click a failed check to open its
/// failed-step log as a document.
/// </summary>
public class ChecksPaneViewModel : Tool
{
	readonly ReviewWorkspace workspace;
	/// <summary>Whose pull request it is - "GitHub", "Azure DevOps" - for the headers and
	/// tooltips that name the host.</summary>
	public string HostName => workspace.HostName;

	public ObservableCollection<CheckRow> Items { get; } = [];
	public ChecksState State { get; } = new();

	public ChecksPaneViewModel(ReviewWorkspace workspace)
	{
		this.workspace = workspace;
		workspace.ReviewChanged += () => LoadAsync().HandleExceptions();
		workspace.ChecksRefreshRequested += () => LoadAsync().HandleExceptions();
	}

	public async Task LoadAsync()
	{
		// Gathered and swapped in at the end: this runs again on every event that says the
		// review changed, and a clear before the awaits lets two runs both fill the list.
		var rows = new List<CheckRow>();
		if (workspace.CurrentPr is not { } pr)
		{
			Items.Replace(rows);
			State.Status = "Open a pull request to load its checks.";
			return;
		}
		State.Status = $"Loading checks for #{pr.Number}...";
		try
		{
			var checks = await workspace.Host.GetChecksAsync(pr.Number);
			workspace.SetChecks(checks);
			foreach (var check in checks.OrderBy(c => c.Bucket is "fail" or "cancel" ? 0 : c.Bucket == "pending" ? 1 : 2))
				rows.Add(new CheckRow(check));
			int failed = checks.Count(c => c.Bucket is "fail" or "cancel");
			int pending = checks.Count(c => c.Bucket == "pending");
			State.Status = failed > 0
				? $"{failed} of {checks.Count} check(s) failed - double-click one for its log."
				: pending > 0
					? $"{pending} of {checks.Count} check(s) still in progress."
					: $"{checks.Count} check(s), none failing.";
		}
		catch (ToolFailedException ex)
		{
			State.Status = ExternalTool.Explain(ex);
		}
		Items.Replace(rows);
	}

	public void Open(CheckRow row)
	{
		// A check the host cannot name a run for - one reported by something neither GitHub
		// Actions nor Azure Pipelines - has no log to fetch, and opens nothing.
		if (row.Check.RunId is not { } runId)
			return;
		State.Status = $"Fetching failed log of run {runId}...";
		OpenLogAsync(runId, row.Check.Name).HandleExceptions();
	}

	async Task OpenLogAsync(long runId, string name)
	{
		try
		{
			string log = await workspace.Host.GetFailedLogAsync(runId);
			if (string.IsNullOrWhiteSpace(log))
				log = "(no failed steps in this run)";
			workspace.OpenTextDocument($"cilog:{runId}", $"{name} (failed log)", log);
			State.Status = $"Opened failed log of run {runId}.";
		}
		catch (ToolFailedException ex)
		{
			State.Status = ExternalTool.Explain(ex);
		}
	}
}
