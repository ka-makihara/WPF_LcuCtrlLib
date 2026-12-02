using System.Collections.Concurrent;

namespace WpfLcuCtrlLib;

public sealed class SftpFallbackFileTransferClient(
	IFileTransferClient sftpClient,
	IFileTransferClient ftpClient,
	Func<string, CancellationToken, Task<(string Username, string Password)>> getFtpCredentialsAsync,
	Action<string>? log = null) : IFileTransferClient
{
	private readonly ConcurrentDictionary<string, (string Username, string Password)> _ftpFallbackCredentials =
		new(StringComparer.OrdinalIgnoreCase);

	public async Task<IFileTransferSession> ConnectAsync(
		string host,
		string user,
		string password,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(host);
		ArgumentException.ThrowIfNullOrWhiteSpace(user);
		ArgumentException.ThrowIfNullOrWhiteSpace(password);
		ArgumentNullException.ThrowIfNull(sftpClient);
		ArgumentNullException.ThrowIfNull(ftpClient);
		ArgumentNullException.ThrowIfNull(getFtpCredentialsAsync);
		cancellationToken.ThrowIfCancellationRequested();

		if (_ftpFallbackCredentials.TryGetValue(host, out var cachedCredentials))
			return await ConnectUsingCachedFtpAsync(host, cachedCredentials, cancellationToken);

		try
		{
			return await sftpClient.ConnectAsync(host, user, password, cancellationToken);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception sftpException)
		{
			log?.Invoke($"SFTP connection to {host} failed; trying FTP: {sftpException.Message}");
			try
			{
				var ftpCredentials = await getFtpCredentialsAsync(host, cancellationToken);
				if (string.IsNullOrWhiteSpace(ftpCredentials.Username)
					|| string.IsNullOrWhiteSpace(ftpCredentials.Password))
				{
					throw new InvalidOperationException("FTP fallback credentials are unavailable.");
				}

				IFileTransferSession session = await ftpClient.ConnectAsync(
					host, ftpCredentials.Username, ftpCredentials.Password, cancellationToken);
				_ftpFallbackCredentials.TryAdd(host, ftpCredentials);
				log?.Invoke($"FTP fallback connected to {host}");
				return session;
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ftpException)
			{
				log?.Invoke($"FTP fallback connection to {host} failed: {ftpException.Message}");
				throw new AggregateException(
					$"SFTP connection to {host} failed and FTP fallback connection also failed.",
					sftpException,
					ftpException);
			}
		}
	}

	private async Task<IFileTransferSession> ConnectUsingCachedFtpAsync(
		string host,
		(string Username, string Password) credentials,
		CancellationToken cancellationToken)
	{
		try
		{
			log?.Invoke($"Using FTP fallback for {host} after a previous SFTP connection failure");
			return await ftpClient.ConnectAsync(host, credentials.Username, credentials.Password, cancellationToken);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception exception)
		{
			_ftpFallbackCredentials.TryRemove(host, out _);
			log?.Invoke($"FTP fallback connection to {host} failed: {exception.Message}");
			throw;
		}
	}
}
