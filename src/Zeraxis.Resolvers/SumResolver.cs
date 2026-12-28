using Zeraxis.Core;

namespace Zeraxis.Resolvers;

public class SumResolver : ITemporalResolver<long, SumState, long?>
{
    public SumState Initialize() => new(0, 0);

    public SumState Apply(SumState state, Contribution<long> contribution) =>
        contribution.IsPresent && !contribution.IsNull
            ? new(checked(state.Sum + contribution.Payload), checked(state.Count + 1))
            : state;

    public long? GetGold(SumState state, GoldSnapshotId snapshot) => state.Count == 0 ? null : state.Sum;

    public bool TryCorrect(SumState currentState, Contribution<long> before, Contribution<long> after,
        out SumState corrected)
    {
        bool remove = before.IsPresent && !before.IsNull;
        bool add = after.IsPresent && !after.IsNull;
        Int128 total = (Int128)currentState.Sum - (remove ? before.Payload : 0) + (add ? after.Payload : 0);
        long count = (long)currentState.Count - (remove ? 1 : 0) + (add ? 1 : 0);
        if (total < long.MinValue || total > long.MaxValue || count < 0 || count > int.MaxValue)
        {
            corrected = currentState;
            return false;
        }
        corrected = new((long)total, (int)count);
        return true;
    }
}

public record SumState(long Sum, int Count) : IResolverState;
