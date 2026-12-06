using Freeway.Domain.Interfaces;
using Freeway.Infrastructure.Notifications;

namespace Freeway.Tests;

public class WeeklyReportCreditTests
{
    private static WeeklyUsageReport Report(ClaudeCreditLine? credit) => new()
    {
        PeriodStart = new DateTime(2026, 11, 29, 0, 0, 0, DateTimeKind.Utc),
        PeriodEnd = new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc),
        ClaudeCredit = credit
    };

    [Fact]
    public void Shows_the_balance_left_and_where_to_check_it()
    {
        var r = Report(new ClaudeCreditLine
        {
            WeekSpendUsd = 15.13m,
            CycleUsedUsd = 49.26m,
            CycleGrantUsd = 100m,
            BalanceSet = true,
            LeftUsd = 191.5m,
            ReadingUsd = 206m,
            ReadingAsOf = new DateTime(2026, 12, 6, 9, 0, 0, DateTimeKind.Utc),
            FloorUsd = 15m,
            DaysToFloor = 82,
            DashboardUrl = "https://dashboard.example.test/credits"
        });

        var html = EmailTemplates.WeeklyHtml(r);
        var text = EmailTemplates.WeeklyText(r);

        Assert.Contains("Claude API credit", html);
        Assert.Contains("191.50", html);
        Assert.Contains("about 82 days", html);
        Assert.Contains("platform.claude.com/settings/billing", html);
        Assert.Contains("dashboard.example.test/credits", html);

        Assert.Contains("CLAUDE API CREDIT", text);
        Assert.Contains("191.50", text);
        Assert.Contains("Balance entered as", text);
    }

    [Fact]
    public void Without_a_balance_it_shows_the_cycle_instead()
    {
        var html = EmailTemplates.WeeklyHtml(Report(new ClaudeCreditLine
        {
            WeekSpendUsd = 15m, CycleUsedUsd = 49.26m, CycleGrantUsd = 100m, FloorUsd = 15m
        }));

        Assert.Contains("used this cycle", html);
        Assert.Contains("No real balance entered yet", html);
        Assert.DoesNotContain("Enter the balance</a>", html);
    }

    [Fact]
    public void Shows_in_a_busy_week_too()
    {
        var r = Report(new ClaudeCreditLine { WeekSpendUsd = 15m, BalanceSet = true, LeftUsd = 100m, ReadingUsd = 120m, FloorUsd = 15m });
        r.ThisWeek.Requests = 500;

        Assert.Contains("Claude API credit", EmailTemplates.WeeklyHtml(r));
        Assert.Contains("CLAUDE API CREDIT", EmailTemplates.WeeklyText(r));
    }

    [Fact]
    public void No_section_when_the_credit_is_off()
    {
        Assert.DoesNotContain("Claude API credit", EmailTemplates.WeeklyHtml(Report(null)));
        Assert.DoesNotContain("CLAUDE API CREDIT", EmailTemplates.WeeklyText(Report(null)));
    }
}
