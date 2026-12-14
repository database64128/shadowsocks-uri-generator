using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Server;

internal sealed record RegisterUserRequest(string? Username, string? RegistrationToken);
internal sealed record RegisteredUserResponse(int UserId, string AccessToken);
internal sealed record IssuedBotLinkResponse(string Token, DateTimeOffset ExpiresAt);
internal sealed record DeliverySecretResponse(string DeliverySecret);

internal sealed class RegistrationEndpoints(DbContextOptions<StorageContext> databaseOptions, ManagementCredentials credentials)
{
    public async Task<IResult> Register(HttpContext context, RegisterUserRequest request, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!credentials.IsSecure(context))
            return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.RegistrationToken))
            return Results.BadRequest("A username and registration token are required.");
        var result = await new RegistrationTokenStore(databaseOptions).RedeemRegistrationAsync(request.RegistrationToken, request.Username, cancellationToken: cancellationToken);
        return result.Status switch
        {
            RegistrationTokenStatus.Success => Results.Ok(new RegisteredUserResponse(result.UserId!.Value, result.ManagementToken!)),
            RegistrationTokenStatus.InvalidToken or RegistrationTokenStatus.Expired => Results.Unauthorized(),
            RegistrationTokenStatus.InvalidUsername => Results.BadRequest("Invalid username."),
            RegistrationTokenStatus.UsernameTaken => Results.Conflict("Username already exists."),
            _ => throw new InvalidOperationException($"Unexpected registration result: {result.Status}."),
        };
    }

    public async Task<IResult> CreateBotLink(HttpContext context, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var bearer = credentials.GetBearerToken(context);
        if (bearer is null)
            return Results.Unauthorized();
        var result = await new RegistrationTokenStore(databaseOptions).IssueBotLinkAuthorizedAsync(bearer, cancellationToken);
        return result.Status switch
        {
            RegistrationTokenStatus.Success => Results.Ok(new IssuedBotLinkResponse(result.Value!.Token, result.Value.ExpiresAt)),
            RegistrationTokenStatus.InvalidToken or RegistrationTokenStatus.UserNotFound => Results.Unauthorized(),
            _ => throw new InvalidOperationException($"Unexpected bot-link result: {result.Status}."),
        };
    }

    public async Task<IResult> GetDeliverySecret(HttpContext context, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var hash = credentials.GetTokenHash(context);
        if (hash is null)
            return Results.Unauthorized();
        var user = await new OwnedResourceDatabase(databaseOptions).ResolveBearerAsync(hash, cancellationToken);
        return user is null ? Results.Unauthorized() : Results.Ok(new DeliverySecretResponse(user.DeliverySecret));
    }

    public async Task<IResult> RotateDeliverySecret(HttpContext context, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var bearer = credentials.GetBearerToken(context);
        if (bearer is null)
            return Results.Unauthorized();
        var result = await new RegistrationTokenStore(databaseOptions).RotateDeliverySecretAuthorizedAsync(bearer, cancellationToken);
        return result.Status switch
        {
            RegistrationTokenStatus.Success => Results.Ok(new DeliverySecretResponse(result.DeliverySecret!)),
            RegistrationTokenStatus.InvalidToken or RegistrationTokenStatus.UserNotFound => Results.Unauthorized(),
            _ => throw new InvalidOperationException($"Unexpected delivery-secret result: {result.Status}."),
        };
    }
}
