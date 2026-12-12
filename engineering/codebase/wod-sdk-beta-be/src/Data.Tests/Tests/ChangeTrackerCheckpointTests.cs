using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using WoD.Sdk.Beta.Be.Data.EntityFrameworkCore.Tracking;

namespace WoD.Sdk.Beta.Be.Data.Tests.Tests;

/// <summary>A restore detaches only what the work since the capture added, changed, deleted or reached.</summary>
public sealed class ChangeTrackerCheckpointTests
{
    [Fact]
    public async Task Restore_ShouldKeepEntitiesTheWorkNeverTouched()
    {
        await using var connection = await OpenAsync();
        await using var context = await CreateAsync(connection);
        var customer = new Customer { Id = 1, Name = "ada" };
        context.Customers.Add(customer);
        await context.SaveChangesAsync();
        var checkpoint = ChangeTrackerCheckpoint.Capture(context);

        int detached = checkpoint.Restore();

        Assert.Equal(0, detached);
        Assert.Equal(EntityState.Unchanged, context.Entry(customer).State);
    }

    [Fact]
    public async Task Restore_ShouldDetachEntitiesAddedAfterTheCapture()
    {
        await using var connection = await OpenAsync();
        await using var context = await CreateAsync(connection);
        var customer = new Customer { Id = 1, Name = "ada" };
        context.Customers.Add(customer);
        await context.SaveChangesAsync();
        var checkpoint = ChangeTrackerCheckpoint.Capture(context);
        var added = new Order { Id = 10, CustomerId = 99 };
        context.Orders.Add(added);

        int detached = checkpoint.Restore();

        Assert.Equal(1, detached);
        Assert.Equal(EntityState.Detached, context.Entry(added).State);
        Assert.Equal(EntityState.Unchanged, context.Entry(customer).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restore_ShouldDetachAnEntityTheWorkChanged_SavedOrNot(bool saved)
    {
        await using var connection = await OpenAsync();
        await using var context = await CreateAsync(connection);
        var customer = new Customer { Id = 1, Name = "ada" };
        context.Customers.Add(customer);
        await context.SaveChangesAsync();
        var checkpoint = ChangeTrackerCheckpoint.Capture(context);
        customer.Name = "grace";
        if (saved)
        {
            await context.SaveChangesAsync();
        }

        int detached = checkpoint.Restore();

        Assert.Equal(1, detached);
        Assert.Equal(EntityState.Detached, context.Entry(customer).State);
    }

    [Fact]
    public async Task Restore_ShouldDetachAnOwnerWhoseCollectionGainedAnItem_SoALaterSaveInsertsNothing()
    {
        await using var connection = await OpenAsync();
        await using var context = await CreateAsync(connection);
        var customer = new Customer { Id = 1, Name = "ada" };
        context.Customers.Add(customer);
        await context.SaveChangesAsync();
        var checkpoint = ChangeTrackerCheckpoint.Capture(context);
        var added = new Order { Id = 10, CustomerId = 1, Address = new Address { Street = "main" } };
        customer.Orders.Add(added);

        checkpoint.Restore();

        Assert.Equal(EntityState.Detached, context.Entry(customer).State);
        Assert.Equal(EntityState.Detached, context.Entry(added).State);
        Assert.Equal(0, await context.SaveChangesAsync());
        Assert.Equal(0, await context.Orders.CountAsync());
    }

    [Fact]
    public async Task Restore_ShouldDetachTheOwnerOfAChangedOwnedEntity()
    {
        await using var connection = await OpenAsync();
        await using var context = await CreateAsync(connection);
        var order = new Order { Id = 10, CustomerId = 1, Address = new Address { Street = "main" } };
        var customer = new Customer { Id = 1, Name = "ada", Orders = [order] };
        context.Customers.Add(customer);
        await context.SaveChangesAsync();
        var checkpoint = ChangeTrackerCheckpoint.Capture(context);
        var address = order.Address;
        address.Street = "side";

        checkpoint.Restore();

        Assert.Equal(EntityState.Detached, context.Entry(address).State);
        Assert.Equal(EntityState.Detached, context.Entry(order).State);
        Assert.Equal(EntityState.Detached, context.Entry(customer).State); // reached through its collection
    }

    [Fact]
    public async Task Restore_ShouldDetachTheOwnerOfARemovedChild_WhoseCollectionIsNowStale()
    {
        await using var connection = await OpenAsync();
        await using var context = await CreateAsync(connection);
        var order = new Order { Id = 10, CustomerId = 1, Address = new Address { Street = "main" } };
        var customer = new Customer { Id = 1, Name = "ada", Orders = [order] };
        var bystander = new Customer { Id = 2, Name = "grace" };
        context.Customers.AddRange(customer, bystander);
        await context.SaveChangesAsync();
        var checkpoint = ChangeTrackerCheckpoint.Capture(context);
        customer.Orders.Remove(order);

        checkpoint.Restore();

        Assert.Equal(EntityState.Detached, context.Entry(order).State);
        Assert.Equal(EntityState.Detached, context.Entry(customer).State);
        Assert.Equal(EntityState.Unchanged, context.Entry(bystander).State);
    }

    [Fact]
    public async Task Restore_ShouldDetachTheOwnerOfARemovedManyToManyLink()
    {
        await using var connection = await OpenAsync();
        await using var context = await CreateAsync(connection);
        var tag = new Tag { Id = 5, Label = "vip" };
        var other = new Tag { Id = 6, Label = "late" };
        var customer = new Customer { Id = 1, Name = "ada", Tags = [tag] };
        context.Customers.Add(customer);
        context.Tags.Add(other);
        await context.SaveChangesAsync();
        var checkpoint = ChangeTrackerCheckpoint.Capture(context);
        customer.Tags.Remove(tag);

        checkpoint.Restore();

        Assert.Equal(EntityState.Detached, context.Entry(customer).State);
        Assert.Equal(EntityState.Detached, context.Entry(tag).State);
        Assert.Equal(EntityState.Unchanged, context.Entry(other).State);
    }

    private static async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<ShopContext> CreateAsync(SqliteConnection connection)
    {
        var context = new ShopContext(new DbContextOptionsBuilder<ShopContext>().UseSqlite(connection).Options);
        await context.Database.EnsureCreatedAsync();
        return context;
    }

    private sealed class Customer
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public List<Order> Orders { get; set; } = [];

        public List<Tag> Tags { get; set; } = [];
    }

    private sealed class Tag
    {
        public int Id { get; set; }

        public string Label { get; set; } = string.Empty;

        public List<Customer> Customers { get; set; } = [];
    }

    private sealed class Order
    {
        public int Id { get; set; }

        public int CustomerId { get; set; }

        public Address? Address { get; set; }
    }

    private sealed class Address
    {
        public string Street { get; set; } = string.Empty;
    }

    private sealed class ShopContext(DbContextOptions<ShopContext> options) : DbContext(options)
    {
        public DbSet<Customer> Customers => Set<Customer>();

        public DbSet<Order> Orders => Set<Order>();

        public DbSet<Tag> Tags => Set<Tag>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Customer>(entity =>
            {
                entity.HasKey(customer => customer.Id);
                entity.HasMany(customer => customer.Orders).WithOne().HasForeignKey(order => order.CustomerId);
                entity.HasMany(customer => customer.Tags).WithMany(tag => tag.Customers);
            });
            modelBuilder.Entity<Order>(entity =>
            {
                entity.HasKey(order => order.Id);
                entity.OwnsOne(order => order.Address);
            });
        }
    }
}
