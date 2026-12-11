using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace WpfLcuCtrlLib;

public sealed class HttpLcuWebApiClient : ILcuWebApiClient
{
	private static readonly HttpClient SharedHttpClient = new();
	private readonly HttpClient _httpClient;
	private readonly Uri _apiBaseUri;
	private readonly Action<string>? _log;

	public HttpLcuWebApiClient(
		string host,
		HttpClient? httpClient = null,
		Action<string>? log = null)
	{
		var handler = new SocketsHttpHandler
		{
			PooledConnectionLifetime = TimeSpan.FromSeconds(60) // サーバーのtimeout_keep_aliveより短く
		};
		_httpClient = httpClient ?? new HttpClient(handler);
		_apiBaseUri = new Uri($"http://{host}/LCUWeb/api/");
		_log = log;
	}

	public async Task<string> SendCommandAsync(
		string payload,
		CancellationToken cancellationToken)
	{
		Uri requestUri = new(_apiBaseUri, "lcuCommand");
		string apiName = GetApiName(payload);
		Stopwatch stopwatch = Stopwatch.StartNew();
		if (apiName == "unknown")
		{
			try
			{
				using JsonDocument unused = JsonDocument.Parse(payload);
			}
			catch (JsonException)
			{
				CommunicationLog.Error(_log, $"[ERROR] HTTP POST LCU({_apiBaseUri.Authority}): invalid JSON request");
			}
		}
		_log?.Invoke(
			$"HTTP POST {requestUri} API={apiName} started "
			+ $"(payload: {Encoding.UTF8.GetByteCount(payload)} bytes)");
		using var content = new StringContent(payload, Encoding.UTF8, "application/json");
		try
		{
			using var response = await _httpClient.PostAsync(requestUri, content, cancellationToken);
			string responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
			_log?.Invoke(
				$"HTTP POST {requestUri} API={apiName} completed: "
				+ $"{(int)response.StatusCode} {response.StatusCode}, "
				+ $"{Encoding.UTF8.GetByteCount(responseBody)} response bytes, {stopwatch.ElapsedMilliseconds} ms");
			if (apiName is "GetMCFile" or "PostMCFile")
			{
				if (response.IsSuccessStatusCode)
					LogMachineTransfer(payload, responseBody, apiName);
				else
					CommunicationLog.Error(_log, $"[ERROR] {apiName} LCU({_apiBaseUri.Authority}) <-> Machine: HTTP {(int)response.StatusCode}");
			}
			return responseBody;
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			_log?.Invoke(
				$"HTTP POST {requestUri} API={apiName} cancelled after {stopwatch.ElapsedMilliseconds} ms");
			throw;
		}
		catch (Exception exception)
		{
			_log?.Invoke(
				$"HTTP POST {requestUri} API={apiName} failed after "
				+ $"{stopwatch.ElapsedMilliseconds} ms: {exception.Message}");
			if (apiName is "GetMCFile" or "PostMCFile")
				CommunicationLog.Error(_log, $"[ERROR] {apiName} LCU({_apiBaseUri.Authority}) <-> Machine: request failed ({exception.Message})");
			throw;
		}
	}

	private void LogMachineTransfer(string payload, string responseBody, string apiName)
	{
		if (_log == null)
			return;

		try
		{
			using JsonDocument request = JsonDocument.Parse(payload);
			using JsonDocument response = JsonDocument.Parse(responseBody);
			JsonElement properties = Property(request.RootElement, "properties");
			string machine = StringProperty(properties, "machineName") ?? "(unknown)";
			string module = Property(properties, "moduleNo").ToString();
			JsonElement requested = Property(Property(properties, "ftp"), "data");
			JsonElement results = Property(Property(response.RootElement, "ftp"), "data");
			string target = $"LCU({_apiBaseUri.Authority}) <-> Machine({machine}, module {module})";
			if (requested.ValueKind != JsonValueKind.Array || results.ValueKind != JsonValueKind.Array ||
				requested.GetArrayLength() != results.GetArrayLength() || results.GetArrayLength() == 0)
			{
				CommunicationLog.Error(_log, $"[ERROR] {apiName} {target}: missing or mismatched transfer results");
				return;
			}

			for (int index = 0; index < results.GetArrayLength(); index++)
			{
				JsonElement item = results[index];
				JsonElement input = requested[index];
				string? responseMcPath = StringProperty(item, "mcPath");
				string? requestedMcPath = StringProperty(input, "mcPath");
				if (responseMcPath != null && !string.Equals(
					responseMcPath.Replace('\\', '/').TrimStart('/'),
					requestedMcPath?.Replace('\\', '/').TrimStart('/'), StringComparison.OrdinalIgnoreCase))
				{
					input = requested.EnumerateArray().FirstOrDefault(candidate => string.Equals(
						StringProperty(candidate, "mcPath")?.Replace('\\', '/').TrimStart('/'),
						responseMcPath.Replace('\\', '/').TrimStart('/'), StringComparison.OrdinalIgnoreCase));
				}
				string mcPath = responseMcPath ?? StringProperty(input, "mcPath") ?? "(unknown)";
				string lcuPath = StringProperty(item, "lcuPath") ?? StringProperty(input, "lcuPath") ?? "(unknown)";
				JsonElement code = Property(item, "errorCode");
				JsonElement message = Property(item, "errorMessage");
				bool success = code.ValueKind == JsonValueKind.String && code.GetString() == "" &&
					(apiName != "GetMCFile" ||
						(message.ValueKind == JsonValueKind.String && message.GetString() == "" &&
						 responseMcPath != null && StringProperty(item, "lcuPath") != null));
				string machineFile = $"Machine({machine}, module {module}):{mcPath}";
				string lcuFile = $"LCU({_apiBaseUri.Authority}):{lcuPath}";
				string route = apiName == "GetMCFile" ? $"{machineFile} -> {lcuFile}" : $"{lcuFile} -> {machineFile}";
				if (success)
					_log($"[INFO] {apiName} {route}: completed");
				else
				{
					string reason = code.ValueKind == JsonValueKind.String && code.GetString() == ""
						? "missing or invalid GetMCFile paths or errorMessage"
						: $"errorCode={code}";
					CommunicationLog.Error(_log, $"[ERROR] {apiName} {route}: failed ({reason})");
				}
			}
		}
		catch (JsonException)
		{
			CommunicationLog.Error(_log, $"[ERROR] {apiName} LCU({_apiBaseUri.Authority}) <-> Machine: invalid transfer response");
		}
	}

	private static JsonElement Property(JsonElement value, string name) =>
		value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement property)
			? property : default;

	private static string? StringProperty(JsonElement value, string name)
	{
		JsonElement property = Property(value, name);
		return property.ValueKind == JsonValueKind.String ? property.GetString() : null;
	}

	public async Task<string> GetAsync(
		string command,
		CancellationToken cancellationToken)
	{
		Uri requestUri = new(_apiBaseUri, command);
		string apiName = command;
		Stopwatch stopwatch = Stopwatch.StartNew();
		_log?.Invoke($"HTTP GET {requestUri} API={apiName} started");
		try
		{
			using var response = await _httpClient.GetAsync(
				requestUri,
				HttpCompletionOption.ResponseHeadersRead,
				cancellationToken);

			string responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
			_log?.Invoke(
				$"HTTP GET {requestUri} API={apiName} completed: "
				+ $"{(int)response.StatusCode} {response.StatusCode}, "
				+ $"{Encoding.UTF8.GetByteCount(responseBody)} response bytes, {stopwatch.ElapsedMilliseconds} ms");
			return responseBody;
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			_log?.Invoke(
				$"HTTP GET {requestUri} API={apiName} cancelled after {stopwatch.ElapsedMilliseconds} ms");
			throw;
		}
		catch (HttpRequestException exception)
		{
			Debug.WriteLine($"LCU WebAPI GET failed: {exception.Message}");
			_log?.Invoke(
				$"HTTP GET {requestUri} API={apiName} failed after "
				+ $"{stopwatch.ElapsedMilliseconds} ms: {exception.Message}");
			return "errorCode";
		}
	}

	private static string GetApiName(string payload)
	{
		JsonDocument document;
		try
		{
			document = JsonDocument.Parse(payload);
		}
		catch (JsonException)
		{
			return "unknown";
		}

		using (document)
		{
			if (document.RootElement.ValueKind == JsonValueKind.Object
				&& document.RootElement.TryGetProperty("cmd", out JsonElement command)
				&& command.ValueKind == JsonValueKind.String)
			{
				string? name = command.GetString();
				if (!string.IsNullOrWhiteSpace(name))
				{
					return name;
				}
			}
		}
		return "unknown";
	}
}
