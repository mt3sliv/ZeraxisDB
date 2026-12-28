using Zeraxis.Core;

namespace Zeraxis.Resolvers;

/// <summary>
/// LATEST resolver: the most recent effective approved contribution.
/// Older amendments to non-current values do not affect current gold.
/// </summary>
public class LatestResolver<T> : ITemporalResolver<T, LatestState<T>, T?>
    where T : notnull
{
    public LatestState<T> Initialize() => new(default, true);

    public LatestState<T> Apply(LatestState<T> state, Contribution<T> contribution)
    {
        // Caller supplies effective inputs in logical revision and ordinal order.
        if (!contribution.IsPresent) return state;
        if (contribution.IsNull)
        {
            return new LatestState<T>(default, true);
        }

        return new LatestState<T>(contribution.Payload, false);
    }

    public T? GetGold(LatestState<T> state, GoldSnapshotId snapshot) => state.IsNull ? default : state.Value;

    public bool TryCorrect(LatestState<T> currentState, Contribution<T> before, Contribution<T> after, out LatestState<T> corrected)
    {
        // For reference implementation and oracle parity, LATEST usually replays from history.
        // Incremental optimization is possible but not in MVP reference.
        corrected = currentState;
        return false;
    }
}

public record LatestState<T>(T? Value, bool IsNull) : IResolverState;



