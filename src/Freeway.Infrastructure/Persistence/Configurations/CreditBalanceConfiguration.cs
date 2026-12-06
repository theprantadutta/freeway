using Freeway.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Freeway.Infrastructure.Persistence.Configurations;

public class CreditBalanceConfiguration : IEntityTypeConfiguration<CreditBalance>
{
    public void Configure(EntityTypeBuilder<CreditBalance> builder)
    {
        builder.ToTable("credit_balances");

        builder.HasKey(x => x.Id);

        builder.Property(x => x.Id)
            .HasColumnName("id")
            .HasDefaultValueSql("gen_random_uuid()");

        builder.Property(x => x.Provider)
            .HasColumnName("provider")
            .HasMaxLength(50)
            .IsRequired();

        builder.Property(x => x.AmountUsd)
            .HasColumnName("amount_usd")
            .HasPrecision(20, 10)
            .IsRequired();

        builder.Property(x => x.AsOf)
            .HasColumnName("as_of")
            .IsRequired();

        builder.Property(x => x.Note)
            .HasColumnName("note");

        builder.Property(x => x.WarnedAt)
            .HasColumnName("warned_at");

        builder.Property(x => x.FloorNoticeAt)
            .HasColumnName("floor_notice_at");

        builder.Property(x => x.CreatedAt)
            .HasColumnName("created_at")
            .HasDefaultValueSql("now()");

        builder.HasIndex(x => new { x.Provider, x.AsOf })
            .HasDatabaseName("ix_credit_balances_provider_as_of");
    }
}
