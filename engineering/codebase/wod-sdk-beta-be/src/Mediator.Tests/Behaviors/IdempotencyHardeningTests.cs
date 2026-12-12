using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using WoD.Sdk.Beta.Be.Foundation.Errors;
using WoD.Sdk.Beta.Be.Foundation.Results;
using WoD.Sdk.Beta.Be.Mediator.ExceptionHandling;
using WoD.Sdk.Beta.Be.Mediator.Idempotency;
using WoD.Sdk.Beta.Be.Mediator.Result;
using Xunit;
using PlainResult = WoD.Sdk.Beta.Be.Foundation.Results.Result;

namespace WoD.Sdk.Beta.Be.Mediator.Tests.Behaviors;

/// <summary>Audit B1 guards: result carriers round-trip, pending slots expire, the TTL and key are stable, and mediator registration is idempotent.</summary>
public sealed class IdempotencyHardeningTests
{
    private sealed record Pay(string IdempotencyKey) : IRequest<int>, IIdempotent;

    private sealed record Ping : INotification;

    private sealed class PingHandler : INotificationHandler<Ping>
    {
        public ValueTask HandleAsync(Ping notification, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed record Boom : IRequest<AppResult<int>>;

    private sealed class BoomHandler : IRequestHandler<Boom, AppResult<int>>
    {
        public ValueTask<AppResult<int>> HandleAsync(Boom request, CancellationToken cancellationToken) => throw new InvalidOperationException("boom");
    }

    [Fact]
    public void ResultFailures_ShouldRoundTripThroughJson()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var error = AppErrorFactory.NotFound("missing");

        var plain = JsonSerializer.Deserialize<PlainResult>(JsonSerializer.Serialize(PlainResult.Fail(error), options), options);
        var valued = JsonSerializer.Deserialize<Result<int>>(JsonSerializer.Serialize(Result<int>.Fail(error), options), options);
        var app = JsonSerializer.Deserialize<AppResult<int>>(JsonSerializer.Serialize(AppResult<int>.Fail(error), options), options);

        plain.Should().BeOfType<PlainResult.Failure>().Which.Error.Type.Should().Be(AppErrorType.NotFound);
        valued.Should().BeOfType<Result<int>.Failure>().Which.Error.Message.Should().Be("missing");
        app.Should().BeOfType<AppResult<int>.Failure>().Which.Error.Message.Should().Be("missing");
    }

    [Fact]
    public async Task PendingSlot_ShouldExpireWithItsLease()
    {
        var clock = new Clock();
        var store = new InMemoryIdempotencyRepository(new IdempotencyOptions { PendingLease = TimeSpan.FromMinutes(2) }, clock);
        await store.TryAcquireAsync("k", typeof(int), default);

        var early = () => store.TryAcquireAsync("k", typeof(int), default);
        await early.Should().ThrowAsync<AppException>();

        clock.Advance(TimeSpan.FromMinutes(3));
        (await store.TryAcquireAsync("k", typeof(int), default)).Acquired.Should().BeTrue();
    }

    [Fact]
    public async Task Interceptor_ShouldUseTheConfiguredTtlAndAVersionFreeKey()
    {
        var spy = new SpyStore();
        var interceptor = new DeduplicatingInterceptor<Pay, int>(spy, options: new IdempotencyOptions { Ttl = TimeSpan.FromMinutes(7) });

        await interceptor.HandleAsync(new Pay("k"), () => ValueTask.FromResult(1), default);

        spy.Ttl.Should().Be(TimeSpan.FromMinutes(7));
        spy.Key.Should().Contain(nameof(Pay)).And.NotContain("Version=");
    }

    [Fact]
    public void AddMediator_ShouldNotDuplicateHandlersOrInterceptorsWhenRepeated()
    {
        var services = new ServiceCollection()
            .AddMediator(typeof(IdempotencyHardeningTests).Assembly)
            .AddMediator(typeof(IdempotencyHardeningTests).Assembly)
            .AddMediatorInterceptor(typeof(DeduplicatingInterceptor<,>))
            .AddMediatorInterceptor(typeof(DeduplicatingInterceptor<,>));

        services.Count(d => d.ServiceType == typeof(INotificationHandler<Ping>)).Should().Be(1);
        services.Count(d => d.ImplementationType == typeof(ExceptionMappingInterceptor<,>)).Should().Be(1);
        services.Count(d => d.ImplementationType == typeof(DeduplicatingInterceptor<,>)).Should().Be(1);
    }

    [Fact]
    public async Task ExceptionToResultOptOut_ShouldSurviveALaterAddMediator()
    {
        var provider = new ServiceCollection()
            .AddLogging()
            .AddMediator(o => o.ExceptionToResult = false, typeof(IdempotencyHardeningTests).Assembly)
            .AddMediator(typeof(IdempotencyHardeningTests).Assembly)
            .BuildServiceProvider();

        var send = () => provider.GetRequiredService<ISender>().SendAsync(new Boom(), default).AsTask();

        await send.Should().ThrowAsync<InvalidOperationException>();
    }

    private sealed class SpyStore : IIdempotencyRepository
    {
        public string? Key { get; private set; }

        public TimeSpan Ttl { get; private set; }

        public Task<(bool Acquired, object? CachedResponse, Guid Ownership)> TryAcquireAsync(string key, Type responseType, CancellationToken cancellationToken)
        {
            Key = key;
            return Task.FromResult<(bool, object?, Guid)>((true, null, Guid.NewGuid()));
        }

        public Task StoreAsync(string key, Guid ownership, object? response, TimeSpan ttl, CancellationToken cancellationToken)
        {
            Ttl = ttl;
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(string key, Guid ownership, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
