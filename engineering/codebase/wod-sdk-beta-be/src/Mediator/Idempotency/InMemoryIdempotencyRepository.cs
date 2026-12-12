using Microsoft.Extensions.Caching.Memory;
using WoD.Sdk.Beta.Be.Foundation.Errors;

namespace WoD.Sdk.Beta.Be.Mediator.Idempotency;

/// <summary>Accesses process-local idempotency ownership and expiring response records.</summary>
/// <remarks>
///   - concurrent owners receive a conflict; ownership lasts until store, release or the pending lease lapses; this is not a distributed lock
///   - the stored responses live in a <see cref="MemoryCache"/> this repository owns, not the shared <c>IMemoryCache</c>: they are state, and a cache clear (such as a reconnect's local eviction) must not drop them
/// </remarks>
/// <param name="options">Optional pending lease; null keeps the default.</param>
/// <param name="timeProvider">Optional clock the lease uses; null uses the system clock.</param>
public sealed class InMemoryIdempotencyRepository(IdempotencyOptions? options = null, TimeProvider? timeProvider = null) : IIdempotencyRepository, IDisposable
{
    private readonly object _gate = new();
    private readonly MemoryCache _responses = new(new MemoryCacheOptions());
    private readonly TimeSpan _lease = options?.PendingLease ?? new IdempotencyOptions().PendingLease;
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<string, (Type ResponseType, Guid Ownership, DateTimeOffset Expires)> _pending = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public Task<(bool Acquired, object? CachedResponse, Guid Ownership)> TryAcquireAsync(
        string key,
        Type responseType,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(responseType);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_responses.TryGetValue(key, out CachedIdempotentResponse? existing))
            {
                if (existing!.ResponseType != responseType)
                {
                    throw AppErrorFactory.Conflict("The idempotency key belongs to another response contract.").ToException();
                }
                return Task.FromResult((false, existing.Response, Guid.Empty));
            }
            var ownership = Guid.NewGuid();
            var now = _clock.GetUtcNow();
            if (_pending.TryGetValue(key, out var held) && held.Expires > now)
            {
                throw AppErrorFactory.Conflict("An operation with this idempotency key is still in progress.").ToException();
            }
            _pending[key] = (responseType, ownership, now + _lease);
            return Task.FromResult<(bool, object?, Guid)>((true, null, ownership));
        }
    }

    /// <inheritdoc />
    public Task StoreAsync(string key, Guid ownership, object? response, TimeSpan ttl, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        lock (_gate)
        {
            if (!_pending.TryGetValue(key, out var slot) || slot.Ownership != ownership)
            {
                throw new InvalidOperationException("Acquire the idempotency key before storing its response.");
            }
            Type responseType = slot.ResponseType;
            if (response is not null && !responseType.IsInstanceOfType(response))
            {
                throw new InvalidOperationException("The response does not match the acquired response contract.");
            }
            _responses.Set(key, new CachedIdempotentResponse { ResponseType = responseType, Response = response }, ttl);
            _pending.Remove(key);
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ReleaseAsync(string key, Guid ownership, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_pending.TryGetValue(key, out var slot) && slot.Ownership == ownership)
            {
                _pending.Remove(key);
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>Releases the response store.</summary>
    public void Dispose() => _responses.Dispose();
}
