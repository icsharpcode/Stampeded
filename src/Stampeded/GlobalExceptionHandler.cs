using System.Diagnostics;

using Stampeded.Core.Infra;

namespace Stampeded;

/// <summary>
/// Central sink for exceptions escaping fire-and-forget tasks and event handlers.
/// </summary>
public static class GlobalExceptionHandler
{
	public static void Show(Exception exception)
	{
		Trace.TraceError("Unhandled exception: {0}", exception);
		// The Log pane is where a user looks when a command did nothing. Tracing alone left a
		// failed command indistinguishable from one that found nothing to do: no status, no
		// log line, the pane sitting at whatever it last said.
		CliLog.WriteException("error", "Unhandled exception", exception);
		// And where the reader is looking. The log has the detail, but nobody opens it for a
		// command that appeared to do nothing. A status line and not a dialog: a refresh that
		// fails every few seconds while the network is away must not stack windows.
		string reason = exception is ToolFailedException tool ? ExternalTool.Explain(tool) : exception.Message;
		Avalonia.Threading.Dispatcher.UIThread.Post(
			() => App.Workspace?.PostStatus($"Failed: {reason} (the Log pane has the details)"));
		if (Debugger.IsAttached)
			Debugger.Break();
	}
}
