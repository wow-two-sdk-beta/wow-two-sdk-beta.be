using System.Collections;
using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using WoD.Sdk.Beta.Be.Jobs.Core.PersonOperations;
using Xunit;

namespace WoD.Sdk.Beta.Be.Foundation.Tests.Jobs.Core;

/// <summary>
/// Person-bound operations: which reaction a signal meets, who stays untouched, the caller's token and disposal, and a signal
/// remembered for work that starts late.
/// </summary>
public sealed class PersonOperationTrackerTests : IDisposable
{
    private const string Person = "person-1";
    private const string Organization = "org-1";
    private const string Session = "session-1";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-11-05T10:00:00Z"));
    private readonly List<ServiceProvider> _providers = [];

    public void Dispose()
    {
        foreach (var provider in _providers)
            provider.Dispose();
    }

    [Fact]
    public async Task Default_ShouldContinueOnSignOut_AndCancelOnAccessLoss()
    {
        var tracker = Tracker();
        using var lease = tracker.Begin(Operation());

        (await tracker.SessionEndedAsync(Session, Person)).Should().Be(0);
        lease.CancellationToken.IsCancellationRequested.Should().BeFalse();
        lease.CancelReason.Should().BeNull();

        (await tracker.AccessLostAsync(Person, Organization)).Should().Be(1);
        lease.CancellationToken.IsCancellationRequested.Should().BeTrue();
        lease.CancelReason.Should().Be("access_lost");
    }

    [Fact]
    public async Task LiveOperation_TiedToASession_ShouldCancelOnThatSignOutOnly()
    {
        var tracker = Tracker();
        using var lease = tracker.Begin(Operation() with { SessionId = Session });

        (await tracker.SessionEndedAsync("session-2", Person)).Should().Be(0, "another sign-in of the same person ended");
        lease.CancelReason.Should().BeNull();

        (await tracker.SessionEndedAsync(Session, Person)).Should().Be(1);
        lease.CancellationToken.IsCancellationRequested.Should().BeTrue();
        lease.CancelReason.Should().Be("session_ended");
    }

    [Fact]
    public async Task Operation_TiedToASession_ShouldContinue_WhenItDeclaredContinue()
    {
        var tracker = Tracker();
        using var lease = tracker.Begin(Operation() with { SessionId = Session, OnSessionEnded = PersonOperationReaction.Continue });

        (await tracker.SessionEndedAsync(Session, Person)).Should().Be(0);

        lease.CancellationToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task OnSessionEndedCancel_WithNoSession_ShouldMatchBySubject()
    {
        var tracker = Tracker();
        using var lease = tracker.Begin(Operation() with { OnSessionEnded = PersonOperationReaction.Cancel });

        (await tracker.SessionEndedAsync(Session, "person-2")).Should().Be(0);
        lease.CancelReason.Should().BeNull();

        (await tracker.SessionEndedAsync(Session, Person)).Should().Be(1);
        lease.CancelReason.Should().Be("session_ended");
    }

    [Fact]
    public async Task AnotherPerson_ShouldStayUntouched()
    {
        var tracker = Tracker();
        using var mine = tracker.Begin(Operation() with { OnSessionEnded = PersonOperationReaction.Cancel, OrganizationId = Organization });
        using var theirs = tracker.Begin(Operation() with { Subject = "person-2", OnSessionEnded = PersonOperationReaction.Cancel, OrganizationId = Organization, SessionId = "session-2" });

        (await tracker.SessionEndedAsync(Session, Person)).Should().Be(1);
        (await tracker.AccessLostAsync(Person, Organization)).Should().Be(0, "the person's own operation is already cancelled");

        mine.CancellationToken.IsCancellationRequested.Should().BeTrue();
        theirs.CancellationToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task AccessLost_ShouldMatchTheOrganization_OrTheSubjectAloneWithNone()
    {
        var tracker = Tracker();
        using var inOrganization = tracker.Begin(Operation() with { OrganizationId = Organization });
        using var elsewhere = tracker.Begin(Operation() with { OrganizationId = "org-2" });
        using var noOrganization = tracker.Begin(Operation());
        using var blankOrganization = tracker.Begin(Operation() with { OrganizationId = "" });

        (await tracker.AccessLostAsync(Person, Organization)).Should().Be(3);

        inOrganization.CancellationToken.IsCancellationRequested.Should().BeTrue();
        elsewhere.CancellationToken.IsCancellationRequested.Should().BeFalse();
        noOrganization.CancellationToken.IsCancellationRequested.Should().BeTrue();
        blankOrganization.CancellationToken.IsCancellationRequested.Should().BeTrue("a missing claim must not escape the signal");
    }

    [Fact]
    public async Task OnAccessLostContinue_ShouldKeepRunning()
    {
        var tracker = Tracker();
        using var lease = tracker.Begin(Operation() with { OnAccessLost = PersonOperationReaction.Continue });

        (await tracker.AccessLostAsync(Person, Organization)).Should().Be(0);

        lease.CancellationToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task CallersToken_ShouldStillCancel_WithNoReason()
    {
        var tracker = Tracker();
        using var caller = new CancellationTokenSource();
        using var lease = tracker.Begin(Operation(), caller.Token);

        caller.Cancel();

        lease.CancellationToken.IsCancellationRequested.Should().BeTrue();
        lease.CancelReason.Should().BeNull();
        (await tracker.AccessLostAsync(Person, Organization)).Should().Be(0, "the caller cancelled it first");
        lease.CancelReason.Should().BeNull();
    }

    [Fact]
    public async Task SecondSignal_ShouldNotCountAgain_NorReplaceTheReason()
    {
        var tracker = Tracker();
        using var lease = tracker.Begin(Operation() with { SessionId = Session });

        (await tracker.SessionEndedAsync(Session, Person)).Should().Be(1);
        (await tracker.AccessLostAsync(Person, Organization)).Should().Be(0);

        lease.CancelReason.Should().Be("session_ended");
    }

    [Fact]
    public async Task Disposal_ShouldRemoveTheLease_AndKeepItsTokenReadable()
    {
        var tracker = Tracker();
        var lease = tracker.Begin(Operation());

        lease.Dispose();
        lease.Dispose();

        (await tracker.AccessLostAsync(Person, Organization)).Should().Be(0);
        lease.CancelReason.Should().BeNull();
        lease.CancellationToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task LateBegin_ShouldBeCancelledByASignalSinceItWasAccepted_AndNotOnceTheMemoryPassed()
    {
        var tracker = Tracker();
        var accepted = _time.GetUtcNow();
        _time.Advance(TimeSpan.FromSeconds(1));
        (await tracker.AccessLostAsync(Person, Organization)).Should().Be(0);
        (await tracker.SessionEndedAsync(Session, Person)).Should().Be(0);

        _time.Advance(TimeSpan.FromMinutes(59));
        using (var late = tracker.Begin(Operation() with { OrganizationId = Organization, AcceptedAt = accepted }))
        {
            late.CancellationToken.IsCancellationRequested.Should().BeTrue();
            late.CancelReason.Should().Be("access_lost");
        }

        using (var lateLive = tracker.Begin(Operation() with { OnAccessLost = PersonOperationReaction.Continue, SessionId = Session, AcceptedAt = accepted }))
            lateLive.CancelReason.Should().Be("session_ended");

        using (var otherOrganization = tracker.Begin(Operation() with { OrganizationId = "org-2", AcceptedAt = accepted }))
            otherOrganization.CancellationToken.IsCancellationRequested.Should().BeFalse();

        using (var continuesOnSignOut = tracker.Begin(Operation() with { OnAccessLost = PersonOperationReaction.Continue, AcceptedAt = accepted }))
            continuesOnSignOut.CancellationToken.IsCancellationRequested.Should().BeFalse();

        _time.Advance(TimeSpan.FromMinutes(1));
        using var afterMemory = tracker.Begin(Operation() with { OrganizationId = Organization, SessionId = Session, AcceptedAt = accepted });
        afterMemory.CancellationToken.IsCancellationRequested.Should().BeFalse();
        afterMemory.CancelReason.Should().BeNull();
    }

    [Fact]
    public async Task NewWork_ShouldNotBeHeldToAnEarlierSignal_AfterTheAccessCameBack()
    {
        var tracker = Tracker();
        await tracker.AccessLostAsync(Person, Organization);
        _time.Advance(TimeSpan.FromMinutes(1));

        using (var asked = tracker.Begin(Operation() with { OrganizationId = Organization }))
            asked.CancellationToken.IsCancellationRequested.Should().BeFalse("no AcceptedAt: it starts as it is asked for");

        using var acceptedSince = tracker.Begin(Operation() with { OrganizationId = Organization, AcceptedAt = _time.GetUtcNow() });
        acceptedSince.CancellationToken.IsCancellationRequested.Should().BeFalse("accepted after the signal");
    }

    [Fact]
    public async Task SignalMemory_ShouldFollowTheOption_AndZeroTurnsItOff()
    {
        var accepted = _time.GetUtcNow() - TimeSpan.FromSeconds(1);
        var shorter = Tracker(o => o.SignalMemory = TimeSpan.FromMinutes(5));
        await shorter.AccessLostAsync(Person, Organization);
        _time.Advance(TimeSpan.FromMinutes(5));
        using (var late = shorter.Begin(Operation() with { AcceptedAt = accepted }))
            late.CancellationToken.IsCancellationRequested.Should().BeFalse();

        var off = Tracker(o => o.SignalMemory = TimeSpan.Zero);
        await off.AccessLostAsync(Person, Organization);
        using (var immediately = off.Begin(Operation() with { AcceptedAt = accepted }))
            immediately.CancellationToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task Memory_ShouldBeSweptOnEachSignal_AndARepeatKeepsOneEntry()
    {
        var tracker = Tracker();
        for (var i = 0; i < 10; i++)
            await tracker.SessionEndedAsync($"session-{i}", Person);
        await tracker.AccessLostAsync(Person, Organization);
        await tracker.AccessLostAsync(Person, Organization);
        RememberedCount(tracker).Should().Be(11);

        _time.Advance(TimeSpan.FromHours(1));
        await tracker.AccessLostAsync("person-2", Organization);

        RememberedCount(tracker).Should().Be(1, "every older signal has expired");
    }

    [Fact]
    public async Task CallbackThatThrows_ShouldNotKeepTheSignalFromTheOthers()
    {
        var tracker = Tracker();
        using var failing = tracker.Begin(Operation() with { Name = "failing" });
        using var healthy = tracker.Begin(Operation() with { Name = "healthy" });
        failing.CancellationToken.Register(() => throw new InvalidOperationException("callback failed"));

        (await tracker.AccessLostAsync(Person, Organization)).Should().Be(2);

        failing.CancellationToken.IsCancellationRequested.Should().BeTrue();
        healthy.CancellationToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Callback_ShouldReadTheReason_AndMayDisposeItsOwnLease()
    {
        var tracker = Tracker();
        var lease = tracker.Begin(Operation());
        string? reasonSeen = null;
        lease.CancellationToken.Register(() =>
        {
            reasonSeen = lease.CancelReason;
            lease.Dispose();
        });

        (await tracker.AccessLostAsync(Person, Organization)).Should().Be(1);

        reasonSeen.Should().Be("access_lost");
        lease.CancelReason.Should().Be("access_lost");
    }

    [Fact]
    public async Task Signals_ShouldRaceBeginAndDisposeSafely()
    {
        var tracker = Tracker(o => o.SignalMemory = TimeSpan.Zero);
        using var stop = new CancellationTokenSource();
        var signalling = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await tracker.AccessLostAsync(Person, Organization);
                await tracker.SessionEndedAsync(Session, Person);
            }
        });
        var workers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 5_000; i++)
            {
                using var lease = tracker.Begin(Operation() with { SessionId = Session });
                lease.CancellationToken.Register(static () => { });
            }
        }));

        await Task.WhenAll(workers);
        await stop.CancelAsync();
        await signalling;

        (await tracker.AccessLostAsync(Person, Organization)).Should().Be(0, "every lease was disposed");
    }

    [Fact]
    public async Task SessionEndedAsync_ShouldCancelHereThenRelay()
    {
        PersonOperationLease? lease = null;
        var reasonsWhenRelayed = new List<string?>();
        var relay = new RecordingRelay(_ => reasonsWhenRelayed.Add(lease!.CancelReason));
        var tracker = Tracker(relay: relay);
        lease = tracker.Begin(Operation() with { SessionId = Session });

        (await tracker.SessionEndedAsync(Session, Person)).Should().Be(1);
        (await tracker.AccessLostAsync(Person, Organization)).Should().Be(0, "the session signal cancelled it first");

        reasonsWhenRelayed.Should().HaveCount(2);
        reasonsWhenRelayed[0].Should().Be("session_ended", "the local cancel comes before the relay");
        relay.Sent.Should().Equal(
            new PersonOperationSignal { Reason = "session_ended", Subject = Person, SessionId = Session },
            new PersonOperationSignal { Reason = "access_lost", Subject = Person, OrganizationId = Organization });
        lease.Dispose();
    }

    [Fact]
    public async Task RelayFailure_ShouldPropagateAfterTheLocalCancel()
    {
        var relay = new RecordingRelay { Failure = new InvalidOperationException("relay down") };
        var tracker = Tracker(relay: relay);
        using var lease = tracker.Begin(Operation());

        var send = async () => await tracker.AccessLostAsync(Person, Organization);

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("relay down");
        lease.CancelReason.Should().Be("access_lost", "the local cancel came first");

        relay.Failure = null;
        (await tracker.AccessLostAsync(Person, Organization)).Should().Be(0, "a retry cancels nothing new");
        relay.Sent.Should().HaveCount(2, "the retry relays again");
    }

    [Fact]
    public void ApplyRelayed_ShouldCancelAndRemember_WithoutRelayingAgain()
    {
        var relay = new RecordingRelay();
        var tracker = Tracker(relay: relay);
        var accepted = _time.GetUtcNow();
        _time.Advance(TimeSpan.FromSeconds(1));
        using var running = tracker.Begin(Operation() with { SessionId = Session });
        var signal = new PersonOperationSignal { Reason = "session_ended", Subject = Person, SessionId = Session };

        tracker.ApplyRelayed(signal).Should().Be(1);
        tracker.ApplyRelayed(signal).Should().Be(0, "a repeat cancels nothing new");

        running.CancelReason.Should().Be("session_ended");
        using var late = tracker.Begin(Operation() with { SessionId = Session, AcceptedAt = accepted });
        late.CancelReason.Should().Be("session_ended", "a relayed signal is remembered like a local one");
        relay.Sent.Should().BeEmpty("a relayed signal never travels again");
    }

    [Fact]
    public void ApplyRelayed_ShouldRefuseAMalformedSignal()
    {
        var tracker = Tracker();

        var unknownReason = () => tracker.ApplyRelayed(new PersonOperationSignal { Reason = "other", Subject = Person });
        var blankSubject = () => tracker.ApplyRelayed(new PersonOperationSignal { Reason = "access_lost", Subject = " ", OrganizationId = Organization });
        var noSession = () => tracker.ApplyRelayed(new PersonOperationSignal { Reason = "session_ended", Subject = Person });
        var noOrganization = () => tracker.ApplyRelayed(new PersonOperationSignal { Reason = "access_lost", Subject = Person });

        unknownReason.Should().Throw<ArgumentException>();
        blankSubject.Should().Throw<ArgumentException>();
        noSession.Should().Throw<ArgumentException>();
        noOrganization.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Begin_ShouldRejectABlankSubject()
    {
        var begin = () => Tracker().Begin(Operation() with { Subject = " " });

        begin.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Registration_ShouldKeepOneSingleton_AndValidateTheMemory()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPersonOperations();
        services.AddPersonOperations();
        services.Count(descriptor => descriptor.ServiceType == typeof(IPersonOperationTracker)).Should().Be(1);
        services.Count(descriptor => descriptor.ServiceType == typeof(IPersonOperationSignalRelay)).Should().Be(1);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IPersonOperationTracker>().Should().BeSameAs(provider.GetRequiredService<IPersonOperationTracker>());

        var negative = new ServiceCollection();
        negative.AddLogging();
        negative.AddPersonOperations(o => o.SignalMemory = TimeSpan.FromSeconds(-1));
        using var invalid = negative.BuildServiceProvider();
        var resolve = () => invalid.GetRequiredService<IPersonOperationTracker>();
        resolve.Should().Throw<OptionsValidationException>();
    }

    private static PersonOperationDeclaration Operation() => new() { Name = "export", Subject = Person };

    private static int RememberedCount(IPersonOperationTracker tracker)
    {
        var field = tracker.GetType().GetField("_remembered", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return ((ICollection)field.GetValue(tracker)!).Count;
    }

    private IPersonOperationTracker Tracker(Action<PersonOperationOptions>? configure = null, IPersonOperationSignalRelay? relay = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        if (relay is not null)
            services.AddSingleton(relay);
        services.AddPersonOperations(configure);
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        return provider.GetRequiredService<IPersonOperationTracker>();
    }

    private sealed class RecordingRelay(Action<PersonOperationSignal>? onSend = null) : IPersonOperationSignalRelay
    {
        public List<PersonOperationSignal> Sent { get; } = [];

        public Exception? Failure { get; set; }

        public ValueTask SendAsync(PersonOperationSignal signal, CancellationToken cancellationToken = default)
        {
            Sent.Add(signal);
            onSend?.Invoke(signal);
            return Failure is { } failure ? ValueTask.FromException(failure) : ValueTask.CompletedTask;
        }
    }
}
