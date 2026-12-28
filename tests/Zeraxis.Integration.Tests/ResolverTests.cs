using Xunit;
using Zeraxis.Core;
using Zeraxis.Resolvers;
using Zeraxis.Engine;

namespace Zeraxis.Integration.Tests;

/// <summary>
/// Tests for the reference resolver implementations and oracle behavior matching the plan.
/// </summary>
public class ResolverTests
{
    [Fact]
    public void SumResolver_AccumulatesContributions_Correctly()
    {
        var resolver = new SumResolver();
        var state = resolver.Initialize();

        // Contributions: 100, 20, 30, 25 -> gold 175
        var contributions = new[]
        {
            new Contribution<long>(new RevisionId(0), Amendment.Original, 0, true, false, 100L),
            new Contribution<long>(new RevisionId(1), Amendment.Original, 0, true, false, 20L),
            new Contribution<long>(new RevisionId(2), Amendment.Original, 0, true, false, 30L),
            new Contribution<long>(new RevisionId(3), Amendment.Original, 0, true, false, 25L)
        };

        foreach (var c in contributions)
        {
            state = resolver.Apply(state, c);
        }

        var gold = resolver.GetGold(state, GoldSnapshotId.From(1));
        Assert.Equal(175L, gold);

        // Test incremental correction: change Z1 from 20 to 25 -> should become 180
        var before = contributions[1];
        var after = before with { Payload = 25L };
        var correctedState = state;
        if (resolver.TryCorrect(state, before, after, out var temp))
        {
            correctedState = temp;
        }
        else
        {
            // Replay for correctness
            correctedState = resolver.Initialize();
            foreach (var c in contributions)
            {
                var toApply = c.Revision.Value == 1 ? after : c;
                correctedState = resolver.Apply(correctedState, toApply);
            }
        }

        var correctedGold = resolver.GetGold(correctedState, GoldSnapshotId.From(2));
        Assert.Equal(180L, correctedGold);
    }

    [Fact]
    public void LatestResolver_BehavesAsExpected()
    {
        var resolver = new LatestResolver<string>();
        var state = resolver.Initialize();

        var contributions = new[]
        {
            new Contribution<string>(new RevisionId(0), Amendment.Original, 0, true, false, "Initial"),
            new Contribution<string>(new RevisionId(1), Amendment.Original, 0, true, false, "Updated")
        };

        foreach (var c in contributions)
        {
            state = resolver.Apply(state, c);
        }

        var gold = resolver.GetGold(state, GoldSnapshotId.From(1));
        Assert.Equal("Updated", gold);

        // Amendment to older revision should not affect LATEST in this case
        var oldBefore = contributions[0];
        var oldAfter = oldBefore with { Payload = "OldChange" };
        Assert.False(resolver.TryCorrect(state, oldBefore, oldAfter, out _));
        var replay = resolver.Apply(resolver.Apply(resolver.Initialize(), oldAfter), contributions[1]);
        Assert.Equal("Updated", resolver.GetGold(replay, GoldSnapshotId.From(2)));
    }
}
