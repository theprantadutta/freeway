using Freeway.Api.Attributes;
using Freeway.Application.DTOs;
using Freeway.Application.Features.Analytics.Queries;
using Freeway.Application.Features.Models.Commands;
using Freeway.Domain.Common;
using Freeway.Application.Features.Projects.Commands;
using Freeway.Application.Features.Projects.Queries;
using Freeway.Domain.Interfaces;
using Freeway.Infrastructure.Notifications;
using Microsoft.AspNetCore.Mvc;

namespace Freeway.Api.Controllers;

[Route("admin")]
[RequireAdmin]
public class AdminController : BaseApiController
{
    #region Projects

    [HttpGet("projects")]
    public async Task<ActionResult> GetProjects()
    {
        var result = await Mediator.Send(new GetProjectsQuery());
        return HandleResult(result);
    }

    [HttpPost("projects")]
    public async Task<ActionResult> CreateProject([FromBody] CreateProjectRequest request)
    {
        var command = new CreateProjectCommand(
            Name: request.Name,
            RateLimitPerMinute: request.RateLimitPerMinute,
            Metadata: request.Metadata
        );

        var result = await Mediator.Send(command);
        return HandleResult(result);
    }

    [HttpGet("projects/{id:guid}")]
    public async Task<ActionResult> GetProject(Guid id)
    {
        var result = await Mediator.Send(new GetProjectByIdQuery(id));
        return HandleResult(result);
    }

    [HttpPatch("projects/{id:guid}")]
    public async Task<ActionResult> UpdateProject(Guid id, [FromBody] UpdateProjectRequest request)
    {
        var command = new UpdateProjectCommand(
            Id: id,
            Name: request.Name,
            IsActive: request.IsActive,
            RateLimitPerMinute: request.RateLimitPerMinute,
            Metadata: request.Metadata
        );

        var result = await Mediator.Send(command);
        return HandleResult(result);
    }

    [HttpDelete("projects/{id:guid}")]
    public async Task<ActionResult> DeleteProject(Guid id)
    {
        var result = await Mediator.Send(new DeleteProjectCommand(id));
        return HandleResult(result);
    }

    [HttpPost("projects/{id:guid}/rotate-key")]
    public async Task<ActionResult> RotateProjectKey(Guid id)
    {
        var result = await Mediator.Send(new RotateProjectKeyCommand(id));
        return HandleResult(result);
    }

    #endregion

    [HttpPost("projects/refresh-cache")]
    public async Task<ActionResult> RefreshProjectCache([FromServices] IProjectCacheService projectCacheService)
    {
        await projectCacheService.LoadCacheAsync();
        return Ok(new { message = "Project cache refreshed successfully" });
    }

    #region Model Selection

    [HttpPut("model/free")]
    public async Task<ActionResult> SetSelectedFreeModel([FromBody] SetModelRequest request)
    {
        var result = await Mediator.Send(new SetSelectedFreeModelCommand(request.ModelId));
        return HandleResult(result);
    }

    [HttpPut("model/paid")]
    public async Task<ActionResult> SetSelectedPaidModel([FromBody] SetModelRequest request)
    {
        var result = await Mediator.Send(new SetSelectedPaidModelCommand(request.ModelId));
        return HandleResult(result);
    }

    /// <summary>
    /// Sets the selected model for one paid tier: low, moderate or premium.
    /// The model must belong to that tier.
    /// </summary>
    [HttpPut("model/paid/{tier}")]
    public async Task<ActionResult> SetSelectedPaidModelForTier(string tier, [FromBody] SetModelRequest request)
    {
        if (!PaidTierExtensions.TryParseSlug(tier, out var parsed))
            return BadRequest(new { detail = ModelsController.InvalidTierMessage(tier) });

        var result = await Mediator.Send(new SetSelectedPaidModelCommand(request.ModelId, parsed));
        return HandleResult(result);
    }

    [HttpPut("model/image")]
    public async Task<ActionResult> SetSelectedImageModel([FromBody] SetModelRequest request)
    {
        var result = await Mediator.Send(new SetSelectedImageModelCommand(request.ModelId));
        return HandleResult(result);
    }

    #endregion

    #region Analytics

    [HttpGet("analytics/summary")]
    public async Task<ActionResult> GetAnalyticsSummary()
    {
        var result = await Mediator.Send(new GetGlobalSummaryQuery());
        return HandleResult(result);
    }

    [HttpGet("analytics/usage")]
    public async Task<ActionResult> GetProjectUsage(
        [FromQuery(Name = "project_id")] Guid projectId,
        [FromQuery(Name = "start_date")] DateTime? startDate = null,
        [FromQuery(Name = "end_date")] DateTime? endDate = null)
    {
        var result = await Mediator.Send(new GetProjectUsageQuery(projectId, startDate, endDate));
        return HandleResult(result);
    }

    /// <summary>
    /// Everything the dashboard needs in one call: totals, a daily series, the lane
    /// split, the leading models and projects, and the most recent requests.
    /// </summary>
    [HttpGet("analytics/overview")]
    public async Task<ActionResult> GetOverview(
        [FromQuery] int days = 30,
        [FromQuery(Name = "project_id")] Guid? projectId = null)
    {
        var result = await Mediator.Send(new GetOverviewQuery(days, projectId));
        return HandleResult(result);
    }

    [HttpGet("analytics/logs")]
    public async Task<ActionResult> GetUsageLogs(
        [FromQuery(Name = "project_id")] Guid projectId,
        [FromQuery] int limit = 100,
        [FromQuery] int offset = 0,
        [FromQuery(Name = "start_date")] DateTime? startDate = null,
        [FromQuery(Name = "end_date")] DateTime? endDate = null)
    {
        var result = await Mediator.Send(new GetUsageLogsQuery(projectId, limit, offset, startDate, endDate));
        return HandleResult(result);
    }

    #endregion

    #region Local Claude

    /// <summary>
    /// Whether the premium lane can currently be served from local Claude Code, and
    /// why not when it cannot. Reads the cached verdict; performs no network call.
    /// </summary>
    [HttpGet("local-claude")]
    public ActionResult GetLocalClaudeStatus([FromServices] ILocalClaudeService localClaude)
    {
        var health = localClaude.Health;
        return Ok(new
        {
            configured = localClaude.IsConfigured,
            can_serve = health.CanServe,
            state = health.State.ToString().ToLowerInvariant(),
            summary = health.Describe(),
            detail = health.Detail,
            latency_ms = health.LatencyMs,
            model = health.Model,
            checked_at = health.CheckedAt,

            // The hourly budget is configured rather than discovered, so the only way
            // to tell whether it is set sensibly is to watch what it actually spends.
            busy = health.Busy,
            budget = health.Budget is null ? null : new
            {
                limit = health.Budget.Limit,
                used = health.Budget.Used,
                remaining = health.Budget.Remaining,
                spillover_limit = health.Budget.SpilloverLimit,
                used_percent = Math.Round(health.Budget.UsedPercent, 1),
                per_call_estimate = health.Budget.Estimate
            },

            // Read from Claude Code itself, unlike the budget above: how much of the
            // plan's five-hour and seven-day allowance is gone, which is the same
            // allowance interactive use draws on.
            plan = PlanReport(health.Plan)
        });
    }

    private static object? PlanReport(LocalClaudePlanUsage? plan) => plan is null ? null : new
    {
        status = plan.Status,
        utilization_percent = plan.Utilization is { } u ? Math.Round(u * 100, 1) : (double?)null,
        window = plan.Window,
        windows = plan.Windows.ToDictionary(
            w => w.Key,
            w => new
            {
                utilization_percent = Math.Round(w.Value.Utilization * 100, 1),
                resets_at = w.Value.ResetsAt is { } r ? DateTimeOffset.FromUnixTimeSeconds(r).UtcDateTime : (DateTime?)null
            }),
        seen_at = plan.SeenAt is { } s ? DateTimeOffset.FromUnixTimeMilliseconds(s).UtcDateTime : (DateTime?)null,
        max_utilization_percent = plan.MaxUtilization * 100,
        spillover_max_utilization_percent = plan.SpilloverMaxUtilization * 100
    };

    /// <summary>
    /// Probes the bridge now and returns the fresh verdict, rather than waiting for
    /// the hourly job.
    /// </summary>
    [HttpPost("local-claude/check")]
    public async Task<ActionResult> CheckLocalClaude([FromServices] ILocalClaudeService localClaude)
    {
        if (!localClaude.IsConfigured)
        {
            return Ok(new
            {
                configured = false,
                summary = "LOCAL_CLAUDE_ENABLED is off",
                hint = "Set LOCAL_CLAUDE_ENABLED=true and restart the API container."
            });
        }

        var health = await localClaude.CheckHealthAsync();
        return Ok(new
        {
            configured = true,
            can_serve = health.CanServe,
            state = health.State.ToString().ToLowerInvariant(),
            summary = health.Describe(),
            detail = health.Detail,
            latency_ms = health.LatencyMs,
            model = health.Model,
            checked_at = health.CheckedAt,
            plan = PlanReport(health.Plan)
        });
    }

    #endregion

    #region Anthropic credit

    /// <summary>
    /// The Claude API credit for the current cycle: used, remaining, burn rate, and
    /// what spent it. Recounts from the usage logs on every call.
    /// </summary>
    [HttpGet("credits")]
    public async Task<ActionResult> GetCredits()
    {
        var result = await Mediator.Send(new Freeway.Application.Features.Credits.Queries.GetCreditOverviewQuery());
        return HandleResult(result);
    }

    /// <summary>
    /// Checks the key with a call that costs nothing, lifts a pause left by an earlier
    /// rejection if the key now works, and recounts.
    /// </summary>
    [HttpPost("credits/check")]
    public async Task<ActionResult> CheckCredits([FromServices] IAnthropicCreditService credit)
    {
        var status = await credit.CheckAsync();
        return Ok(new
        {
            configured = credit.IsConfigured,
            can_serve = status.CanServe,
            state = status.State == AnthropicCreditState.NoGrant ? "no_grant" : status.State.ToString().ToLowerInvariant(),
            summary = status.Describe(),
            last_error = status.LastError,
            used_usd = Math.Round(status.UsedUsd, 4),
            refreshed_at = status.RefreshedAt
        });
    }

    /// <summary>
    /// Sets when the API key expires, as the Console shows it. Freeway cannot read
    /// this from the key, so it estimates until told; setting it re-arms the reminders.
    /// </summary>
    [HttpPut("credits/key")]
    public async Task<ActionResult> UpdateCreditKey(
        [FromBody] UpdateCreditKeyRequest request,
        [FromServices] Freeway.Infrastructure.Services.AnthropicKeyWatch keys)
    {
        var expires = request.ExpiresAt is { } e
            ? (e.Kind == DateTimeKind.Utc ? e : e.Kind == DateTimeKind.Local ? e.ToUniversalTime() : DateTime.SpecifyKind(e, DateTimeKind.Utc))
            : (DateTime?)null;

        var key = await keys.SetExpiryAsync(expires);
        if (key is null)
        {
            return NotFound(new { detail = "No Anthropic key is configured", error = "No Anthropic key is configured" });
        }

        return Ok(new { hint = key.Hint, expires_at = key.ExpiresAt, expiry_source = key.ExpirySource });
    }

    /// <summary>Emails the key-expiry reminder now, to check that mail arrives.</summary>
    [HttpPost("credits/key/test-reminder")]
    public async Task<ActionResult> SendCreditKeyTestReminder(
        [FromServices] Freeway.Infrastructure.Services.AnthropicKeyWatch keys,
        [FromServices] IEmailSender email)
    {
        var sent = await keys.SendTestReminderAsync();
        return Ok(new
        {
            sent,
            recipient = email.IsConfigured ? email.AdminEmail : null,
            detail = sent ? "Reminder sent" : "Not sent: no Anthropic key, or SMTP is not configured"
        });
    }

    /// <summary>
    /// Records the real credit balance, as the provider's billing page shows it. From then
    /// on the credit is used until what is left reaches ANTHROPIC_CREDIT_FLOOR_USD, rather
    /// than stopping at a share of the monthly grant. Re-enter it whenever you look.
    /// </summary>
    [HttpPut("credits/balance")]
    public async Task<ActionResult> SetCreditBalance(
        [FromBody] SetCreditBalanceRequest request,
        [FromServices] IAnthropicCreditService credit)
    {
        if (request.AmountUsd is not { } amount || amount < 0 || amount > 1_000_000)
        {
            return BadRequest(new { detail = "amount_usd must be between 0 and 1,000,000", error = "Invalid amount" });
        }

        var asOf = request.AsOf is { } a
            ? (a.Kind == DateTimeKind.Utc ? a : a.Kind == DateTimeKind.Local ? a.ToUniversalTime() : DateTime.SpecifyKind(a, DateTimeKind.Utc))
            : (DateTime?)null;

        var status = await credit.SetBalanceAsync(amount, asOf, request.Note);
        return Ok(BalanceResponse(status));
    }

    /// <summary>Forgets the entered balance; the credit goes back to stopping at a share of the monthly grant.</summary>
    [HttpDelete("credits/balance")]
    public async Task<ActionResult> ClearCreditBalance([FromServices] IAnthropicCreditService credit)
    {
        var status = await credit.ClearBalanceAsync();
        return Ok(BalanceResponse(status));
    }

    private static object BalanceResponse(AnthropicCreditStatus status) => new
    {
        balance_usd = status.BalanceLeftUsd is { } left ? Math.Round(left, 4) : (decimal?)null,
        floor_usd = status.FloorUsd,
        as_of = status.Balance?.AsOf,
        state = status.State == AnthropicCreditState.NoGrant ? "no_grant" : status.State.ToString().ToLowerInvariant(),
        summary = status.Describe()
    };

    /// <summary>Corrects a cycle's amount or dates to match the Console.</summary>
    [HttpPut("credits/grants/{id:guid}")]
    public async Task<ActionResult> UpdateCreditGrant(Guid id, [FromBody] UpdateCreditGrantRequest request)
    {
        var result = await Mediator.Send(new Freeway.Application.Features.Credits.Commands.UpdateCreditGrantCommand(id, request));
        return HandleResult(result);
    }

    #endregion

    #region Notifications

    /// <summary>
    /// Sends the weekly usage report now, to the configured admin address.
    /// Same content the scheduled job produces.
    /// </summary>
    [HttpPost("notifications/weekly-report/send")]
    public async Task<ActionResult> SendWeeklyReport(
        [FromServices] IWeeklyUsageReportJob job,
        [FromServices] IEmailSender email)
    {
        if (!email.IsConfigured)
        {
            return BadRequest(new
            {
                detail = "SMTP is not configured. Set SMTP_USERNAME, SMTP_PASSWORD and ADMIN_NOTIFICATION_EMAIL."
            });
        }

        await job.SendWeeklyReportAsync();
        return Ok(new { sent = true, recipient = email.AdminEmail });
    }

    /// <summary>
    /// Previews the weekly report as JSON without sending anything.
    /// </summary>
    [HttpGet("notifications/weekly-report/preview")]
    public async Task<ActionResult> PreviewWeeklyReport([FromServices] IUsageReportBuilder builder)
    {
        var report = await builder.BuildWeeklyAsync();
        return Ok(report);
    }

    /// <summary>
    /// Runs the alert checks and returns everything currently firing, ignoring the
    /// cooldown window. Nothing is emailed.
    /// </summary>
    [HttpGet("notifications/alerts")]
    public async Task<ActionResult> GetActiveAlerts([FromServices] ISpendAlertJob job)
    {
        var alerts = await job.EvaluateAsync();
        return Ok(new { count = alerts.Count, alerts });
    }

    /// <summary>
    /// Runs the alert checks and emails anything not in cooldown.
    /// </summary>
    [HttpPost("notifications/alerts/check")]
    public async Task<ActionResult> RunAlertCheck([FromServices] ISpendAlertJob job)
    {
        await job.CheckAsync();
        return Ok(new { checked_at = DateTime.UtcNow });
    }

    #endregion
}
