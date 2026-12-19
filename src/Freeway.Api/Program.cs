using System.Text.Json;
using DotNetEnv;
using Freeway.Api.Common;
using Freeway.Api.Middleware;
using Freeway.Application;
using Freeway.Domain.Interfaces;
using Freeway.Infrastructure;
using Freeway.Infrastructure.Jobs;
using Hangfire;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Scalar.AspNetCore;
using Serilog;
using Serilog.Events;

// Load .env file (search in current dir, then parent directories)
var envPath = FindEnvFile();
if (!string.IsNullOrEmpty(envPath))
{
    Env.Load(envPath);
}

static string? FindEnvFile()
{
    var currentDir = Directory.GetCurrentDirectory();

    // Check current directory
    var envFile = Path.Combine(currentDir, ".env");
    if (File.Exists(envFile)) return envFile;

    // Check parent directories (for when running from src/Freeway.Api)
    var dir = new DirectoryInfo(currentDir);
    while (dir.Parent != null)
    {
        dir = dir.Parent;
        envFile = Path.Combine(dir.FullName, ".env");
        if (File.Exists(envFile)) return envFile;

        // Stop at solution directory (contains .sln file)
        if (Directory.GetFiles(dir.FullName, "*.sln").Length > 0)
            break;
    }

    return null;
}

// Configure Serilog
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
    .MinimumLevel.Override("Hangfire", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File("logs/freeway-.log", rollingInterval: RollingInterval.Day)
    .CreateLogger();

try
{
    // Get port from environment variable
    var port = Environment.GetEnvironmentVariable("PORT") ?? "8080";

    Log.Information("Starting Freeway API on port {Port}...", port);

    var builder = WebApplication.CreateBuilder(args);

    // Configure Kestrel to use the PORT
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.ListenAnyIP(int.Parse(port));
    });

    // Use Serilog
    builder.Host.UseSerilog();

    // Add services
    builder.Services.AddApplication();
    builder.Services.AddInfrastructure(builder.Configuration);

    // Configure JSON serialization (snake_case for frontend compatibility)
    builder.Services.AddControllers()
        .AddJsonOptions(options =>
        {
            options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
            options.JsonSerializerOptions.DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower;
        })
        .ConfigureApiBehaviorOptions(options =>
        {
            // A body that does not parse keeps ASP.NET's standard validation response --
            // type, title, status, errors, traceId, exactly as callers have always got
            // it -- and gains "detail" and the "error" object OpenAI clients read their
            // message from, so it reads like every other error this API returns.
            options.InvalidModelStateResponseFactory = context =>
            {
                var invalid = context.ModelState
                    .Where(entry => entry.Value is { Errors.Count: > 0 })
                    .ToList();

                // When the body itself failed to parse, the errors keyed by JSON path
                // ("$.messages[0].content") say why; the "request field is required"
                // that comes with them only says the body was unusable.
                if (invalid.Any(entry => entry.Key.StartsWith('$')))
                {
                    invalid = invalid.Where(entry => entry.Key.StartsWith('$')).ToList();
                }

                var problems = invalid
                    .SelectMany(entry => entry.Value!.Errors.Select(error =>
                        string.IsNullOrWhiteSpace(error.ErrorMessage)
                            ? $"Invalid value for '{entry.Key}'."
                            : error.ErrorMessage))
                    .Distinct();

                var message = string.Join("; ", problems);
                var problem = context.HttpContext.RequestServices
                    .GetRequiredService<ProblemDetailsFactory>()
                    .CreateValidationProblemDetails(context.HttpContext, context.ModelState);
                problem.Detail = message;
                problem.Extensions["error"] = ApiError.Error(StatusCodes.Status400BadRequest, message);

                return new BadRequestObjectResult(problem)
                {
                    ContentTypes = { "application/problem+json", "application/problem+xml" }
                };
            };
        });

    // OpenAPI
    builder.Services.AddOpenApi();

    // CORS
    var allowedOrigins = Environment.GetEnvironmentVariable("ALLOWED_ORIGINS") ?? "*";
    builder.Services.AddCors(options =>
    {
        options.AddDefaultPolicy(policy =>
        {
            if (allowedOrigins == "*")
            {
                policy.AllowAnyOrigin()
                    .AllowAnyMethod()
                    .AllowAnyHeader();
            }
            else
            {
                policy.WithOrigins(allowedOrigins.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    .AllowAnyMethod()
                    .AllowAnyHeader()
                    .AllowCredentials();
            }
        });
    });

    var app = builder.Build();

    // Initialize caches and seed admin on startup
    using (var scope = app.Services.CreateScope())
    {
        var modelCacheService = scope.ServiceProvider.GetRequiredService<IModelCacheService>();
        var projectCacheService = scope.ServiceProvider.GetRequiredService<IProjectCacheService>();
        var modelValidationJob = scope.ServiceProvider.GetRequiredService<IModelValidationJob>();
        var authService = scope.ServiceProvider.GetRequiredService<IAuthService>();

        Log.Information("Seeding default admin user...");
        await authService.SeedDefaultAdminAsync();

        Log.Information("Initializing model cache...");
        await modelCacheService.RefreshModelsAsync();

        Log.Information("Initializing project cache...");
        await projectCacheService.LoadCacheAsync();

        Log.Information("Initializing provider model cache...");
        await modelValidationJob.ValidateModelsAsync();
    }

    // Configure middleware pipeline
    if (app.Environment.IsDevelopment())
    {
        app.MapOpenApi();
        app.MapScalarApiReference();
    }

    // Serilog request logging. Outside the exception handler, so it records the
    // status the caller actually received: inside it, an exception the handler turns
    // into a 400 (a failed validation, say) was logged as a 500 with a stack trace.
    app.UseSerilogRequestLogging(options =>
    {
        options.MessageTemplate = "{RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000} ms";
    });

    app.UseMiddleware<GlobalExceptionHandlerMiddleware>();

    app.UseCors();
    app.UseMiddleware<ApiKeyAuthenticationMiddleware>();

    // Hangfire Dashboard
    var hangfireUsername = Environment.GetEnvironmentVariable("HANGFIRE_USERNAME") ?? "admin";
    var hangfirePassword = Environment.GetEnvironmentVariable("HANGFIRE_PASSWORD") ?? "admin";

    app.UseHangfireDashboard("/hangfire", new DashboardOptions
    {
        Authorization = new[] { new HangfireDashboardAuthFilter(hangfireUsername, hangfirePassword) }
    });

    // Configure recurring jobs
    RecurringJob.AddOrUpdate<IBackgroundJobService>(
        "refresh-models",
        service => service.RefreshModelsAsync(),
        Cron.Hourly()); // Free models come and go within days, so once a day is too slow

    RecurringJob.AddOrUpdate<IBackgroundJobService>(
        "refresh-project-cache",
        service => service.RefreshProjectCacheAsync(),
        Cron.Daily(1, 0)); // Daily at 1 AM UTC

    RecurringJob.AddOrUpdate<Freeway.Infrastructure.Jobs.IProviderBenchmarkJob>(
        "benchmark-providers",
        job => job.RunBenchmarkAsync(),
        "0 */6 * * *"); // Every 6 hours

    RecurringJob.AddOrUpdate<Freeway.Infrastructure.Jobs.IModelValidationJob>(
        "validate-provider-models",
        job => job.ValidateModelsAsync(),
        Cron.Daily(2, 0)); // Daily at 2 AM UTC

    // Weekly usage report. Covers the previous Monday-Sunday week.
    var weeklyReportEnabled =
        !bool.TryParse(Environment.GetEnvironmentVariable("WEEKLY_REPORT_ENABLED"), out var wre) || wre;
    var weeklyReportCron = Environment.GetEnvironmentVariable("WEEKLY_REPORT_CRON") ?? "0 3 * * 1";

    if (weeklyReportEnabled)
    {
        RecurringJob.AddOrUpdate<Freeway.Infrastructure.Notifications.IWeeklyUsageReportJob>(
            "weekly-usage-report",
            job => job.SendWeeklyReportAsync(),
            weeklyReportCron);
        Log.Information("Weekly usage report scheduled: {Cron}", weeklyReportCron);
    }
    else
    {
        RecurringJob.RemoveIfExists("weekly-usage-report");
        Log.Information("Weekly usage report disabled");
    }

    // Local Claude health. Hourly by default: often enough that the premium lane
    // knows the score, rare enough that probing does not itself eat the quota.
    var localClaudeEnabled =
        bool.TryParse(Environment.GetEnvironmentVariable("LOCAL_CLAUDE_ENABLED"), out var lce) && lce;
    var localClaudeCron = Environment.GetEnvironmentVariable("LOCAL_CLAUDE_HEALTH_CRON") ?? Cron.Hourly();

    if (localClaudeEnabled)
    {
        RecurringJob.AddOrUpdate<Freeway.Infrastructure.Jobs.ILocalClaudeHealthJob>(
            "local-claude-health",
            job => job.CheckAsync(),
            localClaudeCron);

        // Probe once now as well. The recurring job fires on the hour, so without
        // this the verdict stays Unknown after a deploy and the premium lane quietly
        // uses a paid model until the next o'clock. Enqueued rather than awaited so
        // a slow or hanging bridge cannot hold up startup.
        BackgroundJob.Enqueue<Freeway.Infrastructure.Jobs.ILocalClaudeHealthJob>(
            job => job.CheckAsync());

        Log.Information(
            "Local Claude health probe scheduled: {Cron}, with one run queued now",
            localClaudeCron);
    }
    else
    {
        RecurringJob.RemoveIfExists("local-claude-health");
        Log.Information("Local Claude is disabled; the premium lane always uses a paid model");
    }

    // The Claude API credit. Counted every five minutes by default, and once now so
    // the premium and moderate lanes can use it straight after a deploy rather than
    // waiting for the first scheduled count.
    var anthropicCreditEnabled =
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")) &&
        !(bool.TryParse(Environment.GetEnvironmentVariable("ANTHROPIC_CREDIT_ENABLED"), out var ace) && !ace);
    var anthropicCreditCron = Environment.GetEnvironmentVariable("ANTHROPIC_CREDIT_REFRESH_CRON") ?? "*/5 * * * *";

    if (anthropicCreditEnabled)
    {
        RecurringJob.AddOrUpdate<Freeway.Infrastructure.Jobs.IAnthropicCreditJob>(
            "anthropic-credit",
            job => job.RefreshAsync(),
            anthropicCreditCron);
        BackgroundJob.Enqueue<Freeway.Infrastructure.Jobs.IAnthropicCreditJob>(job => job.RefreshAsync());

        Log.Information("Anthropic credit counted on {Cron}, with one count queued now", anthropicCreditCron);
    }
    else
    {
        RecurringJob.RemoveIfExists("anthropic-credit");
        Log.Information("Anthropic credit is off (no ANTHROPIC_API_KEY, or ANTHROPIC_CREDIT_ENABLED=false)");
    }

    // Spend and credit alerts. Hourly by default: frequent enough to catch a leaked
    // key the same day, rare enough that the cooldown keeps the inbox quiet.
    var spendAlertsEnabled =
        !bool.TryParse(Environment.GetEnvironmentVariable("SPEND_ALERTS_ENABLED"), out var sae) || sae;
    var spendAlertCron = Environment.GetEnvironmentVariable("SPEND_ALERT_CRON") ?? Cron.Hourly();

    if (spendAlertsEnabled)
    {
        RecurringJob.AddOrUpdate<Freeway.Infrastructure.Notifications.ISpendAlertJob>(
            "spend-alerts",
            job => job.CheckAsync(),
            spendAlertCron);
        Log.Information("Spend alerts scheduled: {Cron}", spendAlertCron);
    }
    else
    {
        RecurringJob.RemoveIfExists("spend-alerts");
        Log.Information("Spend alerts disabled");
    }

    app.MapControllers();

    Log.Information("Freeway API started successfully");
    await app.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly");
}
finally
{
    await Log.CloseAndFlushAsync();
}
