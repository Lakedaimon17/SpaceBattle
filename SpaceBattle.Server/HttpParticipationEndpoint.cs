using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using static SpaceBattle.Server.ParticipationJson;

namespace SpaceBattle.Server;

public sealed class HttpParticipationEndpoint : IParticipationEndpoint
{
    private readonly LoopbackListener _listener = new();
    private readonly PostResponses _posts = new();

    public IParticipationApi Api { get; }
    public Uri Address => _listener.Address;

    public HttpParticipationEndpoint(IParticipationApi api)
    {
        Api = api;
        var app = _listener.App;
        MapWrite("/players", context => CredentialsAsync(context, Register));
        MapWrite("/sessions", context => CredentialsAsync(context, Login));

        Post("/programs", (_, player, body) => Upload(player, body));
        Get("/programs/latest", (_, player) => player.GetLatestProgram());
        Get("/programs/{id}", (c, player) => player.GetProgram(Id(c)));
        Post("/applications", (_, player, body) => Submit(player, body));
        Get("/applications", (_, player) => player.GetApplications());
        Get("/applications/{id}", (c, player) => player.GetApplication(Id(c)));
        Change("/applications/{id}/withdraw", (c, player) => player.WithdrawApplication(Id(c)));
        Change("/participation/stop", (_, player) => player.StopParticipation());
        Get("/proposals", (_, player) => player.GetProposals());
        Get("/proposals/{id}", (c, player) => player.GetProposal(Id(c)));
        Change("/proposals/{id}/confirm", (c, player) => player.ConfirmProposal(Id(c)));
        Change("/proposals/{id}/decline", (c, player) => player.DeclineProposal(Id(c)));
        Get("/games/{id}/result", (c, player) => player.GetResult(Id(c)));
        Get("/me/history", (_, player) => player.GetHistory());
        Get("/me/statistics", (_, player) => player.GetStatistics());
        Get("/ratings", (_, player) => player.GetRatingTable());
        app.MapFallback("{**path}", () => Missing());
    }

    public Task StartAsync() => _listener.StartAsync();
    public ValueTask DisposeAsync() => _listener.DisposeAsync();

    private static Guid Id(HttpContext context) =>
        Guid.TryParse((string?)context.GetRouteValue("id"), out var id) ? id : throw new ArgumentException();

    private static IResult Missing() => Error(404, "not_found");

    private static IResult Unauthorized(HttpContext context)
    {
        context.Response.Headers.WWWAuthenticate = "Bearer";
        return Error(401, "unauthorized");
    }

    private static IResult Handle(Func<IResult> operation)
    {
        try { return operation(); }
        catch (JsonException) { return Error(400, "invalid_request"); }
        catch (ArgumentException) { return Error(400, "invalid_request"); }
        catch (KeyNotFoundException) { return Missing(); }
        catch (DeclineForbiddenException) { return Error(403, "decline_forbidden"); }
        catch (UnauthorizedAccessException) { return Missing(); }
        catch (InvalidOperationException) { return Error(409, "conflict"); }
    }

    private IResult Register(HttpContext _, Credentials input) =>
        Reply(new { playerId = Api.Register(input.Login, input.Password) }, 201);

    private IResult Login(HttpContext context, Credentials input)
    {
        try
        {
            var session = Api.Login(input.Login, input.Password);
            return Reply(new { session.PlayerId, tokenType = "Bearer", session.AccessToken });
        }
        catch (UnauthorizedAccessException) { return Unauthorized(context); }
    }

    private static async Task<byte[]> BodyAsync(HttpContext context)
    {
        using var buffer = new MemoryStream();
        await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
        return buffer.ToArray();
    }

    private static async Task<IResult> CredentialsAsync(HttpContext context, Func<HttpContext, Credentials, IResult> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.HasJsonContentType()) return Error(400, "invalid_request");
        var body = await BodyAsync(context);
        return Handle(() => action(context, Parse<Credentials>(body)));
    }

    private void Get(string path, Func<HttpContext, IParticipant, object?> read) =>
        _listener.App.MapGet(path, (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            PlayerSession session;
            try { session = BearerSession.Read(context.Request, Api); }
            catch (UnauthorizedAccessException) { return Unauthorized(context); }
            return Handle(() => read(context, Api.For(session)) is { } value ? Reply(value) : Missing());
        });

    private void MapWrite(string path, Func<HttpContext, Task<IResult>> handler) =>
        _listener.App.MapPost(path, handler);

    private void Post(string path, Func<HttpContext, IParticipant, byte[], IResult> write) =>
        MapWrite(path, context => WriteAsync(context, write));

    private async Task<IResult> WriteAsync(HttpContext context, Func<HttpContext, IParticipant, byte[], IResult> write)
    {
        context.Response.Headers.CacheControl = "no-store";
        PlayerSession session;
        try { session = BearerSession.Read(context.Request, Api); }
        catch (UnauthorizedAccessException) { return Unauthorized(context); }

        var body = await BodyAsync(context);
        if (body.Length > 0 && !context.Request.HasJsonContentType()) return Error(400, "invalid_request");
        return _posts.Execute(session.PlayerId, context.Request, body,
            () => Handle(() => write(context, Api.For(session), body)));
    }

    private void Change(string path, Action<HttpContext, IParticipant> change) =>
        Post(path, (context, player, body) =>
        {
            if (body.Length != 0) return Error(400, "invalid_request");
            change(context, player);
            return Results.NoContent();
        });
}
