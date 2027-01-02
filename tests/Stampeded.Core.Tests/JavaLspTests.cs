using NUnit.Framework;

using Stampeded.Core.Lsp;
using Stampeded.Core.Semantics;

namespace Stampeded.Core.Tests;

/// <summary>
/// Java through Eclipse JDT LS. The server is the real one, and the test is skipped where it
/// is not installed: what is worth knowing is whether this client and that server agree, and
/// a stand-in would only agree with whoever wrote it.
/// </summary>
public class JavaLspTests
{
	[Test]
	public async Task JdtlsSaysWhenItIsReadyAndThenResolvesACallAcrossFiles()
	{
		if (LanguageServers.Java() is not { } spec)
		{
			Assert.Ignore("no Java language server available");
			return;
		}
		string dir = NewTempDir();
		string cache = NewTempDir();
		LspConnection? connection = null;
		try
		{
			File.WriteAllText(Path.Combine(dir, "Greeting.java"), """
				public class Greeting {
					public static String greet(String name) {
						return "hi " + name;
					}
				}
				""");
			File.WriteAllText(Path.Combine(dir, "Main.java"), """
				public class Main {
					public static void main(String[] args) {
						System.out.println(Greeting.greet("world"));
					}
				}
				""");
			using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
			connection = await LspConnection.StartAsync(LanguageServers.JavaAt(spec, dir, cache), dir, timeout.Token);
			using var provider = new LspSemanticProvider(connection, dir, spec.Name, spec.AnnouncesReadiness);

			Assert.That(provider.State, Is.Not.EqualTo(SemanticState.SyntaxOnly));
			// Opening a file is what makes the server take a folder without a build file for a
			// project at all, and a review opens the files it shows.
			await provider.GetDocumentTextAsync("Main.java", timeout.Token);
			while (provider.State != SemanticState.Ready)
				await Task.Delay(200, timeout.Token);

			// greet in Greeting.greet("world").
			int position = (await provider.GetPositionAsync("Main.java", 3, 31, timeout.Token))!.Value;
			var symbol = await provider.GetSymbolAtAsync("Main.java", position, timeout.Token);
			Assert.That(symbol?.Name, Is.EqualTo("greet"));

			var definition = await provider.GetDefinitionAsync(symbol!, timeout.Token);
			Assert.That(definition, Is.Not.Null, "the call resolves to the method in the other file");
			Assert.That(Path.GetFileName(definition!.FilePath), Is.EqualTo("Greeting.java"));
			Assert.That(definition.Line, Is.EqualTo(2));

			var members = await provider.ListMemberDisplaysAsync("Greeting.java", timeout.Token);
			Assert.That(members, Has.Some.Contains("greet"));
		}
		finally
		{
			connection?.Dispose();
			LspConnection.WaitForGoodbyes();
			TempDirectory.Delete(dir);
			TempDirectory.Delete(cache);
		}
	}

	[Test]
	public void EachCheckoutGetsAnIndexOfItsOwnAndLosesItWithTheCheckout()
	{
		string cache = NewTempDir();
		string head = NewTempDir();
		string baseSide = NewTempDir();
		try
		{
			var spec = new LspServerSpec("jdtls", "jdtls", ["--jvm-arg=-Xmx1G"]);

			var atHead = LanguageServers.JavaAt(spec, head, cache);
			var atBase = LanguageServers.JavaAt(spec, baseSide, cache);

			Assert.That(atHead.Arguments.Take(2), Is.EqualTo(new[] { "--jvm-arg=-Xmx1G", "-data" }));
			string headData = atHead.Arguments[^1], baseData = atBase.Arguments[^1];
			Assert.That(headData, Is.Not.EqualTo(baseData), "two servers cannot share one");
			Assert.That(LanguageServers.JavaAt(spec, head, cache).Arguments[^1], Is.EqualTo(headData),
				"the same checkout finds its index again");

			Directory.Delete(baseSide, recursive: true);
			LanguageServers.JavaAt(spec, head, cache);

			Assert.That(Directory.Exists(baseData), Is.False, "the checkout is gone, so its index goes");
			Assert.That(Directory.Exists(headData), Is.True);
		}
		finally
		{
			TempDirectory.Delete(cache);
			TempDirectory.Delete(head);
			TempDirectory.Delete(baseSide);
		}
	}

	static string NewTempDir()
	{
		string dir = Path.Combine(Path.GetTempPath(), "stampeded-java-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		return dir;
	}
}
