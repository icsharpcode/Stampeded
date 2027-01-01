using System.Text.Json;
using System.Text.Json.Serialization;

namespace Stampeded.Core.Infra;

public enum PaneLayoutKind
{
	/// <summary>Divides its space among its children.</summary>
	Split,
	/// <summary>A strip of tabs, each of them a pane.</summary>
	Panes,
	/// <summary>Where the diffs and pages open. There is exactly one, and a pane can be a tab
	/// among them too.</summary>
	Documents,
}

/// <summary>One part of the window. Which properties mean something follows from the kind.</summary>
public sealed record PaneLayoutNode(PaneLayoutKind Kind)
{
	/// <summary>The share of the parent's space; null leaves it to the others.</summary>
	public double? Proportion { get; init; }

	/// <summary>A split's direction: side by side, or one above the other.</summary>
	public bool Horizontal { get; init; }

	public IReadOnlyList<PaneLayoutNode> Children { get; init; } = [];

	/// <summary>Names a strip that panes return to when they are shown again.</summary>
	public string? Id { get; init; }

	/// <summary>The window edge a strip belongs to, which is where its panes go when pinned.</summary>
	public string? Edge { get; init; }

	public IReadOnlyList<string> Panes { get; init; } = [];

	public string? Active { get; init; }
}

/// <summary>
/// How the window is divided and which panes are in it, in a form that can be written down.
/// A pane that is in neither the tree nor one of the lists was unknown when this was saved.
/// </summary>
public sealed record PaneLayout(PaneLayoutNode Root)
{
	/// <summary>Panes the reader closed, as opposed to ones that did not exist yet.</summary>
	public IReadOnlyList<string> Hidden { get; init; } = [];

	/// <summary>Panes folded away to the window's edge.</summary>
	public IReadOnlyList<string> Pinned { get; init; } = [];

	static readonly JsonSerializerOptions Options = new() {
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
		Converters = { new JsonStringEnumConverter() },
	};

	public string ToJson() => JsonSerializer.Serialize(this, Options);

	/// <summary>A saved layout, made fit to build a window from, or null when it cannot be:
	/// the file can be cut short, edited by hand, or come from a version with other panes.</summary>
	public static PaneLayout? Parse(string? json, IReadOnlyCollection<string> knownPanes)
	{
		if (string.IsNullOrWhiteSpace(json))
			return null;
		PaneLayout? layout;
		try
		{
			layout = JsonSerializer.Deserialize<PaneLayout>(json, Options);
		}
		catch (JsonException)
		{
			return null;
		}
		if (layout?.Root is null)
			return null;
		var left = new HashSet<string>(knownPanes, StringComparer.Ordinal);
		bool documents = false;
		var root = Clean(layout.Root);
		if (root is null || !documents)
			return null;
		return new PaneLayout(root) {
			Pinned = [.. (layout.Pinned ?? []).Where(left.Remove)],
			Hidden = [.. (layout.Hidden ?? []).Where(left.Remove)],
		};

		PaneLayoutNode? Clean(PaneLayoutNode? node)
		{
			switch (node?.Kind)
			{
				case PaneLayoutKind.Documents when !documents:
					documents = true;
					return node with { Proportion = Share(node), Panes = [.. (node.Panes ?? []).Where(left.Remove)], Children = [] };
				case PaneLayoutKind.Panes:
					List<string> panes = [.. (node.Panes ?? []).Where(left.Remove)];
					return panes.Count == 0 ? null : node with {
						Proportion = Share(node),
						Panes = panes,
						Children = [],
						Active = node.Active is { } active && panes.Contains(active) ? active : panes[0],
					};
				case PaneLayoutKind.Split:
					List<PaneLayoutNode> children = [.. (node.Children ?? []).Select(Clean).OfType<PaneLayoutNode>()];
					return children.Count switch {
						0 => null,
						// A split of one is only that one, in the space the split had.
						1 => children[0] with { Proportion = Share(node) },
						_ => node with { Proportion = Share(node), Children = children, Panes = [] },
					};
				default:
					return null;
			}
		}

		static double? Share(PaneLayoutNode node) => node.Proportion is > 0 and < 1 ? node.Proportion : null;
	}
}
