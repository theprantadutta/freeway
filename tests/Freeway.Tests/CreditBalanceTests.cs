using Freeway.Domain.Entities;
using Freeway.Domain.Interfaces;
using Freeway.Infrastructure.Services;

namespace Freeway.Tests;

public class CreditBalanceTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    private static CreditGrant Grant() => new()
    {
        Id = Guid.NewGuid(),
        Provider = "anthropic",
        AmountUsd = 100m,
        StartsAt = new DateTime(2026, 11, 9, 0, 0, 0, DateTimeKind.Utc),
        ExpiresAt = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc)
    };

    private static CreditBalance Reading(decimal amount) => new()
    {
        Id = Guid.NewGuid(),
        Provider = "anthropic",
        AmountUsd = amount,
        AsOf = Now.AddHours(-1)
    };

    [Fact]
    public void Left_adds_renewals_and_takes_off_spend()
    {
        Assert.Equal(191m, CreditBalanceMath.Left(206m, 0m, 15m));
        Assert.Equal(291m, CreditBalanceMath.Left(206m, 100m, 15m));
    }

    [Fact]
    public void Floor_and_warning_lines()
    {
        Assert.False(CreditBalanceMath.AtFloor(15.01m, 15m));
        Assert.True(CreditBalanceMath.AtFloor(15m, 15m));
        Assert.Equal(0m, CreditBalanceMath.AboveFloor(10m, 15m));
        Assert.Equal(5m, CreditBalanceMath.AboveFloor(20m, 15m));

        Assert.False(CreditBalanceMath.WarningDue(31m, 30m, 15m));
        Assert.True(CreditBalanceMath.WarningDue(30m, 30m, 15m));
        // A warning line set below the floor still warns at the floor.
        Assert.True(CreditBalanceMath.WarningDue(15m, 5m, 15m));
    }

    [Fact]
    public void Without_a_balance_the_cycle_share_still_decides()
    {
        var ledger = new AnthropicCreditLedger();
        ledger.Apply(Grant(), 97m, Now);

        var status = ledger.Snapshot(true, 0.97m, 15m, Now);

        Assert.Equal(AnthropicCreditState.Exhausted, status.State);
        Assert.Null(status.BalanceLeftUsd);
    }

    [Fact]
    public void A_balance_keeps_the_credit_in_use_past_the_cycle_share()
    {
        var ledger = new AnthropicCreditLedger();
        // The cycle has spent past 97% of its grant, but the real balance has plenty left.
        ledger.Apply(Grant(), 98m, Reading(206m), 0m, 0m, Now);

        var status = ledger.Snapshot(true, 0.97m, 15m, Now);

        Assert.Equal(AnthropicCreditState.Active, status.State);
        Assert.Equal(206m, status.BalanceLeftUsd);
        Assert.Equal(191m, status.SpendableBeforeStopUsd);
    }

    [Fact]
    public void Spend_counts_down_the_balance_until_the_floor()
    {
        var ledger = new AnthropicCreditLedger();
        ledger.Apply(Grant(), 0m, Reading(20m), 0m, 0m, Now);
        Assert.Equal(AnthropicCreditState.Active, ledger.Snapshot(true, 0.97m, 15m, Now).State);

        ledger.AddSpend(5m, Now);

        var status = ledger.Snapshot(true, 0.97m, 15m, Now);
        Assert.Equal(AnthropicCreditState.Exhausted, status.State);
        Assert.Equal(15m, status.BalanceLeftUsd);
        Assert.Contains("floor", status.Describe());
    }

    [Fact]
    public void A_refresh_never_moves_the_balance_spend_backwards_for_the_same_reading()
    {
        var ledger = new AnthropicCreditLedger();
        var reading = Reading(100m);
        ledger.Apply(Grant(), 0m, reading, 0m, 0m, Now);
        ledger.AddSpend(3m, Now);

        // The logs have not caught up with the last call yet.
        ledger.Apply(Grant(), 1m, reading, 0m, 1m, Now);
        Assert.Equal(97m, ledger.Snapshot(true, 0.97m, 15m, Now).BalanceLeftUsd);

        // A new reading starts from what the logs say since it.
        ledger.Apply(Grant(), 1m, Reading(50m), 0m, 0m, Now);
        Assert.Equal(50m, ledger.Snapshot(true, 0.97m, 15m, Now).BalanceLeftUsd);
    }
}
