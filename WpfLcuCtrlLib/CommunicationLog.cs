using System.IO;
using System.Runtime.CompilerServices;

namespace WpfLcuCtrlLib;

public sealed record CommunicationLogSource(string Member, string File, int Line);

public static class CommunicationLog
{
	private static readonly AsyncLocal<CommunicationLogSource?> Current = new();

	// Callbacks must capture this before dispatching the message to another thread.
	public static CommunicationLogSource? CurrentSource => Current.Value;

	public static void Error(Action<string>? log, string message,
		[CallerMemberName] string member = "",
		[CallerFilePath] string file = "",
		[CallerLineNumber] int line = 0)
	{
		if (log == null)
			return;

		CommunicationLogSource? previous = Current.Value;
		Current.Value = new CommunicationLogSource(member, Path.GetFileName(file), line);
		try
		{
			log(message);
		}
		finally
		{
			Current.Value = previous;
		}
	}
}
