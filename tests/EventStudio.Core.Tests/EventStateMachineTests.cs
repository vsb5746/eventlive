using EventStudio.Core.Events;

namespace EventStudio.Core.Tests;

public class EventStateMachineTests
{
    [Theory]
    [InlineData(EventState.Draft, EventState.Scheduled)]
    [InlineData(EventState.Scheduled, EventState.Live)]
    [InlineData(EventState.Live, EventState.Paused)]
    [InlineData(EventState.Paused, EventState.Live)]
    [InlineData(EventState.Live, EventState.Ended)]
    [InlineData(EventState.Ended, EventState.Archived)]
    [InlineData(EventState.Ended, EventState.Deleted)]
    public void Allowed_transitions_succeed(EventState from, EventState to) =>
        EventStateMachine.Transition(from, to).Should().Be(to);

    [Theory]
    [InlineData(EventState.Live, EventState.Deleted)] // must End first
    [InlineData(EventState.Ended, EventState.Live)]
    [InlineData(EventState.Deleted, EventState.Draft)]
    [InlineData(EventState.Draft, EventState.Ended)]
    public void Invalid_transitions_throw(EventState from, EventState to) =>
        FluentActions.Invoking(() => EventStateMachine.Transition(from, to)).Should().Throw<InvalidOperationException>();

    [Fact]
    public void Live_and_paused_are_on_air()
    {
        EventStateMachine.IsOnAir(EventState.Live).Should().BeTrue();
        EventStateMachine.IsOnAir(EventState.Paused).Should().BeTrue();
        EventStateMachine.IsOnAir(EventState.Ended).Should().BeFalse();
    }
}
