using System.Net.Http.Headers;
using System.Net.Http.Json;
using AcIvllas.Protocol;

namespace AcIvllas.Launcher.Core;

public sealed class LauncherApiClient(HttpClient httpClient)
{
    public async Task<LoginResponse> LoginAsync(Uri baseAddress, string username, string password, CancellationToken ct = default)
    {
        httpClient.BaseAddress = baseAddress;
        using var response = await httpClient.PostAsJsonAsync("v1/auth/login", new LoginRequest(username, password), ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<LoginResponse>(cancellationToken: ct)
            ?? throw new InvalidOperationException("Empty login response.");
    }

    public async Task<ChallengeResponse> RequestChallengeAsync(string accessToken, ChallengeRequest request, CancellationToken ct = default)
    {
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await httpClient.PostAsJsonAsync("v1/security/challenge", request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ChallengeResponse>(cancellationToken: ct)
            ?? throw new InvalidOperationException("Empty challenge response.");
    }

    public async Task<ProofResponse> SubmitProofAsync(string accessToken, ProofRequest request, CancellationToken ct = default)
    {
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await httpClient.PostAsJsonAsync("v1/security/proof", request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ProofResponse>(cancellationToken: ct)
            ?? throw new InvalidOperationException("Empty proof response.");
    }
}
