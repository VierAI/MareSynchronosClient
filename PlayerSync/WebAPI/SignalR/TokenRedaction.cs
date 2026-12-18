namespace MareSynchronos.WebAPI.SignalR;

/// <summary>
/// 1.15.6.440 (P1): redacts Bearer JWTs, OAuth tokens, secret keys and sensitive HTTP headers before logging
/// so no raw credential or prefix ever reaches any log level.
/// </summary>
public static class TokenRedaction
{
    public static string Redact(string? secret)
        => string.IsNullOrEmpty(secret) ? "<empty>" : $"<redacted len={secret.Length}>";

    public static bool IsSensitiveHeader(string? headerName)
    {
        if (string.IsNullOrEmpty(headerName)) return false;
        return string.Equals(headerName, "Authorization", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Cookie", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Set-Cookie", StringComparison.OrdinalIgnoreCase);
    }

    public static string RedactHeaderValue(string? headerName, string? value)
        => IsSensitiveHeader(headerName) ? Redact(value) : (value ?? string.Empty);
}
