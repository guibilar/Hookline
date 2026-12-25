using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using Hookline.Core;
using Hookline.Core.Data;
using Hookline.Core.Security;
using Microsoft.Extensions.Options;
using Npgsql;
using OpenTelemetry.Trace;

namespace Hookline.Api;

public sealed record TenantInput(string? Name);
public sealed record EventInput(string? Type, JsonElement Payload);
public sealed record RotateInput(double? OverlapHours);
public sealed record ReplayInput(DateTimeOffset? From, DateTimeOffset? To, bool IncludeSucceeded = false);

public sealed partial class Program
{
    private const string TenantItem = "tenant";
    private const int MaxRequestBytes = 256 * 1024;

    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = MaxRequestBytes);
        builder.Services.AddHooklineCore(builder.Configuration);
        builder.Services.AddHooklineTelemetry("hookline-api", t => t.AddAspNetCoreInstrumentation(o =>
            o.Filter = context => context.Request.Path.StartsWithSegments("/v1")));
        builder.Services.AddSingleton<Store>();
        builder.Services.AddProblemDetails();
        builder.Services.AddOpenApi();

        var app = builder.Build();
        await app.Services.GetRequiredService<Migrator>().RunAsync();

        app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            // 503 tells the sender that the same request can work later: the database is down, or has no free connection.
            StatusCodeSelector = e => e is NpgsqlException { IsTransient: true } ? 503 : 500,
        });
        app.UseStatusCodePages();
        app.Use((http, next) =>
        {
            var headers = http.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            // Angular adds the styles of its components to the page, so inline styles are necessary.
            headers.ContentSecurityPolicy = "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; "
                + "object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";
            // Some answers contain a secret.
            if (http.Request.Path.StartsWithSegments("/v1") || http.Request.Path.StartsWithSegments("/admin")) headers.CacheControl = "no-store";
            return next(http);
        });
        app.UseDefaultFiles();
        app.UseStaticFiles(new StaticFileOptions
        {
            // The names of the scripts and styles change with each build. The page has these names, so it must be new.
            OnPrepareResponse = file => file.Context.Response.Headers.CacheControl =
                file.File.Name.EndsWith(".js") || file.File.Name.EndsWith(".css") ? "public, max-age=31536000, immutable" : "no-cache",
        });
        app.MapOpenApi();
        app.MapGet("/health", async (NpgsqlDataSource db) =>
        {
            try
            {
                await using var command = db.CreateCommand("select 1");
                await command.ExecuteScalarAsync();
                return Results.Ok(new { status = "ok" });
            }
            catch (NpgsqlException)
            {
                return Results.Problem("The database does not answer.", statusCode: 503);
            }
        });
        MapAdmin(app);
        MapV1(app);
        await app.RunAsync();
    }

    private static void MapAdmin(WebApplication app) =>
        app.MapPost("/admin/tenants", async (TenantInput input, HttpContext http, Store store, IOptions<HooklineOptions> options) =>
        {
            var expected = options.Value.AdminKey;
            var actual = http.Request.Headers["X-Admin-Key"].ToString();
            if (expected.Length == 0 || !CryptographicOperations.FixedTimeEquals(
                    SHA256.HashData(Encoding.UTF8.GetBytes(actual)), SHA256.HashData(Encoding.UTF8.GetBytes(expected))))
                return Results.Unauthorized();
            return string.IsNullOrWhiteSpace(input.Name) || !IsText(input.Name, 200)
                ? Problem("name", "Use 1 to 200 characters, without control characters.")
                : Results.Created((string?)null, await store.CreateTenantAsync(input.Name.Trim()));
        });

    private static void MapV1(WebApplication app)
    {
        var api = app.MapGroup("/v1").AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var header = http.Request.Headers.Authorization.ToString();
            var tenant = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? await http.RequestServices.GetRequiredService<Store>().FindTenantAsync(header[7..].Trim())
                : null;
            if (tenant is null) return Results.Unauthorized();
            http.Items[TenantItem] = tenant.Value;
            return await next(context);
        });

        api.MapPost("/events", async (EventInput input, HttpContext http, Store store) =>
        {
            if (input.Type is null || !EventType().IsMatch(input.Type))
                return Problem("type", "Use 1 to 100 letters, digits, dots, hyphens or underscores.");
            if (input.Payload.ValueKind == JsonValueKind.Undefined) return Problem("payload", "The payload is required.");
            // The JSON reader accepts bytes in a string that are not UTF-8, but the receivers cannot read them.
            if (!Utf8.IsValid(JsonMarshal.GetRawUtf8Value(input.Payload))) return Problem("payload", "The payload must be UTF-8.");
            var key = http.Request.Headers["Idempotency-Key"].ToString();
            if (key.Length > 200) return Problem("Idempotency-Key", "The key can have 200 characters at most.");

            var (outcome, id) = await store.AcceptEventAsync(Tenant(http), input.Type, input.Payload.GetRawText(),
                key.Length == 0 ? null : key, Activity.Current?.Id);
            if (outcome == AcceptOutcome.KeyConflict)
                return Results.Problem("This idempotency key belongs to an event with a different type or payload.", statusCode: 409);
            if (outcome == AcceptOutcome.Accepted) Telemetry.EventsAccepted.Add(1);
            Activity.Current?.SetTag("hookline.event.id", id);
            return Results.Accepted($"/v1/events/{id}", new { id, duplicate = outcome == AcceptOutcome.Duplicate });
        });

        api.MapGet("/events/{id:guid}", async (Guid id, HttpContext http, Store store) =>
            await store.GetEventAsync(Tenant(http), id) is { } e ? Results.Ok(e) : Results.NotFound());

        api.MapGet("/endpoints", async (HttpContext http, Store store) => Results.Ok(await store.ListEndpointsAsync(Tenant(http))));

        api.MapPost("/endpoints", async (EndpointInput input, HttpContext http, Store store, AddressGuard guard, IOptions<HooklineOptions> o) =>
        {
            if (input.Url is null) return Problem("url", "The URL is required.");
            input = input with { Url = input.Url.Trim() };
            if (Check(input, guard) is { } problem) return problem;
            var created = await store.CreateEndpointAsync(Tenant(http), input, o.Value.DefaultMaxConcurrency);
            return Results.Created($"/v1/endpoints/{created.Endpoint.Id}", created);
        });

        api.MapPatch("/endpoints/{id:guid}", async (Guid id, EndpointInput input, HttpContext http, Store store, AddressGuard guard) =>
        {
            input = input with { Url = input.Url?.Trim() };
            return Check(input, guard) ?? (await store.UpdateEndpointAsync(Tenant(http), id, input) is { } e ? Results.Ok(e) : Results.NotFound());
        });

        api.MapPost("/endpoints/{id:guid}/rotate-secret", async (Guid id, RotateInput? input, HttpContext http, Store store) =>
        {
            var hours = input?.OverlapHours ?? 24;
            if (hours is not (>= 0 and <= 168)) return Problem("overlapHours", "Use 0 to 168 hours.");
            var secret = await store.RotateSecretAsync(Tenant(http), id, TimeSpan.FromHours(hours));
            return secret is null ? Results.NotFound() : Results.Ok(new { secret });
        });

        api.MapPost("/endpoints/{id:guid}/replay", async (Guid id, ReplayInput input, HttpContext http, Store store) =>
        {
            if (input.From is null || input.From >= input.To)
                return Problem("from", "Give a from time, and a later to time or none.");
            if ((await store.ListEndpointsAsync(Tenant(http), id)).Count == 0) return Results.NotFound();
            var count = await store.ReplayAsync(Tenant(http), null, id, input.From.Value.UtcDateTime, input.To?.UtcDateTime,
                input.IncludeSucceeded ? ["dead", "succeeded"] : ["dead"]);
            return Results.Accepted(null, new { count });
        });

        api.MapGet("/deliveries", async (HttpContext http, Store store, string? status, Guid? endpointId, Guid? before, int limit = 50) =>
            status is not (null or "pending" or "succeeded" or "dead")
                ? Problem("status", "Use pending, succeeded or dead.")
                : Results.Ok(await store.ListDeliveriesAsync(Tenant(http), status, endpointId, before, Math.Clamp(limit, 1, 200))));

        api.MapPost("/deliveries/{id:guid}/replay", async (Guid id, HttpContext http, Store store) =>
        {
            if (await store.ReplayAsync(Tenant(http), id, null, null, null, ["dead", "succeeded"]) == 1) return Results.Accepted();
            return await store.DeliveryExistsAsync(Tenant(http), id)
                ? Results.Problem("The delivery is already in the queue.", statusCode: 409)
                : Results.NotFound();
        });
    }

    // PostgreSQL text cannot contain the character 0, and no other control character has a use in these fields.
    private static bool IsText(string value, int length) => value.Length <= length && !value.Any(char.IsControl);

    private static IResult? Check(EndpointInput input, AddressGuard guard)
    {
        if (input.Url is not null && !IsText(input.Url, 2000)) return Problem("url", "Use 2000 characters at most, without control characters.");
        if (input.Description is not null && !IsText(input.Description, 200))
            return Problem("description", "Use 200 characters at most, without control characters.");
        if (input.Url is not null && guard.CheckUrl(input.Url) is { } problem) return Problem("url", problem);
        if (input.MaxConcurrency is < 1 or > 1000) return Problem("maxConcurrency", "Use 1 to 1000.");
        if (input.EventTypes is { } types && (types.Length is 0 or > 100 || types.Any(t => t is null || (t != "*" && !EventType().IsMatch(t)))))
            return Problem("eventTypes", "Give 1 to 100 event types, or '*' for all events.");
        return null;
    }

    private static Guid Tenant(HttpContext http) => (Guid)http.Items[TenantItem]!;

    private static IResult Problem(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,100}\z")]
    private static partial Regex EventType();
}
