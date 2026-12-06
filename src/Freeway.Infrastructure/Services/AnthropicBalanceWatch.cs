using Freeway.Domain.Interfaces;
using Freeway.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Freeway.Infrastructure.Services;

/// <summary>
/// Emails when the entered credit balance runs low, and again when it reaches the
/// floor and requests move to the Claude Code bridge (then OpenRouter, for projects
/// that allow it). Each email goes out once per balance reading, so entering a new
/// reading re-arms both. Does nothing until a balance has been entered.
/// </summary>
public class AnthropicBalanceWatch
{
    private readonly IAppDbContext _db;
    private readonly IAnthropicCreditService _credit;
    private readonly IEmailSender _email;
    private readonly IDateTimeService _clock;
    private readonly ILogger<AnthropicBalanceWatch> _logger;

    public AnthropicBalanceWatch(
        IAppDbContext db,
        IAnthropicCreditService credit,
        IEmailSender email,
        IDateTimeService clock,
        ILogger<AnthropicBalanceWatch> logger)
    {
        _db = db;
        _credit = credit;
        _email = email;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>Sends whichever email is due, once. Run after a refresh.</summary>
    public async Task CheckAsync(CancellationToken cancellationToken = default)
    {
        var status = _credit.Status;
        if (status.Balance is not { } reading || status.BalanceLeftUsd is not { } left || !_email.IsConfigured)
        {
            return;
        }

        var balance = await _db.CreditBalances.FirstOrDefaultAsync(b => b.Id == reading.Id, cancellationToken);
        if (balance is null)
        {
            return;
        }

        var floor = status.FloorUsd;
        var now = _clock.UtcNow;

        if (CreditBalanceMath.AtFloor(left, floor))
        {
            if (balance.FloorNoticeAt is not null) return;

            if (await SendAsync(new SpendAlert
                {
                    Key = $"anthropic-balance-floor:{balance.Id}",
                    Severity = AlertSeverity.Critical,
                    Title = $"Claude API credit at the floor: ${left:0.00} left",
                    Detail = $"Freeway has stopped using the Claude API credit. About ${left:0.00} of the ${balance.AmountUsd:0.00} " +
                             $"entered on {balance.AsOf:d MMM yyyy} is left, and the floor is ${floor:0.00}. Requests now go to " +
                             "Claude Code on the server, then OpenRouter for projects that allow paid fallback.",
                    Action = "If you have topped up or a renewal has landed, enter the new balance on the Credits page to switch back.",
                    Observed = Math.Round(left, 2),
                    Threshold = floor
                }))
            {
                balance.FloorNoticeAt = now;
                balance.WarnedAt ??= now;
                await _db.SaveChangesAsync(cancellationToken);
            }

            return;
        }

        if (balance.WarnedAt is null && CreditBalanceMath.WarningDue(left, _credit.WarnUsd, floor))
        {
            if (await SendAsync(new SpendAlert
                {
                    Key = $"anthropic-balance-low:{balance.Id}",
                    Severity = AlertSeverity.Warning,
                    Title = $"Claude API credit running low: ${left:0.00} left",
                    Detail = $"About ${left:0.00} of the Claude API credit is left. Freeway stops using it at ${floor:0.00} " +
                             "and moves requests to Claude Code on the server, then OpenRouter for projects that allow it.",
                    Action = "Top up if you want to keep using the API, then enter the new balance on the Credits page.",
                    Observed = Math.Round(left, 2),
                    Threshold = _credit.WarnUsd
                }))
            {
                balance.WarnedAt = now;
                await _db.SaveChangesAsync(cancellationToken);
            }
        }
    }

    private async Task<bool> SendAsync(SpendAlert alert)
    {
        var alerts = new List<SpendAlert> { alert };
        var sent = await _email.SendAsync(EmailTemplates.AlertSubject(alerts), EmailTemplates.AlertHtml(alerts), EmailTemplates.AlertText(alerts));

        if (sent)
            _logger.LogInformation("Sent credit balance email: {Title}", alert.Title);
        else
            _logger.LogWarning("Credit balance email could not be sent: {Title}", alert.Title);

        return sent;
    }
}
