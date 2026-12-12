using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;

namespace WoD.Sdk.Beta.Be.Messaging.Tests;

/// <summary>One Postgres container holding the outbox and inbox tables, shared by the tests of a class; each test starts from empty tables.</summary>
public sealed class PostgresOutboxFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder().WithImage("postgres:18-alpine").Build();

    /// <summary>Gets the connection string of the container's database.</summary>
    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        // The bespoke migrator owns this DDL in production (Ef.md); create it directly for the tests.
        await ExecuteAsync(
            """
            CREATE TABLE outbox_messages (
                id                  uuid         NOT NULL,
                type                varchar(500) NOT NULL,
                payload             bytea        NOT NULL,
                content_type        varchar(100) NOT NULL DEFAULT 'application/json',
                occurred_on_utc     timestamptz  NOT NULL,
                headers_json        text         NOT NULL DEFAULT '{}',
                processed_on_utc    timestamptz  NULL,
                attempts            int          NOT NULL DEFAULT 0,
                next_attempt_on_utc timestamptz  NULL,
                error               text         NULL,
                CONSTRAINT pk_outbox_messages PRIMARY KEY (id)
            );
            CREATE INDEX ix_outbox_messages_pending ON outbox_messages (occurred_on_utc) WHERE processed_on_utc IS NULL;
            CREATE TABLE inbox_messages (
                message_id  varchar(200) NOT NULL,
                seen_at_utc timestamptz  NOT NULL DEFAULT now(),
                CONSTRAINT pk_inbox_messages PRIMARY KEY (message_id)
            );
            CREATE INDEX ix_inbox_messages_seen_at ON inbox_messages (seen_at_utc);
            """);
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    /// <summary>Empties both tables.</summary>
    public Task ResetAsync() => ExecuteAsync("TRUNCATE outbox_messages, inbox_messages;");

    /// <summary>Runs a statement on a raw command (not ExecuteSqlRaw, which string.Formats the text and would choke on the braces in a default).</summary>
    /// <param name="sql">The statement.</param>
    public async Task ExecuteAsync(string sql)
    {
        await using var context = NewContext();
        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Creates a context over the container with the SDK's snake_case convention.</summary>
    public OutboxInboxTestDbContext NewContext() => new(
        new DbContextOptionsBuilder<OutboxInboxTestDbContext>().UseNpgsql(ConnectionString).UseSnakeCaseNamingConvention().Options);
}
