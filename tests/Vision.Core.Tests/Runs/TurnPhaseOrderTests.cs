namespace Vision.Core.Tests;

/// <summary>Ported from ChatResponsivenessTests.swift: the phase card ticks the phases a turn has left behind.</summary>
public sealed class TurnPhaseOrderTests
{
    [Fact]
    public void PhasesBehindTheCurrentOneAreDone()
    {
        Assert.True(TurnPhases.IsDone(TurnPhase.Planning, TurnPhase.Execution));
        Assert.False(TurnPhases.IsDone(TurnPhase.Execution, TurnPhase.Execution));
        Assert.True(TurnPhases.IsDone(TurnPhase.Execution, TurnPhase.Validation));
        Assert.False(TurnPhases.IsDone(TurnPhase.Validation, TurnPhase.Execution)); // sent back from validation
        Assert.All(TurnPhases.All, phase => Assert.True(TurnPhases.IsDone(phase, TurnPhase.Results)));
    }
}
