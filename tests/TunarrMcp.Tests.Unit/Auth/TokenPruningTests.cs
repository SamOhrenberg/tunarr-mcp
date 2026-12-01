using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using TunarrMcp.Server.Auth;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace TunarrMcp.Tests.Unit.Auth;

/// <summary>
/// TokenPruning against the real auth database, with tokens written straight through OpenIddict's managers. Each
/// token's subject names it, since reference ids are stored hashed.
/// </summary>
public sealed class TokenPruningTests(TestAppFactory factory) : IClassFixture<TestAppFactory>, IAsyncLifetime
{
    private readonly string _data = Directory.CreateTempSubdirectory("tunarr-mcp-prune-").FullName;
    private WebApplicationFactory<Program> _app = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        _app = factory.WithEmbeddedAuth(_data);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_data, recursive: true);
    }

    [Fact]
    public async Task Deletes_old_spent_tokens_and_their_authorization_but_keeps_live_and_recent_ones()
    {
        var now = DateTimeOffset.UtcNow;
        await using var scope = _app.Services.CreateAsyncScope();
        var tokens = scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>();
        var authorizations = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();

        var spent = await authorizations.CreateAsync(new OpenIddictAuthorizationDescriptor
        {
            CreationDate = now.AddDays(-20), Status = Statuses.Valid, Subject = "admin", Type = AuthorizationTypes.AdHoc,
        }, Ct);
        var spentId = await authorizations.GetIdAsync(spent, Ct);
        await Token("old expired", now.AddDays(-20), now.AddDays(-20).AddMinutes(15), Statuses.Valid, spentId);
        await Token("old redeemed", now.AddDays(-20), now.AddDays(10), Statuses.Redeemed, spentId);
        await Token("old but live", now.AddDays(-20), now.AddDays(10), Statuses.Valid);
        await Token("recent expired", now.AddDays(-2), now.AddDays(-2).AddMinutes(15), Statuses.Valid);

        var (prunedTokens, prunedAuthorizations) = await _app.Services.GetRequiredService<TokenPruning>().PruneAsync(Ct);

        Assert.Equal(2, prunedTokens);
        Assert.Equal(1, prunedAuthorizations);
        // A fresh scope, so the check reads the database rather than this scope's tracked entities.
        await using var after = _app.Services.CreateAsyncScope();
        var tokensAfter = after.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>();
        var left = new List<string?>();
        await foreach (var token in tokensAfter.ListAsync(count: null, offset: null, Ct))
            left.Add(await tokensAfter.GetSubjectAsync(token, Ct));
        Assert.Equal(["old but live", "recent expired"], left.Order());
        Assert.Null(await after.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>().FindByIdAsync(spentId!, Ct));

        async Task Token(string name, DateTimeOffset created, DateTimeOffset expires, string status, string? authorizationId = null) =>
            await tokens.CreateAsync(new OpenIddictTokenDescriptor
            {
                Subject = name, CreationDate = created, ExpirationDate = expires, Status = status,
                Type = TokenTypeIdentifiers.RefreshToken, AuthorizationId = authorizationId,
            }, Ct);
    }
}
