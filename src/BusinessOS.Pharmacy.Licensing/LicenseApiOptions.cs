namespace BusinessOS.Pharmacy.Licensing;

public sealed class LicenseApiOptions
{
    public const string SectionName = "BusinessOS:Licensing";

    public string BaseUrl { get; init; } = "https://darmaltoon.com";
    public string ActivationPath { get; init; } = "/api/v1/license/activate";
    public string RefreshPath { get; init; } = "/api/v1/desktop/license/refresh";
    public string SessionLoginPath { get; init; } = "/api/v1/desktop/session/login";
    public string SessionRefreshPath { get; init; } = "/api/v1/desktop/session/refresh";
    public string SigningPublicKey { get; init; } = string.Empty;
    public bool EnableProtectedLanDenialFence { get; init; }
    // Setup-only opt-in until local sessions, write guards and installed acceptance are complete.
    public bool EnableStandaloneV2Setup { get; init; }
    // Separate development acceptance gate; neither flag is enabled in shipped configuration.
    public bool EnableStandaloneV2Operations { get; init; }
    public int TimeoutSeconds { get; init; } = 15;
    public int ClockRollbackToleranceMinutes { get; init; } = 10;
}
