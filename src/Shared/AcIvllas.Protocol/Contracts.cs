namespace AcIvllas.Protocol;

public sealed record LoginRequest(string Username, string Password);
public sealed record LoginResponse(string AccessToken, DateTimeOffset ExpiresAt);
public sealed record ChallengeRequest(string ClientVersion, string GameVersion, string ModVersion);
public sealed record ChallengeResponse(Guid ChallengeId, string Nonce, DateTimeOffset ExpiresAt);
public sealed record ProofRequest(Guid ChallengeId, string Nonce, string ClientVersion, string GameVersion, string ModVersion);
public sealed record ProofResponse(bool Accepted, string Status, DateTimeOffset ServerTime);
public sealed record ApiError(string Code, string Message);

public sealed record DeviceRegistrationResponse(bool Allowed, int LinkedAccounts, bool SharedDevice);
