namespace WrapperApi.Biomatcha;

/// <summary>
/// The BioMATCHA version that new Modal jobs will run with, for GET /info. Modal's API can take a while
/// to start, so nobody waits for it: callers get the last known version, and an old one is refreshed in
/// the background. It is only asked when somebody calls, so that it can shut down in between.
/// </summary>
public class DeployedVersion(
    BiomatchaOptions options, IHttpClientFactory httpClients, IHostApplicationLifetime lifetime, ILogger<DeployedVersion> logger)
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    private readonly object _lock = new();
    private string? _version;
    private bool _refreshing;
    private DateTime _nextRefresh = DateTime.MinValue;

    /// <summary>The last known version. Null if it is not known yet or not reported.</summary>
    public string? Get()
    {
        lock (_lock)
        {
            if (options.ModalConfigured && !_refreshing && DateTime.UtcNow >= _nextRefresh)
            {
                _refreshing = true;
                _ = Task.Run(RefreshAsync);
            }
            return _version;
        }
    }

    private async Task RefreshAsync()
    {
        var (version, wait) = (_version, RetryAfter);
        try
        {
            var modal = new ModalClient(httpClients.CreateClient(ModalClient.HttpClientName), options);
            (version, wait) = (await modal.GetVersionAsync(lifetime.ApplicationStopping), MaxAge);
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested) { }
        catch (Exception ex)
        {
            var known = ex is ModalRefused or ModalUnavailable;
            logger.LogWarning(known ? null : ex, "Could not get the BioMATCHA version: {Error}", ex.Message);
        }
        finally
        {
            lock (_lock) (_version, _nextRefresh, _refreshing) = (version, DateTime.UtcNow + wait, false);
        }
    }
}
