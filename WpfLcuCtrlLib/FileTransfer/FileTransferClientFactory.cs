using System.Collections.Concurrent;

namespace WpfLcuCtrlLib;

public static class FileTransferClientFactory
{
	public static IFileTransferClient Create(bool useSftp = true, Action<string>? log = null)
	{
		var ftpClient = new FluentFtpFileTransferClient(log);
		if (!useSftp)
			return ftpClient;

		var webApiClients = new ConcurrentDictionary<string, ILcuWebApiClient>(StringComparer.OrdinalIgnoreCase);
		return new SftpFallbackFileTransferClient(
			new SftpFileTransferClient(log),
			ftpClient,
			async (host, cancellationToken) =>
			{
				ILcuWebApiClient webApiClient = webApiClients.GetOrAdd(
					host, address => new HttpLcuWebApiClient(address, log: log));
				string response = await webApiClient.SendCommandAsync(FtpData.Command(), cancellationToken);
				if (string.IsNullOrWhiteSpace(response) || response == "Internal Server Error")
					throw new InvalidOperationException("LCU did not return FTP fallback credentials.");

				FtpData? account = FtpData.FromJson(response);
				if (account == null
					|| string.IsNullOrWhiteSpace(account.username)
					|| string.IsNullOrWhiteSpace(account.password))
				{
					throw new InvalidOperationException("LCU returned incomplete FTP fallback credentials.");
				}

				string password = FtpData.GetPasswd(account.username, account.password);
				if (string.IsNullOrWhiteSpace(password))
					throw new InvalidOperationException("LCU returned an empty FTP fallback password.");

				string username = account.username.Contains('\\')
					? account.username.Split('\\')[1]
					: account.username;
				return (username, password);
			},
			log);
	}
}
