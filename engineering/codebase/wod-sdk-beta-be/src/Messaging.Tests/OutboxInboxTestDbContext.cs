using Microsoft.EntityFrameworkCore;
using WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;

namespace WoD.Sdk.Beta.Be.Messaging.Tests;

/// <summary>Minimal context mapping the outbox and inbox entities, as a consumer's host context does.</summary>
public sealed class OutboxInboxTestDbContext(DbContextOptions<OutboxInboxTestDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyOutboxModel();
        modelBuilder.ApplyInboxModel();
    }
}
