using OpenIddict.Abstractions;

namespace TunarrMcp.Server.Auth;

/// <summary>
/// Deletes spent tokens and authorizations from the auth database. OpenIddict stores a row for every token it issues
/// (an access token every 15 minutes while Claude is connected, and a new refresh token each time it rolls), and
/// nothing removes them otherwise.
/// </summary>
/// <remarks>
/// Only rows older than <see cref="KeepFor"/> that are expired, redeemed, revoked or otherwise invalid go: a live
/// refresh token is never touched, and a redeemed one is kept long enough for OpenIddict to spot it being replayed.
/// This is what OpenIddict's Quartz job does, without the Quartz dependency.
/// </remarks>
internal sealed partial class TokenPruning(IServiceScopeFactory scopes, TimeProvider time, ILogger<TokenPruning> logger) : BackgroundService
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(14);
    private static readonly TimeSpan FirstRun = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Every = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstRun, time, stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(Every, time);
            do
            {
                try
                {
                    await PruneAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // A locked database or the like: try again next time rather than stop pruning for good.
                    Failed(logger, e);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One pass; returns how many tokens and authorizations were deleted.</summary>
    public async Task<(long Tokens, long Authorizations)> PruneAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var threshold = time.GetUtcNow() - KeepFor;

        // Tokens first: an authorization is only pruned once none of its tokens are valid.
        var tokens = await scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>()
            .PruneAsync(threshold, cancellationToken).ConfigureAwait(false);
        var authorizations = await scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>()
            .PruneAsync(threshold, cancellationToken).ConfigureAwait(false);

        if (tokens + authorizations > 0)
            Pruned(logger, tokens, authorizations);
        return (tokens, authorizations);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Pruned {Tokens} spent tokens and {Authorizations} authorizations")]
    private static partial void Pruned(ILogger logger, long tokens, long authorizations);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pruning spent tokens failed; will retry later")]
    private static partial void Failed(ILogger logger, Exception exception);
}
