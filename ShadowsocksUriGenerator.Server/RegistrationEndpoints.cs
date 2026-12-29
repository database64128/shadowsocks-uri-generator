using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Server;

internal sealed record RegisterUserRequest(string? Username, string? RegistrationToken);
internal sealed record RegisteredUserResponse(int UserId, string AccessToken);
internal sealed record IssuedBotLinkResponse(string Token, DateTimeOffset ExpiresAt);
internal sealed record DeliverySecretResponse(string DeliverySecret);

internal sealed class RegistrationEndpoints(
    DbContextOptions<StorageContext> databaseOptions,
    ManagementCredentials credentials,
    ILogger<RegistrationEndpoints> logger)
{
    public async Task<IResult> Register(HttpContext context, RegisterUserRequest request, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var remote = context.Connection.RemoteIpAddress;
        if (!credentials.IsSecure(context))
        {
            logger.LogInformation("Rejected insecure user registration request from {RemoteAddress}.", remote);
            return Results.Unauthorized();
        }
        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.RegistrationToken))
        {
            logger.LogInformation("Rejected incomplete user registration request from {RemoteAddress}.", remote);
            return Results.BadRequest("A username and registration token are required.");
        }
        var result = await new RegistrationTokenStore(databaseOptions).RedeemRegistrationAsync(request.RegistrationToken, request.Username, cancellationToken: cancellationToken);
        if (result.Status == RegistrationTokenStatus.Success)
        {
            RequestLogContext.SetActor(context, result.UserId!.Value, request.Username);
            logger.LogInformation(
                "Registered user {Username} (user ID {UserId}) from {RemoteAddress}.",
                request.Username,
                result.UserId.Value,
                remote);
            return Results.Ok(new RegisteredUserResponse(result.UserId.Value, result.ManagementToken!));
        }

        logger.LogInformation("User registration request from {RemoteAddress} failed: {Status}.", remote, result.Status);
        return result.Status switch
        {
            RegistrationTokenStatus.InvalidToken or RegistrationTokenStatus.Expired => Results.Unauthorized(),
            RegistrationTokenStatus.InvalidUsername => Results.BadRequest("Invalid username."),
            RegistrationTokenStatus.UsernameTaken => Results.Conflict("Username already exists."),
            _ => throw new InvalidOperationException($"Unexpected registration result: {result.Status}."),
        };
    }

    public async Task<IResult> CreateBotLink(HttpContext context, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var remote = context.Connection.RemoteIpAddress;
        var bearer = credentials.GetBearerToken(context);
        if (bearer is null)
        {
            logger.LogInformation("Rejected unauthorized Telegram linking token request from {RemoteAddress}.", remote);
            return Results.Unauthorized();
        }
        var result = await new RegistrationTokenStore(databaseOptions).IssueBotLinkAuthorizedAsync(bearer, cancellationToken);
        if (result.Status == RegistrationTokenStatus.Success)
        {
            RequestLogContext.SetActor(context, result.UserId!.Value, result.UserName!);
            logger.LogInformation(
                "Issued Telegram linking token for {Username} (user ID {UserId}) from {RemoteAddress} (expires {ExpiresAt:O}).",
                result.UserName,
                result.UserId.Value,
                remote,
                result.Value!.ExpiresAt);
            return Results.Ok(new IssuedBotLinkResponse(result.Value.Token, result.Value.ExpiresAt));
        }

        logger.LogInformation("Rejected invalid Telegram linking token request from {RemoteAddress}: {Status}.", remote, result.Status);
        return result.Status switch
        {
            RegistrationTokenStatus.InvalidToken or RegistrationTokenStatus.UserNotFound => Results.Unauthorized(),
            _ => throw new InvalidOperationException($"Unexpected bot-link result: {result.Status}."),
        };
    }

    public async Task<IResult> GetDeliverySecret(HttpContext context, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var remote = context.Connection.RemoteIpAddress;
        var hash = credentials.GetTokenHash(context);
        if (hash is null)
            return Results.Unauthorized();
        var user = await new OwnedResourceDatabase(databaseOptions).ResolveBearerAsync(hash, cancellationToken);
        if (user is null)
            return Results.Unauthorized();

        RequestLogContext.SetActor(context, user.Id, user.Name);
        logger.LogInformation(
            "{Username} (user ID {UserId}) retrieved delivery secret from {RemoteAddress}.",
            user.Name,
            user.Id,
            remote);
        return Results.Ok(new DeliverySecretResponse(user.DeliverySecret));
    }

    public async Task<IResult> RotateDeliverySecret(HttpContext context, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var remote = context.Connection.RemoteIpAddress;
        var bearer = credentials.GetBearerToken(context);
        if (bearer is null)
        {
            logger.LogInformation("Rejected unauthorized delivery-secret rotation request from {RemoteAddress}.", remote);
            return Results.Unauthorized();
        }
        var result = await new RegistrationTokenStore(databaseOptions).RotateDeliverySecretAuthorizedAsync(bearer, cancellationToken);
        if (result.Status == RegistrationTokenStatus.Success)
        {
            RequestLogContext.SetActor(context, result.UserId!.Value, result.UserName!);
            logger.LogInformation(
                "{Username} (user ID {UserId}) rotated delivery secret from {RemoteAddress}.",
                result.UserName,
                result.UserId.Value,
                remote);
            return Results.Ok(new DeliverySecretResponse(result.DeliverySecret!));
        }

        logger.LogInformation("Rejected invalid delivery-secret rotation request from {RemoteAddress}: {Status}.", remote, result.Status);
        return result.Status switch
        {
            RegistrationTokenStatus.InvalidToken or RegistrationTokenStatus.UserNotFound => Results.Unauthorized(),
            _ => throw new InvalidOperationException($"Unexpected delivery-secret result: {result.Status}."),
        };
    }
}
