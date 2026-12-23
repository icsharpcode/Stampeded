using CliWrap;

namespace Stampeded.Core.Testing;

/// <summary>
/// Runs `dotnet` test commands in the review worktree, streaming output, and collects
/// results from the .trx files the run produced.
/// </summary>
public sealed class TestService(string worktreePath)
{
	public async Task<(int ExitCode, IReadOnlyList<TestResult> Results)> RunAsync(
		string argsLine, Action<string> onOutputLine, CancellationToken ct, string? coverageOutput = null)
	{
		var started = DateTime.UtcNow.AddSeconds(-5);
		// ponytail: whitespace arg splitting, no quote handling; the args box is a
		// developer-facing escape hatch, upgrade if quoted paths ever matter.
		var dotnetArgs = argsLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
		// With coverage the whole test run is wrapped by dotnet-coverage (Microsoft's
		// dynamic engine): no project changes needed, cobertura comes out as a file.
		(string exe, string[] args) = coverageOutput is null
			? ("dotnet", dotnetArgs)
			: ("dotnet-coverage",
				["collect", "--output", coverageOutput, "--output-format", "cobertura", "--", "dotnet", .. dotnetArgs]);
		var command = Cli.Wrap(exe)
			.WithArguments(args)
			.WithWorkingDirectory(worktreePath)
			.WithEnvironmentVariables(env => {
				env.Set("OPENSSL_ENABLE_SHA1_SIGNATURES", "1");
				Stampeded.Core.Infra.ExternalTool.StripMsBuildLocatorVariables(env);
			})
			.WithValidation(CommandResultValidation.None)
			.WithStandardOutputPipe(PipeTarget.ToDelegate(onOutputLine))
			.WithStandardErrorPipe(PipeTarget.ToDelegate(onOutputLine));
		Stampeded.Core.Infra.CliLog.Write("dotnet", $"{argsLine} (test run started)");
		// Started on the thread pool for the reason ExternalTool.RunAsync gives.
		var result = await Task.Run(async () => await command.ExecuteAsync(ct));
		Stampeded.Core.Infra.CliLog.Write("dotnet", $"{argsLine} -> exit {result.ExitCode}");

		// A walk of a worktree that has just been built in, and a parse per result file: not
		// for the thread that asked, which is the UI's.
		var results = await Task.Run(() => {
			var found = new List<TestResult>();
			foreach (var trx in Directory.EnumerateFiles(worktreePath, "*.trx", SearchOption.AllDirectories))
			{
				ct.ThrowIfCancellationRequested();
				if (File.GetLastWriteTimeUtc(trx) < started)
					continue;
				try
				{
					found.AddRange(TrxParser.Parse(File.ReadAllText(trx)));
				}
				catch (System.Xml.XmlException)
				{
					// A truncated trx from an aborted run is not worth failing the collection.
				}
			}
			return found;
		}, ct);
		return (result.ExitCode, results);
	}

	/// <summary>Parses every .trx below a directory (e.g. downloaded CI artifacts).</summary>
	public static IReadOnlyList<TestResult> ParseDirectory(string directory)
	{
		var results = new List<TestResult>();
		foreach (var trx in Directory.EnumerateFiles(directory, "*.trx", SearchOption.AllDirectories))
		{
			try
			{
				results.AddRange(TrxParser.Parse(File.ReadAllText(trx)));
			}
			catch (System.Xml.XmlException)
			{
			}
		}
		return results;
	}
}
