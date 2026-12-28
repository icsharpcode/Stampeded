using CliWrap;
using CliWrap.Buffered;

namespace Stampeded.Core.Infra;

public class ToolFailedException : Exception
{
	public ToolFailedException(string tool, int exitCode, string stdErr)
		: this(tool, exitCode, stdErr, "", $"{tool} exited with code {exitCode}: {stdErr.Trim()}")
	{
	}

	public ToolFailedException(string tool, int exitCode, string stdErr, string stdOut)
		: this(tool, exitCode, stdErr, stdOut,
			$"{tool} exited with code {exitCode}: {(stdErr.Trim().Length > 0 ? stdErr : stdOut).Trim()}")
	{
	}

	protected ToolFailedException(string tool, int exitCode, string stdErr, string stdOut, string message)
		: base(message)
	{
		Tool = tool;
		ExitCode = exitCode;
		StdErr = stdErr;
		StdOut = stdOut;
	}

	public string Tool { get; }
	public int ExitCode { get; }
	public string StdErr { get; }
	public string StdOut { get; }

	/// <summary>What the reader can do about the failure, when whoever ran the command knows
	/// something its output does not say. <see cref="ExternalTool.Explain"/> puts it after
	/// the reason, so it reaches every status line the failure does.</summary>
	public string? Advice { get; init; }
}

/// <summary>
/// An operation this tool refuses to perform, as opposed to one a CLI rejected.
///
/// It IS a <see cref="ToolFailedException"/>, because every caller means the same thing by
/// both: it did not happen, and the message says why. Left as a type of its own, a refusal
/// walked past the catch clause written for the failure next to it and reached the reader as
/// a crash dialog - which is what a fork on Azure DevOps, or a worktree with uncommitted work
/// in it, did. A caller that wants to tell them apart still can, by catching this first.
/// </summary>
public sealed class RefusedException(string message)
	: ToolFailedException("stampeded", Refused, message, "", message)
{
	/// <summary>The exit code a refusal reports. No process ran, so it is not one of anyone's:
	/// -1 already means "the tool never started", and this is "the tool was never asked".</summary>
	public const int Refused = -2;
}

public static class ExternalTool
{
	/// <summary>
	/// Removes MSBuildLocator's process-wide variables from a child's environment.
	/// RegisterDefaults picks the SDK matching the HOST runtime and pins MSBUILD_EXE_PATH/
	/// MSBuildSDKsPath to it; a child dotnet whose global.json resolves a different SDK
	/// then gets foreign Sdks/targets forced onto it and fails its build or restore with
	/// no output at all. Children must resolve their own SDK.
	/// </summary>
	public static void StripMsBuildLocatorVariables(CliWrap.Builders.EnvironmentVariablesBuilder env)
	{
		env.Set("MSBUILD_EXE_PATH", null);
		env.Set("MSBuildSDKsPath", null);
		env.Set("MSBuildExtensionsPath", null);
	}

	/// <summary>Runs a CLI tool, throwing <see cref="ToolFailedException"/> (with stderr) on a
	/// non-zero exit; returns stdout. Cancellation kills the process tree (CliWrap).</summary>
	public static async Task<string> RunAsync(
		string exe, IReadOnlyList<string> args, string workingDir, CancellationToken ct = default,
		IReadOnlyDictionary<string, string>? env = null, IReadOnlyList<int>? okExitCodes = null,
		bool logCommand = true)
	{
		var watch = System.Diagnostics.Stopwatch.StartNew();
		CliWrap.Buffered.BufferedCommandResult result;
		try
		{
			// On the thread pool, never on the caller's thread. Starting a process ends in asking
			// whether it has exited, which is a wait, and a wait on a UI thread pumps messages
			// through COM's modal loop - which takes a pending WM_SYSCOMMAND out of the queue
			// and drops it. A minimized window activated from the taskbar has its restore
			// command queued at exactly that moment, so a command started while handling the
			// activation left the window minimized however often its button was clicked.
			result = await Task.Run(async () => await CliWrap.Cli.Wrap(exe)
				.WithArguments(args)
				.WithWorkingDirectory(workingDir)
				.WithEnvironmentVariables(builder => {
					StripMsBuildLocatorVariables(builder);
					foreach (var (key, value) in env ?? System.Collections.Immutable.ImmutableDictionary<string, string>.Empty)
						builder.Set(key, value);
				})
				.WithValidation(CommandResultValidation.None)
				.ExecuteBufferedAsync(ct));
		}
		catch (OperationCanceledException)
		{
			// A command that was stopped leaves no exit code to log, and a log that goes quiet
			// after "started" reads as a hang.
			CliLog.Write(exe, $"{string.Join(' ', args)} -> cancelled after {watch.ElapsedMilliseconds} ms");
			throw;
		}
		catch (System.ComponentModel.Win32Exception)
		{
			// The tool is not installed, or not on this process's PATH. Every caller is written
			// to report a command that failed; one that never started would otherwise escape
			// as an exception nobody catches and leave a pane loading forever.
			CliLog.Write(exe, $"{string.Join(' ', args)} -> {exe} did not start");
			throw new ToolFailedException(exe, -1,
				$"{exe} is not installed, or not on PATH.");
		}
		string argsText = string.Join(' ', args);
		if (argsText.Length > 160)
			argsText = argsText[..160] + "...";
		bool failed = result.ExitCode != 0 && okExitCodes?.Contains(result.ExitCode) != true;
		// A code the caller takes for an answer - git config's "not set", a diff's "they differ" -
		// says so in the line. Bare, it reads as a failure to whoever is looking through the
		// log for the one that was, and the Log pane would paint it as one.
		if (logCommand)
			CliLog.Write(exe, $"{argsText} -> exit {result.ExitCode}"
				+ (result.ExitCode != 0 && !failed ? AcceptedExitNote : "")
				+ $" ({watch.ElapsedMilliseconds} ms)"
				+ (failed ? ": " + FailureReason(result.StandardError, result.StandardOutput) : ""));
		if (failed)
			throw new ToolFailedException(exe, result.ExitCode, result.StandardError, result.StandardOutput);
		return result.StandardOutput;
	}

	/// <summary>What follows the exit code in the log line of a command that ended with a
	/// non-zero code its caller accepts.</summary>
	public const string AcceptedExitNote = ", accepted";

	/// <summary>
	/// What to put in front of a reader when a command failed. The exception's own message
	/// carries the tool, the exit code and the whole of stderr, which is what the log wants
	/// and what a status line cannot hold: git says "fatal: ..." and then three more lines of
	/// advice, and all of it lands in one sentence somewhere it does not fit.
	/// </summary>
	public static string Explain(ToolFailedException failure)
	{
		string reason = FailureReason(failure.StdErr, failure.StdOut);
		string text = reason == "no output" ? failure.Message : reason;
		return failure.Advice is null ? text : $"{text} - {failure.Advice}";
	}

	/// <summary>
	/// The reason to put on a failed command's log line. Without it the log records only an
	/// exit code, which says that something failed but never what - and the tools already
	/// explain themselves in one line ("fatal: 'x' is already checked out at ...",
	/// "gh: Can not approve your own pull request (HTTP 422)"). Falls back to stdout, since
	/// not every tool reports failures on stderr.
	/// </summary>
	public static string FailureReason(string stdErr, string stdOut)
	{
		string reason = FirstMeaningfulLine(stdErr) ?? FirstMeaningfulLine(stdOut) ?? "no output";
		return reason.Length > 200 ? reason[..200] + "..." : reason;

		static string? FirstMeaningfulLine(string text)
			=> text.ReplaceLineEndings("\n").Split('\n')
				.Select(line => line.Trim())
				.FirstOrDefault(line => line.Length > 0);
	}
}
