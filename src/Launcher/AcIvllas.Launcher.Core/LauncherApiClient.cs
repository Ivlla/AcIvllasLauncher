using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Security.Cryptography;
using AcIvllas.Protocol;

namespace AcIvllas.Launcher.Core;

public sealed class LauncherApiClient(HttpClient httpClient)
{
    private Uri? _baseAddress;
    private static readonly TimeSpan LoginTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(30);

    public static Uri NormalizeBaseAddress(string input)
    {
        var text = (input ?? string.Empty).Trim();
        if (text.Length == 0)
            throw new ArgumentException("Укажите адрес API.");
        // Allow "example.com:5000" / "localhost:5000" without a scheme.
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            var host = text.Split('/', '?', '#')[0].Split(':')[0];
            var local = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                        || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
            text = (local ? "http://" : "https://") + text;
        }
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
            throw new ArgumentException("Адрес API некорректен. Пример: https://api.example.com или http://localhost:5000");
        ValidateBaseAddress(uri);
        var builder = new UriBuilder(uri) { Query = string.Empty, Fragment = string.Empty };
        if (!builder.Path.EndsWith('/')) builder.Path += "/";
        return builder.Uri;
    }

    public async Task<LoginResponse> LoginAsync(Uri baseAddress, string username, string password, CancellationToken ct = default)
    {
        ValidateBaseAddress(baseAddress);
        var builder = new UriBuilder(baseAddress);
        if (!builder.Path.EndsWith('/')) builder.Path += "/";
        var address = builder.Uri;

        var response = await SendWithTimeoutAsync(
            token => httpClient.PostAsJsonAsync(new Uri(address, "v1/auth/login"),
                new LoginRequest(username, password), token),
            LoginTimeout, ct);
        using (response)
        {
            await EnsureSuccessAsync(response, ct);
            var login = await ReadJsonAsync<LoginResponse>(response, "Сервер вернул пустой ответ входа.", ct);
            if (string.IsNullOrWhiteSpace(login.AccessToken))
                throw new LauncherApiException("Сервер не выдал токен доступа.", response.StatusCode, "empty_token");
            _baseAddress = address; // only remember the address after a successful login
            return login;
        }
    }

    /// <summary>Sends a request with its own timeout and converts low-level network errors to readable ones.</summary>
    private static async Task<HttpResponseMessage> SendWithTimeoutAsync(
        Func<CancellationToken, Task<HttpResponseMessage>> send, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutSource.CancelAfter(timeout);
        try
        {
            return await send(timeoutSource.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new LauncherApiException($"Сервер не ответил за {(int)timeout.TotalSeconds} с. Проверьте адрес API и подключение.", null, "timeout");
        }
        catch (HttpRequestException ex) when (ex is not LauncherApiException)
        {
            throw new LauncherApiException(DescribeNetworkError(ex), ex.StatusCode, "network", ex);
        }
    }

    private static string DescribeNetworkError(HttpRequestException ex)
    {
        for (Exception? inner = ex; inner is not null; inner = inner.InnerException)
        {
            switch (inner)
            {
                case AuthenticationException:
                    return "Ошибка защищённого соединения (HTTPS/сертификат). Проверьте адрес и сертификат сервера.";
                case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData }:
                    return "Сервер не найден. Проверьте адрес API и интернет.";
                case SocketException { SocketErrorCode: SocketError.ConnectionRefused }:
                    return "Сервер отклонил соединение. Убедитесь, что API запущен и порт указан верно.";
                case SocketException { SocketErrorCode: SocketError.TimedOut }:
                    return "Время подключения к серверу истекло.";
            }
        }
        return "Не удалось подключиться к серверу: " + ex.Message;
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, string emptyMessage, CancellationToken ct) where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct)
                ?? throw new LauncherApiException(emptyMessage, response.StatusCode, "empty_response");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // HTML/proxy page or wrong content type: usually a wrong API address.
            throw new LauncherApiException("Сервер вернул не JSON. Скорее всего, указан неверный адрес API.", response.StatusCode, "bad_response", ex);
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage message, CancellationToken ct) =>
        await SendWithTimeoutAsync(token => client.SendAsync(message, token), ApiTimeout, ct);

    public async Task<ChallengeResponse> RequestChallengeAsync(string accessToken, ChallengeRequest request, CancellationToken ct = default)
    {
        using var message = CreateAuthorizedRequest(HttpMethod.Post, "v1/security/challenge", accessToken);
        message.Content = JsonContent.Create(request);
        using var response = await SendAsync(httpClient, message, ct);
        await EnsureSuccessAsync(response, ct);
        return await ReadJsonAsync<ChallengeResponse>(response, "Empty challenge response.", ct);
    }

    public async Task<ProofResponse> SubmitProofAsync(string accessToken, ProofRequest request, CancellationToken ct = default)
    {
        using var message = CreateAuthorizedRequest(HttpMethod.Post, "v1/security/proof", accessToken);
        message.Content = JsonContent.Create(request);
        using var response = await SendAsync(httpClient, message, ct);
        await EnsureSuccessAsync(response, ct);
        return await ReadJsonAsync<ProofResponse>(response, "Empty proof response.", ct);
    }

    public async Task<ClientContentManifest> GetContentManifestAsync(string accessToken, CancellationToken ct = default)
    {
        using var message = CreateAuthorizedRequest(HttpMethod.Get, "v1/client/content", accessToken);
        using var response = await SendAsync(httpClient, message, ct);
        await EnsureSuccessAsync(response, ct);
        return await ReadJsonAsync<ClientContentManifest>(response, "Empty managed content manifest.", ct);
    }

    public async Task DownloadVerifiedFileAsync(string accessToken, string relativeUrl, string destinationPath,
        string expectedSha256, long expectedSize, CancellationToken ct = default)
    {
        if (!relativeUrl.StartsWith("/v1/client/", StringComparison.Ordinal))
            throw new InvalidOperationException("Refusing a download URL outside the authenticated client content API.");
        using var message = CreateAuthorizedRequest(HttpMethod.Get, relativeUrl, accessToken);
        using var response = await SendWithTimeoutAsync(token => httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token), TimeSpan.FromMinutes(5), ct);
        await EnsureSuccessAsync(response, ct);
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        try
        {
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await input.CopyToAsync(output, ct);

            var info = new FileInfo(destinationPath);
            if (info.Length != expectedSize)
                throw new InvalidDataException("Downloaded content size does not match the server manifest.");
            await using var verify = File.OpenRead(destinationPath);
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(verify, ct)).ToLowerInvariant();
            if (!CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.ASCII.GetBytes(actual),
                    System.Text.Encoding.ASCII.GetBytes(expectedSha256.ToLowerInvariant())))
                throw new InvalidDataException("Downloaded content SHA-256 does not match the server manifest.");
        }
        catch
        {
            if (File.Exists(destinationPath)) File.Delete(destinationPath);
            throw;
        }
    }

    public async Task<DeviceRegistrationResponse> RegisterDeviceAsync(string accessToken, string fingerprintHash,
        string machineGuidHash, string volumeSerialHash, string? smbiosUuidHash, int signalCount, CancellationToken ct = default)
    {
        using var message = CreateAuthorizedRequest(HttpMethod.Post, "v1/security/device", accessToken);
        message.Content = JsonContent.Create(new { fingerprintHash, machineGuidHash, volumeSerialHash, smbiosUuidHash, signalCount });
        using var response = await SendAsync(httpClient, message, ct);
        await EnsureSuccessAsync(response, ct);
        return await ReadJsonAsync<DeviceRegistrationResponse>(response, "Empty device registration response.", ct);
    }

    public async Task ReportSecurityEventAsync(string accessToken, string eventType, object details, CancellationToken ct = default)
    {
        using var message = CreateAuthorizedRequest(HttpMethod.Post, "v1/security/events", accessToken);
        message.Content = JsonContent.Create(new { eventType, details });
        using var response = await SendAsync(httpClient, message, ct);
        await EnsureSuccessAsync(response, ct);
    }

private HttpRequestMessage CreateAuthorizedRequest(HttpMethod method, string path, string accessToken)
{
    if (string.IsNullOrWhiteSpace(accessToken))
        throw new ArgumentException("Access token is required.", nameof(accessToken));

    var baseAddress = _baseAddress
        ?? throw new InvalidOperationException("API address has not been configured. Login first.");

    var uri = new Uri(baseAddress, path.TrimStart('/'));

    var message = new HttpRequestMessage(method, uri);
    message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

    return message;
}

    private static void ValidateBaseAddress(Uri baseAddress)
    {
        ArgumentNullException.ThrowIfNull(baseAddress);
        if (!baseAddress.IsAbsoluteUri)
            throw new ArgumentException("API address must be an absolute URL.", nameof(baseAddress));

        var isLoopbackHttp = baseAddress.Scheme == Uri.UriSchemeHttp && IPAddress.TryParse(baseAddress.Host, out var address)
            && IPAddress.IsLoopback(address);
        var isLocalhostHttp = baseAddress.Scheme == Uri.UriSchemeHttp
            && string.Equals(baseAddress.Host, "localhost", StringComparison.OrdinalIgnoreCase);

        if (baseAddress.Scheme != Uri.UriSchemeHttps && !isLoopbackHttp && !isLocalhostHttp)
            throw new ArgumentException("Use HTTPS for remote API addresses. HTTP is allowed only for localhost.", nameof(baseAddress));
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

        var message = response.StatusCode switch
        {
            HttpStatusCode.BadRequest => "Сервер отклонил запрос (400). Проверьте введённые данные.",
            HttpStatusCode.Unauthorized => "Неверный логин или пароль, либо сессия истекла.",
            HttpStatusCode.Forbidden => "Доступ запрещён сервером.",
            HttpStatusCode.NotFound => "Адрес API не найден (404). Проверьте адрес сервера.",
            HttpStatusCode.TooManyRequests => "Слишком много попыток. Подождите минуту и повторите.",
            HttpStatusCode.ServiceUnavailable => "Сервер временно недоступен (503).",
            >= HttpStatusCode.InternalServerError => $"Ошибка сервера ({(int)response.StatusCode}).",
            _ => $"Запрос к API не удался: {(int)response.StatusCode} {response.ReasonPhrase}."
        };
        string? code = null;

        try
        {
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                // Server uses both { code, message } (ApiError) and { error } shapes.
                foreach (var property in doc.RootElement.EnumerateObject())
                {
                    if (property.NameEquals("code") || property.NameEquals("Code")) code = property.Value.GetString();
                    else if ((property.NameEquals("message") || property.NameEquals("Message") || property.NameEquals("error"))
                             && property.Value.ValueKind == JsonValueKind.String
                             && !string.IsNullOrWhiteSpace(property.Value.GetString()))
                        message = property.Value.GetString()!;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            // Empty body or non-JSON: keep the status-based message.
        }

        throw new LauncherApiException(message, response.StatusCode, code);
    }
}

public sealed class LauncherApiException : HttpRequestException
{
    public string? Code { get; }
    public LauncherApiException(string message, HttpStatusCode? statusCode, string? code, Exception? inner = null)
        : base(message, inner, statusCode) => Code = code;
}
