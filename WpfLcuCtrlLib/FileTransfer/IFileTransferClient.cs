namespace WpfLcuCtrlLib;

public interface IFileTransferClient
{
	Task<IFileTransferSession> ConnectAsync(
		string host,
		string user,
		string password,
		CancellationToken cancellationToken);
}

public interface IFileTransferSession
{
	Task CreateDirectoryAsync(string remoteDirectory, CancellationToken cancellationToken);

	Task DeleteDirectoryAsync(string remoteDirectory, CancellationToken cancellationToken);

	Task ClearStagingFilesAsync(IReadOnlyList<string> remoteFiles, CancellationToken cancellationToken);

	Task<FileTransferResult> UploadFileAsync(
		string localFile,
		string remoteFile,
		CancellationToken cancellationToken);

	Task<IReadOnlyList<FileTransferResult>> UploadDirectoryAsync(
		string localDirectory,
		string remoteDirectory,
		CancellationToken cancellationToken);

	Task<IReadOnlyList<FileTransferResult>> DownloadFilesAsync(
		IReadOnlyList<FileTransferRequest> files,
		CancellationToken cancellationToken);

	Task DisconnectAsync(CancellationToken cancellationToken);
}

public sealed record FileTransferRequest(string LocalPath, string RemotePath);

public sealed record FileTransferResult(
	string LocalPath,
	string RemotePath,
	bool IsSuccess,
	bool IsSkipped);

internal static class StagingPaths
{
	public static string[] ValidateFiles(IReadOnlyList<string> paths)
	{
		ArgumentNullException.ThrowIfNull(paths);
		return paths.Select(path =>
		{
			string normalized = path.Replace('\\', '/');
			string[] parts = normalized.Split('/');
			if (parts.Length < 3 || parts[0] != "" || parts[1] != "MCFiles" ||
				parts.Skip(2).Any(part => part.Length == 0 || part is "." or ".." || part.Any(char.IsControl)))
				throw new ArgumentException($"Invalid staging file path: {path}", nameof(paths));
			return normalized;
		}).Distinct(StringComparer.Ordinal).ToArray();
	}

	public static string[] ParentDirectories(IEnumerable<string> paths) =>
		paths.SelectMany(path =>
		{
			List<string> parents = [];
			int index = path.LastIndexOf('/');
			while (index > "/MCFiles".Length)
			{
				parents.Add(path[..index]);
				index = path.LastIndexOf('/', index - 1);
			}
			return parents;
		}).Distinct(StringComparer.Ordinal).OrderByDescending(path => path.Count(c => c == '/')).ToArray();
}

internal static class FileTransferLog
{
	public static void Result(Action<string>? log, string protocol, string host, string operation, FileTransferResult result,
		[System.Runtime.CompilerServices.CallerMemberName] string member = "",
		[System.Runtime.CompilerServices.CallerFilePath] string file = "",
		[System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
	{
		string outcome = result.IsSuccess ? "completed" : result.IsSkipped ? "skipped" : "failed";
		string local = $"Host:{result.LocalPath}";
		string remote = $"LCU({host}):{result.RemotePath}";
		string route = operation == "upload" ? $"{local} -> {remote}" : $"{remote} -> {local}";
		if (result.IsSuccess || result.IsSkipped)
			log?.Invoke($"[INFO] {protocol} {route}: {outcome}");
		else
			CommunicationLog.Error(log, $"[ERROR] {protocol} {route}: {outcome}", member, file, line);
	}

	public static void Failure(Action<string>? log, string protocol, string host, string operation,
		string localPath, string remotePath, string reason,
		[System.Runtime.CompilerServices.CallerMemberName] string member = "",
		[System.Runtime.CompilerServices.CallerFilePath] string file = "",
		[System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
	{
		string local = $"Host:{localPath}";
		string remote = $"LCU({host}):{remotePath}";
		string route = operation == "upload" ? $"{local} -> {remote}" : $"{remote} -> {local}";
		CommunicationLog.Error(log, $"[ERROR] {protocol} {route}: failed ({reason})", member, file, line);
	}
}
