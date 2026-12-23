using System.IO;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace WpfLcuCtrlLib;

public sealed class SftpFileTransferClient : IFileTransferClient
{
	private readonly Action<string>? _log;

	public SftpFileTransferClient(Action<string>? log = null)
	{
		_log = log;
	}

	public async Task<IFileTransferSession> ConnectAsync(
		string host,
		string user,
		string password,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(host);
		ArgumentException.ThrowIfNullOrWhiteSpace(user);
		ArgumentException.ThrowIfNullOrWhiteSpace(password);
		cancellationToken.ThrowIfCancellationRequested();
		_log?.Invoke($"SFTP connect to {host} started");

		var keyStream = new MemoryStream(Encoding.UTF8.GetBytes(password));
		SftpClient? client = null;
		try
		{
			var key = new PrivateKeyFile(keyStream);
			var connection = new ConnectionInfo(host, user,
				new PrivateKeyAuthenticationMethod(user, key));
			client = new SftpClient(connection);
			SftpClient connectingClient = client;
			await Task.Run(connectingClient.Connect);
			cancellationToken.ThrowIfCancellationRequested();
			_log?.Invoke($"SFTP connected to {host}");
			return new SftpFileTransferSession(client, keyStream, _log);
		}
		catch (Exception exception)
		{
			client?.Dispose();
			keyStream.Dispose();
			_log?.Invoke($"SFTP connection to {host} failed: {exception.Message}");
			if (exception is not OperationCanceledException)
				CommunicationLog.Error(_log, $"[ERROR] SFTP Host -> LCU({host}): connection failed ({exception.Message})");
			throw;
		}
	}

	private sealed class SftpFileTransferSession(
		SftpClient client,
		Stream keyStream,
		Action<string>? log) : IFileTransferSession
	{
		public Task CreateDirectoryAsync(string remoteDirectory, CancellationToken cancellationToken) =>
			RunLoggedAsync($"create directory {remoteDirectory}",
				() => EnsureDirectory(remoteDirectory), cancellationToken);

		public Task DeleteDirectoryAsync(string remoteDirectory, CancellationToken cancellationToken) =>
			RunLoggedAsync($"delete directory {remoteDirectory}",
				() => DeleteDirectory(remoteDirectory, cancellationToken), cancellationToken);

		public Task ClearStagingFilesAsync(IReadOnlyList<string> remoteFiles, CancellationToken cancellationToken) =>
			RunAsync(() =>
			{
				string[] files = StagingPaths.ValidateFiles(remoteFiles);
				foreach (string path in files)
				{
					cancellationToken.ThrowIfCancellationRequested();
					if (client.Exists(path))
						client.DeleteFile(path);
				}
				foreach (string path in StagingPaths.ParentDirectories(files))
				{
					cancellationToken.ThrowIfCancellationRequested();
					if (client.Exists(path) && !client.ListDirectory(path).Any(entry => entry.Name is not "." and not ".."))
						client.DeleteDirectory(path);
				}
			}, cancellationToken);

		public async Task<FileTransferResult> UploadFileAsync(
			string localFile,
			string remoteFile,
			CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			string remotePath = NormalizeRemotePath(remoteFile);
			log?.Invoke($"SFTP upload {localFile} -> {remotePath} started");
			try
			{
				await RunAsync(() =>
				{
					EnsureDirectory(RemoteDirectoryName(remotePath));
					using var input = System.IO.File.OpenRead(localFile);
					client.UploadFile(input, remotePath, canOverride: true);
				}, cancellationToken);
				var result = new FileTransferResult(localFile, remotePath, true, false);
				LogResult("upload", result);
				return result;
			}
			catch (Exception exception)
			{
				log?.Invoke($"SFTP upload {localFile} -> {remotePath} failed: {exception.Message}");
				if (exception is not OperationCanceledException)
					FileTransferLog.Failure(log, "SFTP", client.ConnectionInfo.Host, "upload", localFile, remotePath, exception.Message);
				throw;
			}
		}

		public async Task<IReadOnlyList<FileTransferResult>> UploadDirectoryAsync(
			string localDirectory,
			string remoteDirectory,
			CancellationToken cancellationToken)
		{
			log?.Invoke($"SFTP upload directory {localDirectory} -> {remoteDirectory} started");
			List<FileTransferResult> results = [];
			try
			{
				string localRoot = Path.GetFullPath(localDirectory);
				string remoteRoot = NormalizeRemotePath(remoteDirectory);
				await UploadDirectoryContentsAsync(localRoot, remoteRoot, results, cancellationToken);
				return results;
			}
			catch (Exception exception)
			{
				log?.Invoke($"SFTP upload directory {localDirectory} -> {remoteDirectory} failed: {exception.Message}");
				if (exception is not OperationCanceledException)
					FileTransferLog.Failure(log, "SFTP", client.ConnectionInfo.Host, "upload", localDirectory, remoteDirectory, exception.Message);
				throw;
			}
		}

		public async Task<IReadOnlyList<FileTransferResult>> DownloadFilesAsync(
			IReadOnlyList<FileTransferRequest> files,
			CancellationToken cancellationToken)
		{
			List<FileTransferResult> results = new(files.Count);
			foreach (FileTransferRequest file in files)
			{
				cancellationToken.ThrowIfCancellationRequested();
				string remotePath = NormalizeRemotePath(file.RemotePath);
				try
				{
					await RunAsync(() =>
					{
						string? directory = Path.GetDirectoryName(file.LocalPath);
						if (!string.IsNullOrEmpty(directory))
							Directory.CreateDirectory(directory);
						using var output = System.IO.File.Create(file.LocalPath);
						client.DownloadFile(remotePath, output);
					}, cancellationToken);
					results.Add(new(file.LocalPath, remotePath, true, false));
					LogResult("download", results[^1]);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					log?.Invoke($"SFTP download {remotePath} cancelled");
					throw;
				}
				catch (Exception exception)
				{
					log?.Invoke($"SFTP download {remotePath} failed: {exception.Message}");
					FileTransferLog.Failure(log, "SFTP", client.ConnectionInfo.Host, "download", file.LocalPath, remotePath, exception.Message);
					results.Add(new(file.LocalPath, remotePath, false, false));
				}
			}
			return results;
		}

		public Task DisconnectAsync(CancellationToken cancellationToken)
		{
			try
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (client.IsConnected)
				{
					client.Disconnect();
					log?.Invoke($"SFTP disconnected from {client.ConnectionInfo.Host}");
				}
				return Task.CompletedTask;
			}
			catch (Exception exception)
			{
				log?.Invoke($"SFTP disconnect from {client.ConnectionInfo.Host} failed: {exception.Message}");
				throw;
			}
			finally
			{
				client.Dispose();
				keyStream.Dispose();
			}
		}

		private async Task UploadDirectoryContentsAsync(
			string localDirectory,
			string remoteDirectory,
			List<FileTransferResult> results,
			CancellationToken cancellationToken)
		{
			await CreateDirectoryAsync(remoteDirectory, cancellationToken);
			foreach (string file in Directory.EnumerateFiles(localDirectory))
			{
				cancellationToken.ThrowIfCancellationRequested();
				string remoteFile = CombineRemotePath(remoteDirectory, Path.GetFileName(file));
				await UploadFileAsync(file, remoteFile, cancellationToken);
				results.Add(new(file, remoteFile, true, false));
			}
			foreach (string directory in Directory.EnumerateDirectories(localDirectory))
			{
				cancellationToken.ThrowIfCancellationRequested();
				await UploadDirectoryContentsAsync(directory,
					CombineRemotePath(remoteDirectory, Path.GetFileName(directory)), results, cancellationToken);
			}
		}

		private void EnsureDirectory(string remoteDirectory)
		{
			string path = NormalizeRemotePath(remoteDirectory);
			string current = path.StartsWith("/", StringComparison.Ordinal) ? "/" : "";
			foreach (string segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
			{
				current = current.Length == 0 ? segment : current.TrimEnd('/') + "/" + segment;
				if (!client.Exists(current))
					client.CreateDirectory(current);
			}
		}

		private void ClearDirectoryContents(string remoteDirectory, CancellationToken cancellationToken)
		{
			foreach (SftpFile entry in client.ListDirectory(remoteDirectory))
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (entry.Name is "." or "..")
					continue;
				if (string.IsNullOrEmpty(entry.Name) || entry.Name.IndexOfAny(['/', '\\']) >= 0)
					throw new IOException($"Invalid SFTP staging entry: {entry.Name}");
				if (entry.IsDirectory)
				{
					ClearDirectoryContents(entry.FullName, cancellationToken);
					client.DeleteDirectory(entry.FullName);
				}
				else
				{
					client.DeleteFile(entry.FullName);
				}
			}
		}

		private void DeleteDirectory(string remoteDirectory, CancellationToken cancellationToken)
		{
			string path = NormalizeRemotePath(remoteDirectory);
			if (!client.Exists(path))
				return;
			ClearDirectoryContents(path, cancellationToken);
			client.DeleteDirectory(path);
		}

		private async Task RunLoggedAsync(
			string operation,
			Action action,
			CancellationToken cancellationToken)
		{
			log?.Invoke($"SFTP {operation} started");
			try
			{
				await RunAsync(action, cancellationToken);
				log?.Invoke($"SFTP {operation} completed");
			}
			catch (Exception exception)
			{
				log?.Invoke($"SFTP {operation} failed: {exception.Message}");
				throw;
			}
		}

		private Task RunAsync(Action action, CancellationToken cancellationToken) =>
			Task.Run(() =>
			{
				cancellationToken.ThrowIfCancellationRequested();
				action();
				cancellationToken.ThrowIfCancellationRequested();
			});

		private static string NormalizeRemotePath(string path) =>
			path.Replace('\\', '/');

		private static string RemoteDirectoryName(string path)
		{
			int separator = path.LastIndexOf('/');
			return separator <= 0 ? "/" : path[..separator];
		}

		private static string CombineRemotePath(string directory, string name) =>
			directory.TrimEnd('/') + "/" + name;

		private void LogResult(string operation, FileTransferResult result,
			[System.Runtime.CompilerServices.CallerMemberName] string member = "",
			[System.Runtime.CompilerServices.CallerFilePath] string file = "",
			[System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
		{
			string outcome = result.IsSuccess ? "succeeded" : result.IsSkipped ? "skipped" : "failed";
			log?.Invoke($"SFTP {operation} {result.LocalPath} -> {result.RemotePath}: {outcome}");
			FileTransferLog.Result(log, "SFTP", client.ConnectionInfo.Host, operation, result, member, file, line);
		}
	}
}
