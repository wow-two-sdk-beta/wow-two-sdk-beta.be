using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using WoD.Sdk.Beta.Be.Jobs.Core;
using WoD.Sdk.Beta.Be.Jobs.Core.BackgroundServices;
using WoD.Sdk.Beta.Be.Jobs.Core.Leases;
using Xunit;

namespace WoD.Sdk.Beta.Be.Foundation.Tests.Jobs.Core;

/// <summary>Periodic jobs run each pass in a fresh scope, survive a failed or hung pass, stop with the host and stay off at a zero interval.</summary>
public sealed class PeriodicJobTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StepSize = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Passes_RunOnTheIntervalEachInAFreshScope()
    {
        var probe = new JobProbe();
        var clock = new FakeTimeProvider();
        using IHost host = await StartAsync(probe, clock, options => options.Interval = Interval);

        await AdvanceUntilAsync(clock, () => probe.Passes >= 3);

        probe.Instances.Distinct().Should().HaveCount(probe.Passes, "every pass resolves the scoped service from its own scope");
    }

    [Fact]
    public async Task FirstPass_RunsAtOnceAndTheSecondWaitsForTheInterval()
    {
        var probe = new JobProbe();
        var clock = new FakeTimeProvider();
        using IHost host = await StartAsync(probe, clock, options => options.Interval = Interval);

        await WaitUntilAsync(() => probe.Passes == 1);
        await Task.Delay(100);
        probe.Passes.Should().Be(1, "no time has passed on the job's clock");

        await AdvanceUntilAsync(clock, () => probe.Passes == 2);
    }

    [Fact]
    public async Task ZeroInterval_LeavesTheJobOff()
    {
        var probe = new JobProbe();
        var clock = new FakeTimeProvider();
        using IHost host = await StartAsync(probe, clock, options => options.Interval = TimeSpan.Zero);

        await AdvanceSeveralAsync(clock, TimeSpan.FromMinutes(1), 5);
        probe.Passes.Should().Be(0);
    }

    [Fact]
    public async Task ZeroInterval_ShouldStartPassing_WhenAReloadTurnsTheJobOn()
    {
        var probe = new JobProbe();
        var clock = new FakeTimeProvider();
        (IHost host, IConfigurationRoot configuration) = await StartConfiguredAsync(probe, clock, "0");
        using (host)
        {
            await AdvanceSeveralAsync(clock, TimeSpan.FromMinutes(1), 3);
            probe.Passes.Should().Be(0);

            configuration["Probe:Seconds"] = "30";
            configuration.Reload();

            await AdvanceUntilAsync(clock, () => probe.Passes >= 1);
        }
    }

    [Fact]
    public async Task IntervalChange_ShouldApplyToTheWaitUnderWay()
    {
        var probe = new JobProbe();
        var clock = new FakeTimeProvider();
        (IHost host, IConfigurationRoot configuration) = await StartConfiguredAsync(probe, clock, "3600");
        using (host)
        {
            await WaitUntilAsync(() => probe.Passes == 1);
            await AdvanceSeveralAsync(clock, TimeSpan.FromSeconds(10), 3);
            probe.Passes.Should().Be(1, "the interval is an hour and only 30 seconds have passed");

            configuration["Probe:Seconds"] = "60";
            configuration.Reload();
            for (var step = 0; step < 30 && probe.Passes < 2; step++)
            {
                await AdvanceSeveralAsync(clock, TimeSpan.FromSeconds(10), 1);
            }

            probe.Passes.Should().BeGreaterThanOrEqualTo(2, "the reloaded one-minute interval applies to the wait already under way");
            probe.Starts.ElementAt(1).Should().BeBefore(probe.Starts.First() + TimeSpan.FromSeconds(90));
        }
    }

    [Fact]
    public async Task Interval_IsReadWhenTheHostStartsSoLaterConfigurationCounts()
    {
        var probe = new JobProbe();
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddScoped<ProbeService>();
        builder.Services.AddSingleton(probe);
        var clock = new FakeTimeProvider();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddPeriodicJob<ProbeService>(
            "probe",
            (service, ct) => service.RunAsync(ct),
            (options, services) => options.Interval =
                TimeSpan.FromSeconds(services.GetRequiredService<IConfiguration>().GetValue("Probe:Seconds", 30)));
        builder.Configuration.AddInMemoryCollection([new("Probe:Seconds", "0")]);
        using IHost host = builder.Build();
        await host.StartAsync();

        await AdvanceSeveralAsync(clock, TimeSpan.FromMinutes(1), 5);
        probe.Passes.Should().Be(0, "a test override applied after registration turns the job off");
    }

    [Fact]
    public async Task InvalidReload_ShouldKeepTheLastValidOptions_AndTheLoopGoesOn()
    {
        var probe = new JobProbe();
        var clock = new FakeTimeProvider();
        var logs = new LogRecorder();
        (IHost host, IConfigurationRoot configuration) = await StartConfiguredAsync(probe, clock, "30", logs);
        using (host)
        {
            await WaitUntilAsync(() => probe.Passes == 1);

            configuration["Probe:DelaySeconds"] = "-5";
            try
            {
                configuration.Reload();
            }
            catch (AggregateException)
            {
                // The options monitor's own refresh refuses the invalid value and says so to the caller.
            }

            await AdvanceUntilAsync(clock, () => probe.Passes >= 3);
            Job(host).ExecuteTask!.IsCompleted.Should().BeFalse("an invalid reload never stops the loop");
            logs.Messages.Should().Contain(message => message.Contains("could not read its options", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task FailedPass_IsLoggedAndTheNextPassRuns()
    {
        var probe = new JobProbe { FailFirstPass = true };
        var clock = new FakeTimeProvider();
        var logs = new LogRecorder();
        using IHost host = await StartAsync(probe, clock, options => options.Interval = Interval, logs);

        await AdvanceUntilAsync(clock, () => probe.Passes >= 2);

        Job(host).ExecuteTask!.IsCompleted.Should().BeFalse("a failed pass never ends the loop");
        logs.Messages.Should().Contain(message => message.Contains("Periodic job probe failed a pass", StringComparison.Ordinal));
        logs.Exceptions.Should().ContainSingle(exception => exception.Message == "pass-sentinel");
    }

    [Fact]
    public async Task QuietFailureLogging_LogsOnlyTheExceptionType()
    {
        var probe = new JobProbe { FailFirstPass = true };
        var logs = new LogRecorder();
        using IHost host = await StartAsync(
            probe,
            new FakeTimeProvider(),
            options =>
            {
                options.Interval = Interval;
                options.LogExceptionDetails = false;
            },
            logs);

        await WaitUntilAsync(() => logs.Messages.Any(message => message.Contains("failed a pass", StringComparison.Ordinal)));

        logs.Messages.Should().Contain(message => message.Contains("(InvalidOperationException)", StringComparison.Ordinal));
        logs.Exceptions.Should().BeEmpty();
        logs.Messages.Should().NotContain(message => message.Contains("pass-sentinel", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PassTimeout_CancelsAHungPassAndTheLoopContinues()
    {
        var probe = new JobProbe { HangFirstPass = true };
        var clock = new FakeTimeProvider();
        var logs = new LogRecorder();
        using IHost host = await StartAsync(
            probe,
            clock,
            options =>
            {
                options.Interval = Interval;
                options.PassTimeout = TimeSpan.FromSeconds(5);
            },
            logs);

        await WaitUntilAsync(() => probe.Started.Task.IsCompleted);
        await AdvanceUntilAsync(clock, () => probe.Passes >= 2);

        probe.CanceledPasses.Should().Be(1);
        logs.Messages.Should().Contain(message => message.Contains("ran past its", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Shutdown_CancelsThePassInFlightAndEndsQuietly()
    {
        var probe = new JobProbe { HangFirstPass = true };
        var logs = new LogRecorder();
        IHost host = await StartAsync(probe, new FakeTimeProvider(), options => options.Interval = Interval, logs);
        await probe.Started.Task.WaitAsync(Patience);

        using var budget = new CancellationTokenSource(Patience);
        await host.StopAsync(budget.Token);
        host.Dispose();

        probe.CanceledPasses.Should().Be(1);
        logs.Messages.Should().NotContain(message => message.Contains("failed a pass", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FixedRate_StartsPassesOnTicks()
    {
        var probe = new JobProbe();
        var clock = new FakeTimeProvider();
        using IHost host = await StartAsync(
            probe,
            clock,
            options =>
            {
                options.Interval = Interval;
                options.Cadence = PeriodicJobCadence.FixedRate;
            });

        await AdvanceUntilAsync(clock, () => probe.Passes >= 3);
    }

    [Fact]
    public async Task InitialDelay_HoldsTheFirstPass()
    {
        var probe = new JobProbe();
        var clock = new FakeTimeProvider();
        using IHost host = await StartAsync(
            probe,
            clock,
            options =>
            {
                options.Interval = Interval;
                options.InitialDelay = TimeSpan.FromMinutes(5);
            });

        await Task.Delay(100);
        probe.Passes.Should().Be(0);
        await AdvanceUntilAsync(clock, () => probe.Passes == 1, TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task RunWhen_ShouldSkipPassesWhileFalse()
    {
        var probe = new JobProbe();
        var clock = new FakeTimeProvider();
        var gate = new GateSwitch();
        using var outcomes = new OutcomeCounter();
        using IHost host = await StartAsync(probe, clock, options =>
        {
            options.Interval = Interval;
            options.RunWhen = _ => gate.Open;
        });

        await AdvanceSeveralAsync(clock, Interval, 3);
        await WaitUntilAsync(() => outcomes.Count("skipped") >= 2);
        probe.Passes.Should().Be(0, "the gate is closed, so no pass runs");

        gate.Open = true;
        await AdvanceUntilAsync(clock, () => probe.Passes >= 1);
        outcomes.Count("succeeded").Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task FailureBackoff_ShouldDoubleTheWaitUpToItsCap_AndASuccessResetsIt()
    {
        var probe = new JobProbe { FailFirstPasses = 4 };
        var clock = new FakeTimeProvider();
        using IHost host = await StartAsync(probe, clock, options =>
        {
            options.Interval = TimeSpan.FromMinutes(1);
            options.MaxFailureBackoff = TimeSpan.FromMinutes(5);
        });

        await StepUntilAsync(clock, () => probe.Passes >= 6);

        AssertGaps(probe, 2, 4, 5, 5, 1);
    }

    [Fact]
    public async Task Backoff_ByDefault_ShouldCapAtEightIntervals()
    {
        var probe = new JobProbe { FailFirstPasses = 6 };
        var clock = new FakeTimeProvider();
        var logs = new LogRecorder();
        using IHost host = await StartAsync(probe, clock, options => options.Interval = TimeSpan.FromMinutes(1), logs);

        await StepUntilAsync(clock, () => probe.Passes >= 6);

        AssertGaps(probe, 2, 4, 8, 8, 8);
        logs.Messages.Should().Contain(message => message.Contains("failed 6 passes in a row; the next pass waits 00:08:00", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Backoff_ByDefault_ShouldCapAtOneHour()
    {
        var probe = new JobProbe { FailFirstPasses = 6 };
        var clock = new FakeTimeProvider();
        var logs = new LogRecorder();
        TimeSpan step = TimeSpan.FromMinutes(1);
        using IHost host = await StartAsync(probe, clock, options => options.Interval = TimeSpan.FromMinutes(10), logs);

        await StepUntilAsync(clock, () => probe.Passes >= 6, step);

        AssertGaps(probe, step, 20, 40, 60, 60, 60);
        logs.Messages.Should().Contain(message => message.Contains("failed 5 passes in a row; the next pass waits 01:00:00", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(60)]
    [InlineData(120)]
    public async Task Backoff_ByDefault_ShouldBeOff_WhenTheIntervalIsAnHourOrMore(int intervalMinutes)
    {
        var probe = new JobProbe { FailFirstPasses = 4 };
        var clock = new FakeTimeProvider();
        TimeSpan step = TimeSpan.FromMinutes(intervalMinutes / 60);
        using IHost host = await StartAsync(probe, clock, options => options.Interval = TimeSpan.FromMinutes(intervalMinutes));

        await StepUntilAsync(clock, () => probe.Passes >= 4, step);

        AssertGaps(probe, step, intervalMinutes, intervalMinutes, intervalMinutes);
    }

    [Fact]
    public async Task NoBackoff_WhenMaxFailureBackoffIsZero_ShouldKeepTheCadenceAfterAFailure()
    {
        var probe = new JobProbe { FailFirstPasses = 3 };
        var clock = new FakeTimeProvider();
        using IHost host = await StartAsync(probe, clock, options =>
        {
            options.Interval = TimeSpan.FromMinutes(1);
            options.MaxFailureBackoff = TimeSpan.Zero;
        });

        await StepUntilAsync(clock, () => probe.Passes >= 4);

        AssertGaps(probe, 1, 1, 1);
    }

    [Fact]
    public async Task SingleRunner_ShouldRunOnlyOnTheLeaseHolder()
    {
        var board = new LeaseBoard();
        var clock = new FakeTimeProvider();
        var holderProbe = new JobProbe();
        var standbyProbe = new JobProbe();
        var holderLogs = new LogRecorder();
        var standbyLogs = new LogRecorder();
        using var outcomes = new OutcomeCounter();
        using IHost holder = await StartAsync(holderProbe, clock, options => ConfigureSingleRunner(options), holderLogs, board.For("a"));
        await WaitUntilAsync(() => holderProbe.Passes == 1);
        using IHost standby = await StartAsync(standbyProbe, clock, options => ConfigureSingleRunner(options), standbyLogs, board.For("b"));

        await WaitUntilAsync(() => outcomes.Count("standby") >= 1);
        await AdvanceSeveralAsync(clock, Interval, 4);

        standbyProbe.Passes.Should().Be(0, "only the lease holder runs the job");
        holderProbe.Passes.Should().BeGreaterThanOrEqualTo(2);
        holderLogs.Messages.Should().Contain(message => message.Contains("Periodic job probe runs on this host now", StringComparison.Ordinal));
        standbyLogs.Messages.Should().ContainSingle(message => message.Contains("Periodic job probe is on standby; another host holds its lease", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SingleRunner_ShouldTakeOver_WhenTheHolderReleases()
    {
        var board = new LeaseBoard();
        var clock = new FakeTimeProvider();
        var holderProbe = new JobProbe();
        var standbyProbe = new JobProbe();
        using var outcomes = new OutcomeCounter();
        IHost holder = await StartAsync(holderProbe, clock, options => ConfigureSingleRunner(options), leaseOf: board.For("a"));
        await WaitUntilAsync(() => holderProbe.Passes == 1);
        using IHost standby = await StartAsync(standbyProbe, clock, options => ConfigureSingleRunner(options), leaseOf: board.For("b"));
        await WaitUntilAsync(() => outcomes.Count("standby") >= 1);

        await holder.StopAsync();
        holder.Dispose();
        await AdvanceUntilAsync(clock, () => standbyProbe.Passes >= 1);

        board.HolderOf("probe").Should().Be("b");
    }

    [Fact]
    public async Task SingleRunner_WithoutALease_ShouldFailEachPass()
    {
        var probe = new JobProbe();
        var clock = new FakeTimeProvider();
        var logs = new LogRecorder();
        using var outcomes = new OutcomeCounter();
        using IHost host = await StartAsync(probe, clock, options => ConfigureSingleRunner(options), logs);

        await AdvanceUntilAsync(clock, () => outcomes.Count("failed") >= 2);

        probe.Passes.Should().Be(0, "a job that needs a lease never runs without one");
        logs.Exceptions.Should().Contain(exception => exception.Message.Contains("no ISingleRunnerLease is registered", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SingleRunner_ShouldReleaseTheLeaseAtShutdown()
    {
        var board = new LeaseBoard();
        var probe = new JobProbe();
        IHost host = await StartAsync(probe, new FakeTimeProvider(), options => ConfigureSingleRunner(options), leaseOf: board.For("a"));
        await WaitUntilAsync(() => probe.Passes == 1);
        board.HolderOf("probe").Should().Be("a");

        await host.StopAsync();
        host.Dispose();

        board.HolderOf("probe").Should().BeNull("the loop gives its lease up when the host stops");
    }

    [Fact]
    public async Task StopAsync_DuringABackoffWait_ShouldReleaseTheLeaseAndEnd()
    {
        var board = new LeaseBoard();
        var probe = new JobProbe { FailFirstPasses = 3 };
        var clock = new FakeTimeProvider();
        var logs = new LogRecorder();
        IHost host = await StartAsync(
            probe, clock, options => { options.Interval = TimeSpan.FromMinutes(1); options.SingleRunner = true; }, logs, board.For("a"));
        await WaitUntilAsync(() => logs.Messages.Any(message => message.Contains("failed 1 passes in a row; the next pass waits 00:02:00", StringComparison.Ordinal)));
        board.HolderOf("probe").Should().Be("a", "a failing pass keeps the lease");

        using var stopBudget = new CancellationTokenSource(Patience);
        await host.StopAsync(stopBudget.Token);
        Job(host).ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue("a stop during the backoff wait ends the loop without an error");
        host.Dispose();
        clock.Advance(TimeSpan.FromMinutes(10));
        await Task.Delay(100);

        board.HolderOf("probe").Should().BeNull("the loop gives its lease up when it stops in a backoff wait");
        probe.Passes.Should().Be(1, "no pass runs after the stop");
    }

    [Fact]
    public void SameName_IsRefusedAtComposition()
    {
        var services = new ServiceCollection();
        services.AddPeriodicJob("sweep", (_, _) => Task.CompletedTask);

        var act = () => services.AddPeriodicJob("sweep", (_, _) => Task.CompletedTask);

        act.Should().Throw<InvalidOperationException>().WithMessage("*sweep*");
    }

    [Fact]
    public async Task DistinctJobs_RunSideBySide()
    {
        var first = new ConcurrentBag<string>();
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddPeriodicJob("a", (_, _) => Add(first, "a"), (options, _) => options.Interval = Interval);
        builder.Services.AddPeriodicJob("b", (_, _) => Add(first, "b"), (options, _) => options.Interval = Interval);
        using IHost host = builder.Build();
        await host.StartAsync();

        await WaitUntilAsync(() => first.Distinct().Count() == 2);
        host.Services.GetServices<IHostedService>().OfType<PeriodicJobBackgroundService>().Select(job => job.Name)
            .Should().BeEquivalentTo("a", "b");

        static Task Add(ConcurrentBag<string> bag, string value)
        {
            bag.Add(value);
            return Task.CompletedTask;
        }
    }

    private static PeriodicJobOptions ConfigureSingleRunner(PeriodicJobOptions options)
    {
        options.Interval = Interval;
        options.SingleRunner = true;
        options.MaxFailureBackoff = TimeSpan.Zero;
        return options;
    }

    private static async Task<IHost> StartAsync(
        JobProbe probe, TimeProvider clock, Action<PeriodicJobOptions> configure, LogRecorder? logs = null, ISingleRunnerLease? leaseOf = null)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        if (logs is not null)
        {
            builder.Logging.ClearProviders().AddProvider(logs);
        }

        builder.Services.AddSingleton(probe);
        builder.Services.AddSingleton(clock);
        if (leaseOf is not null)
        {
            builder.Services.AddSingleton(leaseOf);
        }

        builder.Services.AddScoped<ProbeService>();
        builder.Services.AddPeriodicJob<ProbeService>("probe", (service, ct) => service.RunAsync(ct), configure);
        IHost host = builder.Build();
        await host.StartAsync();
        return host;
    }

    private static async Task<(IHost Host, IConfigurationRoot Configuration)> StartConfiguredAsync(
        JobProbe probe, FakeTimeProvider clock, string seconds, LogRecorder? logs = null)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        if (logs is not null)
        {
            builder.Logging.ClearProviders().AddProvider(logs);
        }

        builder.Services.AddScoped<ProbeService>();
        builder.Services.AddSingleton(probe);
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddPeriodicJob<ProbeService>(
            "probe",
            (service, ct) => service.RunAsync(ct),
            (options, services) =>
            {
                var configuration = services.GetRequiredService<IConfiguration>();
                options.Interval = TimeSpan.FromSeconds(configuration.GetValue("Probe:Seconds", 30));
                options.InitialDelay = TimeSpan.FromSeconds(configuration.GetValue("Probe:DelaySeconds", 0));
            });
        builder.Configuration.AddInMemoryCollection([new("Probe:Seconds", seconds)]);
        IHost host = builder.Build();
        await host.StartAsync();
        return (host, builder.Configuration);
    }

    private static async Task AdvanceSeveralAsync(FakeTimeProvider clock, TimeSpan step, int count)
    {
        for (var i = 0; i < count; i++)
        {
            clock.Advance(step);
            await Task.Delay(20);
        }
    }

    private static async Task StepUntilAsync(FakeTimeProvider clock, Func<bool> condition, TimeSpan? step = null)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the job should reach the expected state");
            clock.Advance(step ?? StepSize);
            await Task.Delay(20);
        }
    }

    private static void AssertGaps(JobProbe probe, params int[] expectedMinutes) => AssertGaps(probe, StepSize, expectedMinutes);

    private static void AssertGaps(JobProbe probe, TimeSpan step, params int[] expectedMinutes)
    {
        DateTimeOffset[] starts = [.. probe.Starts];
        starts.Length.Should().BeGreaterThanOrEqualTo(expectedMinutes.Length + 1);
        for (var i = 0; i < expectedMinutes.Length; i++)
        {
            TimeSpan gap = starts[i + 1] - starts[i];
            TimeSpan expected = TimeSpan.FromMinutes(expectedMinutes[i]);
            gap.Should().BeGreaterThanOrEqualTo(expected, $"gap {i + 1} follows the backoff");
            gap.Should().BeLessThan(expected + (3 * step), $"gap {i + 1} follows the backoff");
        }
    }

    private static PeriodicJobBackgroundService Job(IHost host) =>
        host.Services.GetServices<IHostedService>().OfType<PeriodicJobBackgroundService>().Single();

    private static async Task AdvanceUntilAsync(FakeTimeProvider clock, Func<bool> condition, TimeSpan? step = null)
    {
        DateTime deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the job should reach the expected state");
            clock.Advance(step ?? Interval);
            await Task.Delay(20);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the job should reach the expected state");
            await Task.Delay(10);
        }
    }

    private sealed class JobProbe
    {
        private int _passes;
        private int _canceled;

        public ConcurrentQueue<Guid> Instances { get; } = new();

        public ConcurrentQueue<DateTimeOffset> Starts { get; } = new();

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool FailFirstPass { get; init; }

        public int FailFirstPasses { get; init; }

        public bool HangFirstPass { get; init; }

        public int Passes => Volatile.Read(ref _passes);

        public int CanceledPasses => Volatile.Read(ref _canceled);

        public int NextPass() => Interlocked.Increment(ref _passes);

        public void Canceled() => Interlocked.Increment(ref _canceled);
    }

    private sealed class ProbeService(JobProbe probe, TimeProvider clock)
    {
        private readonly Guid _instance = Guid.NewGuid();

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            probe.Instances.Enqueue(_instance);
            probe.Starts.Enqueue(clock.GetUtcNow());
            int pass = probe.NextPass();
            probe.Started.TrySetResult();
            if (pass <= probe.FailFirstPasses)
            {
                throw new InvalidOperationException("pass-sentinel");
            }

            if (pass == 1 && probe.FailFirstPass)
            {
                throw new InvalidOperationException("pass-sentinel");
            }

            if (pass == 1 && probe.HangFirstPass)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    probe.Canceled();
                    throw;
                }
            }
        }
    }

    private sealed class LeaseBoard
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, string> _holders = new(StringComparer.Ordinal);

        public ISingleRunnerLease For(string host) => new Handle(this, host);

        public string? HolderOf(string name)
        {
            lock (_gate)
            {
                return _holders.GetValueOrDefault(name);
            }
        }

        private sealed class Handle(LeaseBoard board, string host) : ISingleRunnerLease
        {
            public ValueTask<bool> TryHoldAsync(string name, CancellationToken cancellationToken = default)
            {
                lock (board._gate)
                {
                    if (!board._holders.TryGetValue(name, out string? holder))
                    {
                        board._holders[name] = host;
                        return ValueTask.FromResult(true);
                    }

                    return ValueTask.FromResult(holder == host);
                }
            }

            public ValueTask ReleaseAsync(string name, CancellationToken cancellationToken = default)
            {
                lock (board._gate)
                {
                    if (board._holders.GetValueOrDefault(name) == host)
                    {
                        board._holders.Remove(name);
                    }
                }

                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class GateSwitch
    {
        public volatile bool Open;
    }

    private sealed class OutcomeCounter : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentDictionary<string, int> _counts = new();

        public OutcomeCounter()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "WoD.Sdk.Beta.Be.Jobs.Core" && instrument.Name == "periodic_job.passes")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                string? outcome = null;
                foreach (KeyValuePair<string, object?> tag in tags)
                {
                    if (tag.Key == "outcome")
                    {
                        outcome = tag.Value as string;
                    }
                }

                if (outcome is not null)
                {
                    _counts.AddOrUpdate(outcome, (int)value, (_, count) => count + (int)value);
                }
            });
            _listener.Start();
        }

        public int Count(string outcome) => _counts.GetValueOrDefault(outcome);

        public void Dispose() => _listener.Dispose();
    }

    private sealed class LogRecorder : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ConcurrentQueue<Exception> Exceptions { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Recorder(this);

        public void Dispose()
        {
        }

        private sealed class Recorder(LogRecorder owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                owner.Messages.Enqueue(formatter(state, exception));
                if (exception is not null)
                {
                    owner.Exceptions.Enqueue(exception);
                }
            }
        }
    }
}
