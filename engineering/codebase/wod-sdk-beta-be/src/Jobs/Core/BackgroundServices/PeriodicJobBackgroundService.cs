using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WoD.Sdk.Beta.Be.Jobs.Core.Leases;

namespace WoD.Sdk.Beta.Be.Jobs.Core.BackgroundServices;

/// <summary>Runs one periodic job on its configured interval, each pass in a fresh DI scope.</summary>
/// <remarks>
///   - the options are read before each pass and again while waiting, so a change applies to the wait under way; an interval of zero or less leaves the job off until a change turns it on
///   - a failed pass is logged and counted; after passes failed or timed out in a row the wait doubles up to <see cref="PeriodicJobOptions.MaxFailureBackoff"/>, and a success restores the cadence
///   - a pass whose <see cref="PeriodicJobOptions.RunWhen"/> gate is false is counted as skipped
///   - with <see cref="PeriodicJobOptions.SingleRunner"/>, only the host holding the job's lease runs passes; the others count `standby`, and the lease is released at shutdown
///   - a pass that outlives its <see cref="PeriodicJobOptions.PassTimeout"/> is cancelled and counted as timed out
///   - shutdown cancels the pass in flight and ends the loop without an error
/// </remarks>
public sealed class PeriodicJobBackgroundService : BackgroundService
{
    private const int MaxDoublings = 30;
    private static readonly TimeSpan DefaultBackoffLimit = TimeSpan.FromHours(1);
    private static readonly TimeSpan LeaseReleaseBudget = TimeSpan.FromSeconds(5);

    private static readonly Meter Meter = new("WoD.Sdk.Beta.Be.Jobs.Core");
    private static readonly Counter<long> Passes = Meter.CreateCounter<long>("periodic_job.passes");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("periodic_job.duration", "s");

    private readonly string _name;
    private readonly Func<IServiceProvider, CancellationToken, Task> _run;
    private readonly IServiceScopeFactory _scopes;
    private readonly IOptionsMonitor<PeriodicJobOptions> _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<PeriodicJobBackgroundService> _logger;
    private readonly ISingleRunnerLease? _lease;
    private LeaseState _leaseState;
    private TaskCompletionSource _changed = NewSignal();
    private IDisposable? _subscription;
    private PeriodicJobOptions? _lastValid;
    private bool _unreadable;
    private bool _off;
    private int _failures;
    private DateTimeOffset? _anchor;
    private TimeSpan _anchorInterval;

    /// <summary>Creates the loop for one named job.</summary>
    /// <param name="name">The job's name; it names the options and tags logs and metrics.</param>
    /// <param name="run">The pass, given the pass scope's services.</param>
    /// <param name="scopes">The factory that scopes each pass.</param>
    /// <param name="options">The named options, read before each pass.</param>
    /// <param name="clock">The clock that times the interval.</param>
    /// <param name="logger">The logger for failed and timed-out passes.</param>
    /// <param name="lease">The lease a <see cref="PeriodicJobOptions.SingleRunner"/> job holds; <see langword="null"/> when none is registered.</param>
    public PeriodicJobBackgroundService(
        string name,
        Func<IServiceProvider, CancellationToken, Task> run,
        IServiceScopeFactory scopes,
        IOptionsMonitor<PeriodicJobOptions> options,
        TimeProvider clock,
        ILogger<PeriodicJobBackgroundService> logger,
        ISingleRunnerLease? lease = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _name = name;
        _run = run;
        _scopes = scopes;
        _options = options;
        _clock = clock;
        _logger = logger;
        _lease = lease;
    }

    /// <summary>Gets the job's name.</summary>
    public string Name => _name;

    /// <inheritdoc />
    public override void Dispose()
    {
        _subscription?.Dispose();
        base.Dispose();
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _subscription = _options.OnChange((_, name) =>
        {
            if (name == _name)
            {
                Interlocked.Exchange(ref _changed, NewSignal()).TrySetResult();
            }
        });

        try
        {
            TimeSpan initialDelay = ReadOptions().InitialDelay;
            if (initialDelay > TimeSpan.Zero)
            {
                await Task.Delay(initialDelay, _clock, stoppingToken).ConfigureAwait(false);
            }

            await LoopAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown ends the loop; the pass in flight saw the same token.
        }
        finally
        {
            await ReleaseLeaseAsync().ConfigureAwait(false);
            _subscription?.Dispose();
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task LoopAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            stoppingToken.ThrowIfCancellationRequested();
            Task changed = Volatile.Read(ref _changed).Task;
            PeriodicJobOptions options = ReadOptions();
            if (options.Interval <= TimeSpan.Zero)
            {
                if (!_off)
                {
                    _off = true;
                    _failures = 0;
                    _anchor = null;
                    _logger.PeriodicJobOff(_name);
                }

                await ReleaseLeaseAsync().ConfigureAwait(false);
                await changed.WaitAsync(stoppingToken).ConfigureAwait(false);
                continue;
            }

            _off = false;
            DateTimeOffset passStart = _clock.GetUtcNow();
            string outcome = await RunPassAsync(options, stoppingToken).ConfigureAwait(false);
            DateTimeOffset passEnd = _clock.GetUtcNow();
            switch (outcome)
            {
                case "failed" or "timed_out":
                    _failures++;
                    if (BackoffDelay(options) is { } delay)
                    {
                        _logger.PeriodicJobBackingOff(_name, _failures, delay);
                    }

                    break;
                case "succeeded":
                    _failures = 0;
                    break;
            }

            await WaitUntilDueAsync(passStart, passEnd, stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task WaitUntilDueAsync(DateTimeOffset passStart, DateTimeOffset passEnd, CancellationToken stoppingToken)
    {
        while (true)
        {
            Task changed = Volatile.Read(ref _changed).Task;
            PeriodicJobOptions options = ReadOptions();
            if (options.Interval <= TimeSpan.Zero)
            {
                return;
            }

            TimeSpan remaining = Due(options, passStart, passEnd) - _clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            using CancellationTokenSource waiting = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            await Task.WhenAny(Task.Delay(remaining, _clock, waiting.Token), changed).ConfigureAwait(false);
            await waiting.CancelAsync().ConfigureAwait(false);
            stoppingToken.ThrowIfCancellationRequested();
        }
    }

    private DateTimeOffset Due(PeriodicJobOptions options, DateTimeOffset passStart, DateTimeOffset passEnd)
    {
        if (BackoffDelay(options) is { } backoff)
        {
            return passEnd + backoff;
        }

        if (options.Cadence == PeriodicJobCadence.FixedDelay)
        {
            return passEnd + options.Interval;
        }

        if (_anchor is null || _anchorInterval != options.Interval)
        {
            _anchor = passStart;
            _anchorInterval = options.Interval;
        }

        // A tick inside (passStart, passEnd] runs the next pass at once, so missed ticks coalesce into one, as PeriodicTimer did.
        long ticksElapsed = (passStart - _anchor.Value).Ticks / options.Interval.Ticks;
        DateTimeOffset firstTick = _anchor.Value + TimeSpan.FromTicks((ticksElapsed + 1) * options.Interval.Ticks);
        return firstTick <= passEnd ? passEnd : firstTick;
    }

    private TimeSpan? BackoffDelay(PeriodicJobOptions options)
    {
        if (_failures <= 0)
        {
            return null;
        }

        TimeSpan cap = options.MaxFailureBackoff ?? TimeSpan.FromTicks((long)Math.Min(options.Interval.Ticks * 8d, DefaultBackoffLimit.Ticks));
        if (cap <= options.Interval)
        {
            return null;
        }

        double doubled = options.Interval.Ticks * Math.Pow(2, Math.Min(_failures, MaxDoublings));
        return doubled >= cap.Ticks ? cap : TimeSpan.FromTicks((long)doubled);
    }

    private PeriodicJobOptions ReadOptions()
    {
        try
        {
            PeriodicJobOptions options = _options.Get(_name);
            _lastValid = options;
            _unreadable = false;
            return options;
        }
        catch (Exception exception) when (_lastValid is not null)
        {
            // A reload that fails validation must not stop the host: the job keeps the last options that were valid.
            if (!_unreadable)
            {
                _unreadable = true;
                _logger.PeriodicJobOptionsUnreadable(exception, _name);
            }

            return _lastValid;
        }
    }

    private async Task<bool> HoldLeaseAsync(PeriodicJobOptions options, CancellationToken stoppingToken)
    {
        if (!options.SingleRunner)
        {
            await ReleaseLeaseAsync().ConfigureAwait(false);
            return true;
        }

        if (_lease is null)
        {
            throw new InvalidOperationException(
                $"Periodic job '{_name}' asks for a single runner, but no ISingleRunnerLease is registered; call AddPostgresSingleRunnerLease()");
        }

        if (await _lease.TryHoldAsync(_name, stoppingToken).ConfigureAwait(false))
        {
            if (_leaseState != LeaseState.Holding)
            {
                _leaseState = LeaseState.Holding;
                _logger.PeriodicJobLeaseHeld(_name);
            }

            return true;
        }

        if (_leaseState != LeaseState.Standby)
        {
            _leaseState = LeaseState.Standby;
            _logger.PeriodicJobOnStandby(_name);
        }

        return false;
    }

    private async Task ReleaseLeaseAsync()
    {
        bool held = _leaseState == LeaseState.Holding;
        _leaseState = LeaseState.None;
        if (!held || _lease is null)
        {
            return;
        }

        try
        {
            using var budget = new CancellationTokenSource(LeaseReleaseBudget, _clock);
            await _lease.ReleaseAsync(_name, budget.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.PeriodicJobLeaseReleaseFailed(exception, _name);
        }
    }

    private async Task<string> RunPassAsync(PeriodicJobOptions options, CancellationToken stoppingToken)
    {
        using CancellationTokenSource? deadline = options.PassTimeout is { } timeout && timeout > TimeSpan.Zero
            ? new CancellationTokenSource(timeout, _clock)
            : null;
        using CancellationTokenSource pass = deadline is null
            ? CancellationTokenSource.CreateLinkedTokenSource(stoppingToken)
            : CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, deadline.Token);

        long started = _clock.GetTimestamp();
        string outcome = "succeeded";
        try
        {
            if (!await HoldLeaseAsync(options, stoppingToken).ConfigureAwait(false))
            {
                outcome = "standby";
            }
            else
            {
                AsyncServiceScope scope = _scopes.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    if (options.RunWhen is { } gate && !gate(scope.ServiceProvider))
                    {
                        outcome = "skipped";
                    }
                    else
                    {
                        await _run(scope.ServiceProvider, pass.Token).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            outcome = "canceled";
            throw;
        }
        catch (OperationCanceledException) when (deadline is { IsCancellationRequested: true })
        {
            outcome = "timed_out";
            _logger.PeriodicJobTimedOut(_name, options.PassTimeout!.Value);
        }
        catch (Exception exception)
        {
            outcome = "failed";
            if (options.LogExceptionDetails)
            {
                _logger.PeriodicJobFailed(exception, _name);
            }
            else
            {
                _logger.PeriodicJobFailedQuietly(_name, exception.GetType().Name);
            }
        }
        finally
        {
            var tags = new TagList { { "job", _name }, { "outcome", outcome } };
            Passes.Add(1, tags);
            Duration.Record(_clock.GetElapsedTime(started).TotalSeconds, tags);
        }

        return outcome;
    }

    private enum LeaseState
    {
        None,
        Holding,
        Standby,
    }
}
