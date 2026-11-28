using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Security.Cryptography;
using AcIvllas.Protocol;

namespace AcIvllas.Launcher.Core;

public sealed class LauncherApiClient(HttpClient httpClient)
{
    public async Task<LoginResponse> LoginAsync(Uri baseAddress, string username, string password, CancellationToken ct = default)
    {
        ValidateBaseAddress(baseAddress);
        httpClient.BaseAddress = baseAddress;
        using var response = await httpClient.PostAsJsonAsync("v1/auth/login", new LoginRequest(username, password), ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<LoginResponse>(cancellationToken: ct)
            ?? throw new InvalidOperationException("Empty login response.");
    }

    public async Task<ChallengeResponse> RequestChallengeAsync(string accessToken, ChallengeRequest request, CancellationToken ct = default)
    {
        using var message = CreateAuthorizedRequest(HttpMethod.Post, "v1/security/challenge", accessToken);
        message.Content = JsonContent.Create(request);
        using var response = await httpClient.SendAsync(message, ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<ChallengeResponse>(cancellationToken: ct)
            ?? throw new InvalidOperationException("Empty challenge response.");
    }

    public async Task<ProofResponse> SubmitProofAsync(string accessToken, ProofRequest request, CancellationToken ct = default)
    {
        using var message = CreateAuthorizedRequest(HttpMethod.Post, "v1/security/proof", accessToken);
        message.Content = JsonContent.Create(request);
        using var response = await httpClient.SendAsync(message, ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<ProofResponse>(cancellationToken: ct)
            ?? throw new InvalidOperationException("Empty proof response.");
    }

    public async Task<ClientContentManifest> GetContentManifestAsync(string accessToken, CancellationToken ct = default)
    {
        using var message = CreateAuthorizedRequest(HttpMethod.Get, "v1/client/content", accessToken);
        using var response = await httpClient.SendAsync(message, ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<ClientContentManifest>(cancellationToken: ct)
            ?? throw new InvalidOperationException("Empty managed content manifest.");
    }

    public async Task DownloadVerifiedFileAsync(string accessToken, string relativeUrl, string destinationPath,
        string expectedSha256, long expectedSize, CancellationToken ct = default)
    {
        if (!relativeUrl.StartsWith("/v1/client/", StringComparison.Ordinal))
            throw new InvalidOperationException("Refusing a download URL outside the authenticated client content API.");
        using var message = CreateAuthorizedRequest(HttpMethod.Get, relativeUrl, accessToken);
        using var response = await httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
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
        using var response = await httpClient.SendAsync(message, ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<DeviceRegistrationResponse>(cancellationToken: ct)
            ?? throw new InvalidOperationException("Empty device registration response.");
    }

    public async Task ReportSecurityEventAsync(string accessToken, string eventType, object details, CancellationToken ct = default)
    {
        using var message = CreateAuthorizedRequest(HttpMethod.Post, "v1/security/events", accessToken);
        message.Content = JsonContent.Create(new { eventType, details });
        using var response = await httpClient.SendAsync(message, ct);
        await EnsureSuccessAsync(response, ct);
    }

    private HttpRequestMessage CreateAuthorizedRequest(HttpMethod method, string path, string accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new ArgumentException("Access token is required.", nameof(accessToken));

        var message = new HttpRequestMessage(method, path);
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
            HttpStatusCode.Unauthorized => "Invalid username or password.",
            HttpStatusCode.TooManyRequests => "Too many login attempts. Please wait and try again.",
            _ => $"API request failed: {(int)response.StatusCode} {response.ReasonPhrase}."
        };

        try
        {
            var apiError = await response.Content.ReadFromJsonAsync<ApiError>(cancellationToken: ct);
            if (!string.IsNullOrWhiteSpace(apiError?.Message))
                message = apiError.Message;
        }
        catch (JsonException)
        {
            // Keep the status-based message when the API response is not an ApiError JSON document.
        }

        throw new HttpRequestException(message, null, response.StatusCode);
    }
}
