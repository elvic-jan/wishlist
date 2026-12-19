using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.IdentityModel.Tokens;
using Wishlist.API;
using Wishlist.Application;
using Wishlist.Application.Interfaces;
using Wishlist.Application.Localization;
using Wishlist.Application.UseCases.Admin;
using Wishlist.Application.UseCases.Auth;
using Wishlist.Application.UseCases.GiftClaims;
using Wishlist.Domain.Exceptions;
using Wishlist.Application.UseCases.Groups;
using Wishlist.Application.UseCases.LegacyImport;
using Wishlist.API.Controllers;
using Wishlist.API.Middleware;
using Wishlist.Infrastructure;
using Wishlist.Infrastructure.Options;

var builder = WebApplication.CreateBuilder(args);

// Enums go out as names ("Reserved", "Bought"), which is what the web app compares against.
builder.Services.AddControllers()
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
builder.Services.AddSingleton<InviteCodeGuard>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<PasskeyCeremonyCookie>();
builder.Services.AddSingleton<ISpaTemplate, WebRootSpaTemplate>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ILanguageContext, RequestLanguage>();
builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(opts =>
    {
        opts.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"],
            ValidAudience = builder.Configuration["Jwt:Audience"],
            IssuerSigningKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(builder.Configuration["Jwt:Key"]!))
        };
    });

builder.Services.AddAuthorization();

if (!builder.Environment.IsDevelopment())
{
    // Deployed, TLS terminates at the platform ingress and the container sees
    // plain HTTP. Trust the ingress's forwarded scheme and client IP so
    // [RequireHttps] and the per-IP reset limit act on the real connection.
    // The proxy lists are cleared because ingress addresses are not fixed;
    // the container is reachable only through that ingress.
    builder.Services.Configure<ForwardedHeadersOptions>(opts =>
    {
        opts.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        opts.ForwardLimit = 1;
        opts.KnownIPNetworks.Clear();
        opts.KnownProxies.Clear();
    });
}

var app = builder.Build();

// Job mode: the same image runs a job and exits; no web server starts.
// - "--job reservations": the monthly scheduled run: reservations, then the
//   cleanup of Secret Santa drawings that ended or were cancelled a month ago.
// - "--job legacy-load --users <xlsx> --items <xlsx>": loads the old wishlist
//   site's export once (see infra/README.md).
// - "--job owner-access --email <email> [--name <name>]": creates the account if
//   needed and prints a sign-in (recovery) link for it (see infra/README.md).
// - "--job admin --email <email> [--remove]": grants (or removes) the site-wide
//   Admin role; put --remove last (see infra/README.md).
var job = app.Configuration["job"];
if (job is not null)
{
    await using var scope = app.Services.CreateAsyncScope();
    switch (job)
    {
        case "reservations":
            await scope.ServiceProvider.GetRequiredService<ProcessReservationsUseCase>().ExecuteAsync();
            try
            {
                var deleted = await scope.ServiceProvider.GetRequiredService<Wishlist.Application.UseCases.Drawings.CleanUpDrawingsUseCase>().ExecuteAsync();
                app.Logger.LogInformation("Drawing cleanup: {Deleted} drawings deleted.", deleted);
            }
            catch (Exception ex)
            {
                // The reservation work above stays done.
                app.Logger.LogError(ex, "Drawing cleanup failed.");
                Environment.ExitCode = 1;
            }
            break;
        case "legacy-load":
            var usersPath = app.Configuration["users"] ?? throw new InvalidOperationException("Pass --users <path to vl_users.xlsx>.");
            var itemsPath = app.Configuration["items"] ?? throw new InvalidOperationException("Pass --items <path to vl_items.xlsx>.");
            await scope.ServiceProvider.GetRequiredService<LoadLegacyDataUseCase>().ExecuteAsync(usersPath, itemsPath);
            break;
        case "owner-access":
            try
            {
                var access = await scope.ServiceProvider.GetRequiredService<OwnerAccessUseCase>()
                    .ExecuteAsync(app.Configuration["email"], app.Configuration["name"]);
                Console.WriteLine(access.Created
                    ? $"Created account {access.UserId} (no password, no circle)."
                    : $"Found account {access.UserId}; its details are unchanged.");
                Console.WriteLine($"Open this link before {access.ExpiresAtUtc:yyyy-MM-dd HH:mm} UTC to add a passkey or set a password. It works once:");
                Console.WriteLine(access.RecoveryUrl);
            }
            catch (DomainException ex)
            {
                Console.Error.WriteLine(ex.Message);
                Environment.ExitCode = 1;
            }
            break;
        case "admin":
            try
            {
                var remove = args.Contains("--remove");
                var admin = await scope.ServiceProvider.GetRequiredService<AdminRoleUseCase>()
                    .ExecuteAsync(app.Configuration["email"], remove);
                Console.WriteLine((admin.IsAdmin, admin.Changed) switch
                {
                    (true, true) => $"Account {admin.UserId} is now an admin. It takes effect within 15 minutes (or at the next sign-in).",
                    (true, false) => $"Account {admin.UserId} was already an admin; nothing changed.",
                    (false, true) => $"Account {admin.UserId} is no longer an admin. It takes effect within 15 minutes.",
                    (false, false) => $"Account {admin.UserId} wasn't an admin; nothing changed.",
                });
            }
            catch (DomainException ex)
            {
                Console.Error.WriteLine(ex.Message);
                Environment.ExitCode = 1;
            }
            break;
        default:
            throw new InvalidOperationException($"Unknown job \"{job}\". Jobs: \"reservations\", \"legacy-load\", \"owner-access\", \"admin\".");
    }
    return;
}

// First, so every response (static files, the page, API answers, errors) gets the headers.
app.UseMiddleware<SecurityHeadersMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}
else
{
    // No HTTPS redirection here: the ingress already redirects HTTP to HTTPS, and
    // the container only ever sees plain HTTP (health probes included), so the
    // middleware would find no HTTPS port and just log a warning on every start.
    app.UseForwardedHeaders();
}

app.UseMiddleware<ErrorHandlingMiddleware>();
// The SPA's web app manifest must be served as application/manifest+json;
// map it explicitly so static files never refuse the extension.
var contentTypes = new FileExtensionContentTypeProvider();
contentTypes.Mappings[".webmanifest"] = "application/manifest+json";
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = contentTypes,
    OnPrepareResponse = ctx =>
    {
        if (SpaPage.CacheControlFor(ctx.Context.Request.Path) is { } cacheControl)
            ctx.Context.Response.Headers.CacheControl = cacheControl;
    },
});

app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

// Liveness/readiness probe. Deliberately touches no database so probes neither
// depend on nor keep Postgres busy. Names the running version (set in the
// image by the deploy) so the deploy can check the new one is live, and on a
// test environment its label, which the SPA shows as a banner.
var environmentLabel = AppOptions.EnvironmentLabelFrom(app.Configuration);
app.MapGet("/healthz", (IConfiguration config) => Results.Ok(environmentLabel is null
    ? new { version = config["APP_VERSION"] ?? "dev", commit = config["APP_COMMIT"] ?? "dev" }
    : (object)new { version = config["APP_VERSION"] ?? "dev", commit = config["APP_COMMIT"] ?? "dev", environment = environmentLabel }))
    .AllowAnonymous();

// A test environment fills itself with test data once it's up (again after
// the deploy emptied its database). In the background, so startup isn't held up.
if (environmentLabel is not null)
{
    app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(() => TestDataSeeder.RunAsync(app.Services, app.Lifetime.ApplicationStopping)));
}

// Invite links get a personal link preview ("Jan invited you to Family…").
// Unknown, expired or rate-limited codes get the generic one, so a preview
// never confirms a guessed code. Personal, so never cached. In the inviter's
// language: the crawler that reads it has none of its own.
app.MapGet("/join/{code}", async (
    string code, HttpContext http, ISpaTemplate spa, InviteCodeGuard guard,
    CheckInvitationUseCase checkInvitation, IAppUrlProvider urls, CancellationToken ct) =>
{
    if (spa.Html is not { } html) return Results.NotFound();

    var invitation = await guard.TryAsync(http, () => checkInvitation.ExecuteAsync(code, ct));
    var preview = invitation is null
        ? null
        : new SpaPage.Preview(
            Texts.T(invitation.InviterLanguage, "{0} invited you to {1} on Kadoozle", invitation.InviterName, invitation.CircleName),
            Texts.T(invitation.InviterLanguage, "Join the circle to see each other's wishlists and coordinate gifts."));
    return SpaPage.Html(SpaPage.Render(html, urls.PublicBaseUrl, http.Request.Path, preview), SpaPage.Caching.NoStore);
}).AllowAnonymous();

// Every other page: the SPA, with absolute link-preview image and URL.
app.MapFallback((HttpContext http, ISpaTemplate spa, IAppUrlProvider urls) =>
    spa.Html is { } html
        ? SpaPage.Html(SpaPage.Render(html, urls.PublicBaseUrl, http.Request.Path, null), SpaPage.Caching.Revalidate)
        : Results.NotFound()).AllowAnonymous();

app.Run();

// Exposed for WebApplicationFactory in integration tests.
public partial class Program;
