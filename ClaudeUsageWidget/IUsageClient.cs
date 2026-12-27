namespace ClaudeUsageWidgetProvider;

internal interface IUsageClient : IDisposable
{
    ServiceType AccountService { get; }
    string? AccountKey { get; }
    string CredentialPath { get; }
    string? LastError { get; }
    Task<UsageData?> GetUsageAsync(bool forceRefresh = false);
}
