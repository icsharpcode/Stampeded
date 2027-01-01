using NUnit.Framework;

using Stampeded.Core.Infra;

namespace Stampeded.Core.Tests;

public class PaneLayoutTests
{
	static readonly string[] Known = ["Explorer", "Comments", "Checks", "Log"];

	static PaneLayoutNode Panes(params string[] ids) => new(PaneLayoutKind.Panes) { Panes = ids, Active = ids[^1] };

	static PaneLayoutNode Split(params PaneLayoutNode[] children) => new(PaneLayoutKind.Split) { Children = children };

	static readonly PaneLayoutNode Documents = new(PaneLayoutKind.Documents);

	static PaneLayout? RoundTrip(PaneLayout layout) => PaneLayout.Parse(layout.ToJson(), Known);

	[Test]
	public void ALayoutSurvivesBeingWrittenAndRead()
	{
		var saved = new PaneLayout(Split(
			Panes("Explorer") with { Id = "FilesDock", Edge = "Left", Proportion = 0.25 },
			Split(Documents with { Panes = ["Checks"] }, Panes("Comments") with { Proportion = 0.3 }) with { Horizontal = true })) {
			Hidden = ["Log"],
		};

		var read = RoundTrip(saved)!;

		Assert.That(read.ToJson(), Is.EqualTo(saved.ToJson()));
	}

	[Test]
	public void APaneThatNoLongerExistsLeavesNoEmptyStrip()
	{
		var read = RoundTrip(new PaneLayout(Split(Panes("Map"), Documents)))!;

		Assert.That(read.Root.Kind, Is.EqualTo(PaneLayoutKind.Documents));
	}

	[Test]
	public void APaneIsPlacedOnlyOnce()
	{
		var read = RoundTrip(new PaneLayout(Split(Panes("Log", "Checks"), Documents, Panes("Log", "Comments"))) {
			Hidden = ["Checks"],
		})!;

		Assert.Multiple(() => {
			Assert.That(read.Root.Children[2].Panes, Is.EqualTo(new[] { "Comments" }));
			Assert.That(read.Hidden, Is.Empty);
		});
	}

	[Test]
	public void AnActivePaneThatIsNotThereFallsBackToTheFirst()
	{
		var read = RoundTrip(new PaneLayout(Split(Panes("Checks", "Log") with { Active = "Map" }, Documents)))!;

		Assert.That(read.Root.Children[0].Active, Is.EqualTo("Checks"));
	}

	[TestCase(null)]
	[TestCase("")]
	[TestCase("{\"Root\":{\"Kind\":\"Spl")]
	[TestCase("{}")]
	[TestCase("[]")]
	[TestCase("{\"Root\":{\"Kind\":\"Other\"}}")]
	[TestCase("{\"Root\":{\"Kind\":\"Panes\",\"Panes\":[\"Log\"]}}", Description = "nowhere for a diff to open")]
	public void WhatCannotBeAWindowIsNoLayout(string? json)
	{
		Assert.That(PaneLayout.Parse(json, Known), Is.Null);
	}

	[Test]
	public void ExplicitNullsAreReadAsNothing()
	{
		var read = PaneLayout.Parse(
			"{\"Root\":{\"Kind\":\"Split\",\"Children\":[null,{\"Kind\":\"Panes\",\"Panes\":null},{\"Kind\":\"Documents\"}]},\"Hidden\":null,\"Pinned\":null}",
			Known);

		Assert.That(read?.Root.Kind, Is.EqualTo(PaneLayoutKind.Documents));
	}
}
