using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;
using Dock.Model.Mvvm;
using Dock.Model.Mvvm.Controls;

using Stampeded.Core.Infra;
using Stampeded.Documents;
using Stampeded.Panes;

namespace Stampeded.Docking;

/// <summary>
/// Builds the dock layout: the one the reader left, or the default. Panes are wired directly
/// here - this app has a small, closed set of panes and no plugin story, so no registry
/// indirection.
/// </summary>
public class StampededDockFactory : Factory
{
	const string FileName = "layout.json";
	const string FilesDock = "FilesDock";
	const string BottomDock = "BottomDock";

	/// <summary>What a review is read with. The hidden panes are for some repositories or some
	/// moments only, and each has a command that brings it up.</summary>
	static readonly PaneLayout Default = new(new PaneLayoutNode(PaneLayoutKind.Split) {
		Horizontal = true,
		Children = [
			new(PaneLayoutKind.Panes) {
				Id = FilesDock, Edge = nameof(Alignment.Left), Proportion = 0.2,
				Panes = ["Explorer", "Structure"], Active = "Explorer",
			},
			new(PaneLayoutKind.Split) {
				Children = [
					new(PaneLayoutKind.Documents) { Proportion = 0.72 },
					new(PaneLayoutKind.Panes) {
						Id = BottomDock, Edge = nameof(Alignment.Bottom), Proportion = 0.28,
						Panes = ["References", "Comments", "Commits", "History", "Checks", "Tests"], Active = "References",
					},
				],
			},
		],
	}) { Hidden = ["CallGraph", "MergeQueue", "Run", "Log"] };

	public DocumentDock Documents { get; } = new() { Id = "Documents", IsCollapsable = false };

	readonly Dictionary<string, Tool> panes;

	IRootDock? root;

	public StampededDockFactory(ReviewWorkspace workspace)
	{
		// What a pane dragged out of the window is put into. Without it the pane leaves its strip
		// for a window that is never made, and counts as shown.
		DefaultHostWindowLocator = () => new HostWindow();
		Documents.VisibleDockables = CreateList<IDockable>();
		panes = new Tool[] {
			new ExplorerPaneViewModel(workspace) { Id = "Explorer", Title = "Explorer" },
			new StructurePaneViewModel(workspace) { Id = "Structure", Title = "Structure" },
			new ReferencesPaneViewModel(workspace) { Id = "References", Title = "References" },
			new CallGraphPaneViewModel(workspace) { Id = "CallGraph", Title = "Call Graph" },
			new CommentsPaneViewModel(workspace) { Id = "Comments", Title = "Comments" },
			new CommitsPaneViewModel(workspace) { Id = "Commits", Title = "Commits" },
			new HistoryPaneViewModel(workspace) { Id = "History", Title = "History" },
			new ChecksPaneViewModel(workspace) { Id = "Checks", Title = "Checks" },
			new MergeQueuePaneViewModel(workspace) { Id = "MergeQueue", Title = "Merge Queue" },
			new TestsPaneViewModel(workspace) { Id = "Tests", Title = "Tests" },
			new RunPaneViewModel(workspace) { Id = "Run", Title = "Run" },
			new LogPaneViewModel { Id = "Log", Title = "Log" },
		}.ToDictionary(p => p.Id!);
	}

	/// <summary>One of the panes, for the commands that live in the menu bar but do their work
	/// in a pane - running the tests, running the app. Null when this build has no such pane.</summary>
	public T? Pane<T>(string id) where T : Tool => panes.GetValueOrDefault(id) as T;

	/// <summary>Brings a tool pane up: put back where it belongs when it is not in the window,
	/// then activated and focused.</summary>
	public void ShowPane(string id)
	{
		if (!panes.TryGetValue(id, out var pane))
			return;
		if (!IsShown(pane))
			PutBack(pane);
		SetActiveDockable(pane);
		if (pane.Owner is IDock owner)
			SetFocusedDockable(owner, pane);
	}

	/// <summary>Adds a pane to the strip it belongs to. That strip leaves the window with the
	/// last pane in it, so it may have to be made again.</summary>
	void PutBack(Tool pane)
	{
		bool left = Default.Root.Children[0].Panes.Contains(pane.Id!);
		string homeId = left ? FilesDock : BottomDock;
		if (Strips(root).FirstOrDefault(d => d.Id == homeId) is { } home)
		{
			AddDockable(home, pane);
			return;
		}
		var made = new ToolDock {
			Id = homeId,
			Alignment = left ? Alignment.Left : Alignment.Bottom,
			VisibleDockables = CreateList<IDockable>(pane),
			ActiveDockable = pane,
		};
		SplitToDock(Documents, made, left ? DockOperation.Left : DockOperation.Bottom);
		double share = left ? 0.2 : 0.28;
		made.Proportion = share;
		Documents.Proportion = 1 - share;
	}

	bool IsShown(Tool pane)
	{
		return root is not null && (Holds(root) || IsPinned(pane) || (root.Windows ?? []).Any(w => Holds(w.Layout)));

		bool Holds(IDockable? dockable)
			=> dockable == pane || dockable is IDock { VisibleDockables: { } children } && children.Any(Holds);
	}

	bool IsPinned(Tool pane) => root is not null && IsDockablePinned(pane, root);

	static IEnumerable<IToolDock> Strips(IDockable? dockable) => dockable switch {
		IToolDock { VisibleDockables: not null } strip => [strip],
		IDock { VisibleDockables: { } children } => children.SelectMany(Strips),
		_ => [],
	};

	/// <summary>The window as the reader left it, or the default when that cannot be read.</summary>
	public IRootDock Open() => Build(PaneLayout.Parse(UserData.Read(FileName), panes.Keys) ?? Default);

	/// <summary>Divides the window the default way again, keeping what is open in it.</summary>
	public IRootDock Reset()
	{
		var windows = (root?.Windows ?? []).Select(w => (IDockable?)w.Layout).ToList();
		foreach (var strip in windows.SelectMany(Strips).ToList())
		{
			foreach (var pane in strip.VisibleDockables!.ToList())
				RemoveDockable(pane, collapse: true);
		}
		foreach (var other in windows.Append(root).SelectMany(DocumentDocks).Where(d => d != Documents).ToList())
		{
			foreach (var document in other.VisibleDockables!.ToList())
				MoveDockable(other, Documents, document, null);
		}
		return Build(Default);
	}

	IRootDock Build(PaneLayout layout)
	{
		Documents.Proportion = double.NaN;
		foreach (var pane in Documents.VisibleDockables!.OfType<Tool>().ToList())
			RemoveDockable(pane, collapse: false);
		root = CreateRootDock();
		root.Id = "Root";
		var main = Create(layout.Root);
		// A window holds a split, also when documents are all there is to show.
		if (main is not ProportionalDock)
			main = new ProportionalDock { VisibleDockables = CreateList(main) };
		root.VisibleDockables = CreateList(main);
		root.ActiveDockable = main;
		root.DefaultDockable = main;
		InitLayout(root);
		foreach (var (id, pane) in panes)
		{
			bool pinned = layout.Pinned.Contains(id);
			// In no list at all is a pane that was floating, or that is newer than the layout.
			if (!IsShown(pane) && (pinned || !layout.Hidden.Contains(id)))
				PutBack(pane);
			if (pinned)
				PinDockable(pane);
		}
		return root;
	}

	IDockable Create(PaneLayoutNode node)
	{
		double share = node.Proportion ?? double.NaN;
		switch (node.Kind)
		{
			case PaneLayoutKind.Documents:
				Documents.Proportion = share;
				foreach (string id in node.Panes)
					Documents.VisibleDockables!.Add(panes[id]);
				return Documents;
			case PaneLayoutKind.Panes:
				return new ToolDock {
					Id = node.Id ?? "",
					Alignment = Enum.TryParse(node.Edge, out Alignment edge) ? edge : Alignment.Unset,
					Proportion = share,
					VisibleDockables = CreateList<IDockable>([.. node.Panes.Select(id => panes[id])]),
					ActiveDockable = panes[node.Active!],
				};
			default:
				var children = CreateList<IDockable>();
				foreach (var child in node.Children)
				{
					if (children.Count > 0)
						children.Add(new ProportionalDockSplitter());
					children.Add(Create(child));
				}
				return new ProportionalDock {
					Orientation = node.Horizontal ? Orientation.Horizontal : Orientation.Vertical,
					Proportion = share,
					VisibleDockables = children,
				};
		}
	}

	/// <summary>Writes down how the window is divided, for the next one to open the same way.
	/// What is left empty by that - a second group of documents, a splitter - is dropped when
	/// it is read.</summary>
	// ponytail: a floating pane comes back in its strip; save the window's bounds and float it again if that is missed.
	public void Save()
	{
		if (root?.VisibleDockables?.FirstOrDefault() is not { } main || Describe(main) is not { } tree)
			return;
		UserData.Write(FileName, new PaneLayout(tree) {
			Pinned = [.. panes.Where(p => IsPinned(p.Value)).Select(p => p.Key)],
			Hidden = [.. panes.Where(p => !IsShown(p.Value)).Select(p => p.Key)],
		}.ToJson());
	}

	/// <summary>Closes the floating windows. Their panes are this workspace's, and the next
	/// one's layout has panes of its own.</summary>
	public void CloseWindows()
	{
		foreach (var window in (root?.Windows ?? []).ToList())
			RemoveWindow(window);
	}

	PaneLayoutNode? Describe(IDockable dockable)
	{
		double? share = double.IsNaN(dockable.Proportion) ? null : Math.Round(dockable.Proportion, 4);
		return dockable switch {
			_ when dockable == Documents => new(PaneLayoutKind.Documents) {
				Proportion = share,
				Panes = [.. Documents.VisibleDockables!.OfType<Tool>().Select(p => p.Id)],
			},
			IToolDock { VisibleDockables: { } shown } strip => new(PaneLayoutKind.Panes) {
				Id = strip.Id,
				Edge = strip.Alignment.ToString(),
				Proportion = share,
				Panes = [.. shown.Select(p => p.Id)],
				Active = strip.ActiveDockable?.Id,
			},
			IProportionalDock { VisibleDockables: { } children } split => new(PaneLayoutKind.Split) {
				Horizontal = split.Orientation == Orientation.Horizontal,
				Proportion = share,
				Children = [.. children.Select(Describe).OfType<PaneLayoutNode>()],
			},
			_ => null,
		};
	}

	static IEnumerable<IDocumentDock> DocumentDocks(IDockable? dockable) => dockable switch {
		IDocumentDock { VisibleDockables: not null } documents => [documents],
		IDock { VisibleDockables: { } children } => children.SelectMany(DocumentDocks),
		_ => [],
	};
}
