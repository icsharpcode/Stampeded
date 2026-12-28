namespace Stampeded;

/// <summary>
/// Whether a line too long for the unified diff continues on the next row instead of running
/// off to the right, kept between sessions in the user data directory.
///
/// Which is right depends on what is being read: wrapped prose and long argument lists are
/// read without scrolling sideways, while code whose shape is in its indentation reads better
/// one row per line.
/// </summary>
public static class WordWrapPreference
{
	const string FileName = "word-wrap.txt";

	public static bool Enabled { get; private set; } = UserData.Read(FileName) == "on";

	/// <summary>Raised when the setting changes, for the editors already open.</summary>
	public static event Action? Changed;

	public static void Set(bool enabled)
	{
		if (Enabled == enabled)
			return;
		Enabled = enabled;
		UserData.Write(FileName, enabled ? "on" : "off");
		Changed?.Invoke();
	}
}
