using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using WoD.Sdk.Beta.Be.Data.Tests.Harness;
using WoD.Sdk.Beta.Be.Jobs.Core.Leases;
using WoD.Sdk.Beta.Be.Testing.Data.EntityFrameworkCore;

namespace WoD.Sdk.Beta.Be.Data.Tests.Tests;

/// <summary>A session advisory lock on one unpooled connection gives one holder across hosts, frees itself on release, disposal and a lost connection.</summary>
[Collection(DataTestCollection.Name)]
public sealed class PostgresSingleRunnerLeaseTests(DataTestDb testDb)
    : RelationalTestBase<DataTestDb, DataTestDbContext>(testDb)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);
    private readonly string _name = "lease-" + Guid.NewGuid().ToString("N");
    private readonly List<ServiceProvider> _providers = [];

    public override async Task DisposeAsync()
    {
        foreach (ServiceProvider provider in _providers)
        {
            await provider.DisposeAsync();
        }

        await base.DisposeAsync();
    }

    [Fact]
    public async Task TryHold_ShouldGrantOneHolderAcrossTwoLeases()
    {
        ISingleRunnerLease first = NewLease();
        ISingleRunnerLease second = NewLease();

        Assert.True(await first.TryHoldAsync(_name));
        Assert.False(await second.TryHoldAsync(_name));
        Assert.True(await first.TryHoldAsync(_name), "the holder confirms its own lease");
        Assert.True(await second.TryHoldAsync(_name + "-other"), "another name is another lease");
    }

    [Fact]
    public async Task Release_ShouldLetAnotherLeaseTakeIt()
    {
        ISingleRunnerLease first = NewLease();
        ISingleRunnerLease second = NewLease();
        Assert.True(await first.TryHoldAsync(_name));
        Assert.False(await second.TryHoldAsync(_name));

        await first.ReleaseAsync(_name);

        Assert.True(await second.TryHoldAsync(_name));
        Assert.False(await first.TryHoldAsync(_name));
    }

    [Fact]
    public async Task Dispose_ShouldFreeEveryLease()
    {
        ServiceProvider firstHost = NewProvider();
        ISingleRunnerLease first = firstHost.GetRequiredService<ISingleRunnerLease>();
        ISingleRunnerLease second = NewLease();
        Assert.True(await first.TryHoldAsync(_name + "-a"));
        Assert.True(await first.TryHoldAsync(_name + "-b"));
        Assert.False(await second.TryHoldAsync(_name + "-a"));

        await firstHost.DisposeAsync();

        Assert.True(await second.TryHoldAsync(_name + "-a"));
        Assert.True(await second.TryHoldAsync(_name + "-b"));
    }

    [Fact]
    public async Task LostConnection_ShouldDropTheHold_AndAnotherLeaseTakesIt()
    {
        string application = "wod-lease-" + Guid.NewGuid().ToString("N")[..12];
        ISingleRunnerLease first = NewLease(application);
        ISingleRunnerLease second = NewLease();
        Assert.True(await first.TryHoldAsync(_name));

        await using var context = TestDb.NewContext();
        await context.Database.ExecuteSqlAsync(
            $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = {application}");

        DateTime deadline = DateTime.UtcNow + Patience;
        while (!await second.TryHoldAsync(_name))
        {
            Assert.True(DateTime.UtcNow < deadline, "the server should free the lock once the backend is gone");
            await Task.Delay(50);
        }

        Assert.False(await first.TryHoldAsync(_name), "the first lease reconnects, forgets its hold and finds the lock taken");
    }

    private ISingleRunnerLease NewLease(string? application = null) => NewProvider(application).GetRequiredService<ISingleRunnerLease>();

    private ServiceProvider NewProvider(string? application = null)
    {
        var connection = new NpgsqlConnectionStringBuilder(TestDb.ConnectionString);
        if (application is not null)
        {
            connection.ApplicationName = application;
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresSingleRunnerLease(options => options.ConnectionString = connection.ConnectionString);
        ServiceProvider provider = services.BuildServiceProvider();
        _providers.Add(provider);
        return provider;
    }
}
