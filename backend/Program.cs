using System.Text;
using backend.OpenApi;
using backend.Data;
using backend.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Scalar.AspNetCore;
using backend.Admin;
using System.Globalization;
using System.Threading.RateLimiting;
using backend.Controllers;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("Connection string 'DefaultConnection' is not configured. " +
                                        "In Docker, set ConnectionStrings__DefaultConnection.");
}

var jwtSigningKey = builder.Configuration["Jwt:SigningKey"];


// Add services to the container.

builder.Services.AddControllers();
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer<BearerSecuritySchemeTransformer>();
    options.AddOperationTransformer<AuthOperationTransformer>();
});

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(connectionString));

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            // this runs on the first authenticated request, after the key check further down has already thrown
            // if the key is missing or under 32 bytes, so it can't be null here.
            // moving that check below app.Run(), or resolving these options before it, would break that guarantee
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSigningKey!)),
            ValidateIssuer = false,
            ValidateAudience = false,
        };
    });

builder.Services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.OnRejected = async (context, cancellationToken) =>
    {
        var httpContext = context.HttpContext;

        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            httpContext.Response.Headers.RetryAfter =
                ((long)Math.Ceiling(retryAfter.TotalSeconds)).ToString(NumberFormatInfo.InvariantInfo);
        }

        var logger = httpContext.RequestServices
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger("RateLimiting");
        logger.LogWarning("Sign-in rate limit reached for {ClientAddress}",
            httpContext.Connection.RemoteIpAddress);

        await httpContext.Response.WriteAsync("Too many sign-in attempts. Try again later.", cancellationToken);
    };

    // One fixed window per device: its tailnet address, which Caddy passes on in
    // X-Forwarded-For and the forwarded-headers middleware puts in RemoteIpAddress.
    options.AddPolicy(AuthController.LoginRateLimitPolicy, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(5),
                QueueLimit = 0
            }));
});

var app = builder.Build();

// Admin command mode: dotnet backend.dll migrate applies pending migrations and
// exits (ops/deploy.sh runs it in the migrate service, as the database owner).
if (args.Length > 0 && args[0] == "migrate")
{
    if (args.Length != 1)
    {
        Console.Error.WriteLine("Usage: dotnet backend.dll migrate");
        Environment.ExitCode = 1;
        return;
    }

    var succeeded = await MigrateCommand.RunAsync(app.Services);
    Environment.ExitCode = succeeded ? 0 : 1;
    return;
}

// Refuse to start while migrations are pending. The API's database role
// (studystack_app) can only read and write rows, so it can't apply them; the
// migrate step does: ops/deploy.sh on the servers, dotnet run -- migrate locally.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var migrations = (await db.Database.GetPendingMigrationsAsync()).ToList();

    if (migrations.Count > 0)
    {
        var names = string.Join(", ", migrations);
        throw new InvalidOperationException(
            $"{migrations.Count} pending migration(s): {names}. The API doesn't apply migrations; " +
            "on the servers ops/deploy.sh runs the migrate step, locally run: " +
            "dotnet run -- migrate (or dotnet ef database update).");
    }
}

// Admin command mode: `dotnet backend.dll set-password <username>` changes a password
// and exits without starting the web server.
if (args.Length > 0 && args[0] == "set-password")
{
    if (args.Length != 2)
    {
        Console.Error.WriteLine("Usage: dotnet backend.dll set-password <username>");
        Environment.ExitCode = 1;
        return;
    }

    var succeeded = await SetPasswordCommand.RunAsync(app.Services, args[1]);
    Environment.ExitCode = succeeded ? 0 : 1;
    return;
}

// This line sits after the command-mode checks because migrate and set-password never issue or validate tokens,
// and the migrate service in docker-compose.prod.yml doesn't get Jwt__SigningKey at all, so checking the key
// earlier would stop the migrate step on every deploy. 
if (string.IsNullOrWhiteSpace(jwtSigningKey) || Encoding.UTF8.GetByteCount(jwtSigningKey) < 32)
{
    throw new InvalidOperationException(
        "Jwt:SigningKey is missing or shorter than 32 bytes. " +
        "In Docker, set Jwt__SigningKey (generate one with: openssl rand -hex 32).");
}

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

app.UseRateLimiter();

app.UseAuthentication();

app.UseAuthorization();

app.MapControllers();

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));

// API -> database check, used by ops/health-check.sh. /api/health above never touches the
// database, so the two tell "API down" apart from "API up, database unreachable".
// CanConnectAsync returns false (rather than throwing) when the database can't be reached.
app.MapGet("/api/health/db", async (AppDbContext db, CancellationToken cancellationToken) =>
    await db.Database.CanConnectAsync(cancellationToken)
        ? Results.Ok(new { status = "ok" })
        : Results.Json(new { status = "unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable));

app.Run();
