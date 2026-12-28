using System.Collections.Concurrent;
using Zeraxis.Core;

namespace Zeraxis.Resolvers;

public class ResolverRegistry
{
    private readonly ConcurrentDictionary<(string, string), (ITemporalResolver Implementation, string Options)> _resolvers = new();

    public ResolverRegistry()
    {
        RegisterCustom("LATEST", new LatestResolver<object>());
        RegisterCustom("SUM", new SumResolver());
        RegisterCustom("AVG", new AvgResolver());
        RegisterCustom("COUNT", new CountResolver());
        RegisterCustom("MIN", new MinResolver());
        RegisterCustom("MAX", new MaxResolver());
        RegisterCustom("FIRST", new FirstResolver<object>());
    }

    public void RegisterCustom(string name, ITemporalResolver resolver, string version = "1.0", string options = "")
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        if (name.Length > 128 || version.Length > 64 || name.Any(char.IsControl) || version.Any(char.IsControl))
            throw new ArgumentException("Invalid resolver ID or version.");
        ArgumentNullException.ThrowIfNull(options);
        if (options.Length > 4096) throw new ArgumentException("Resolver options exceed 4096 characters.");
        if (!_resolvers.TryAdd((name.ToUpperInvariant(), version), (resolver, options)))
            throw new InvalidOperationException($"Resolver {name} version {version} already registered.");
    }

    public ITemporalResolver GetResolver(string name, string version = "1.0") =>
        Resolve(name, version).Implementation;

    public (ITemporalResolver Implementation, string Options) Resolve(string name, string version) =>
        _resolvers.TryGetValue((name.ToUpperInvariant(), version), out var resolver)
            ? resolver : throw new InvalidOperationException($"Unknown resolver {name} version {version}.");

    public string GetResolverVersion(string name, string version = "1.0")
    {
        GetResolver(name, version);
        return version;
    }

    public IReadOnlyList<string> GetVersions(string name) =>
        _resolvers.Keys.Where(key => key.Item1 == name.ToUpperInvariant()).Select(key => key.Item2)
            .Order(StringComparer.Ordinal).ToArray();
}

/// <summary>Trusted custom states with this marker must be transitively immutable.
/// Other custom states are never reused between evaluations.</summary>
public interface IImmutableResolverState : IResolverState { }

public class AvgResolver : ITemporalResolver<long, AvgState, decimal?>
{
    public AvgState Initialize() => new(0L, 0);
    public AvgState Apply(AvgState state, Contribution<long> contribution)
    {
        if (!contribution.IsPresent || contribution.IsNull) return state;
        return new(checked(state.Sum + contribution.Payload), checked(state.Count + 1));
    }
    public decimal? GetGold(AvgState state, GoldSnapshotId snapshot) => state.Count == 0 ? null : (decimal)state.Sum / state.Count;
    public bool TryCorrect(AvgState current, Contribution<long> before, Contribution<long> after, out AvgState corrected)
    {
        var sum = new SumResolver();
        if (!sum.TryCorrect(new(current.Sum, current.Count), before, after, out var result))
        {
            corrected = current;
            return false;
        }
        corrected = new(result.Sum, result.Count);
        return true;
    }
}
public record AvgState(long Sum, int Count) : IResolverState;

public class CountResolver : ITemporalResolver<long, CountState, int>
{
    public CountState Initialize() => new(0);
    public CountState Apply(CountState state, Contribution<long> contribution)
    {
        if (!contribution.IsPresent || contribution.IsNull) return state;
        return new(checked(state.Count + 1));
    }
    public int GetGold(CountState state, GoldSnapshotId snapshot) => state.Count;
    public bool TryCorrect(CountState current, Contribution<long> before, Contribution<long> after, out CountState corrected)
    {
        corrected = current;
        int delta = 0;
        if (before.IsPresent && !before.IsNull) delta -= 1;
        if (after.IsPresent && !after.IsNull) delta += 1;
        corrected = new(current.Count + delta);
        return true;
    }
}

public record CountState(int Count) : IResolverState;

public class MinResolver : ITemporalResolver<long, MinState, long?>
{
    public MinState Initialize() => new(long.MaxValue, false);
    public MinState Apply(MinState state, Contribution<long> contribution)
    {
        if (!contribution.IsPresent || contribution.IsNull) return state;
        return new(Math.Min(state.Min, contribution.Payload));
    }
    public long? GetGold(MinState state, GoldSnapshotId snapshot) => state.HasValue ? state.Min : null;
    public bool TryCorrect(MinState current, Contribution<long> before, Contribution<long> after, out MinState corrected)
    {
        corrected = current; // Full replay for MIN in v1 (summary tree in v2)
        return false;
    }
}

public record MinState(long Min, bool HasValue = true) : IResolverState;

public class MaxResolver : ITemporalResolver<long, MaxState, long?>
{
    public MaxState Initialize() => new(long.MinValue, false);
    public MaxState Apply(MaxState state, Contribution<long> contribution)
    {
        if (!contribution.IsPresent || contribution.IsNull) return state;
        return new(Math.Max(state.Max, contribution.Payload));
    }
    public long? GetGold(MaxState state, GoldSnapshotId snapshot) => state.HasValue ? state.Max : null;
    public bool TryCorrect(MaxState current, Contribution<long> before, Contribution<long> after, out MaxState corrected)
    {
        corrected = current; // Full replay for MAX in v1
        return false;
    }
}

public record MaxState(long Max, bool HasValue = true) : IResolverState;

public class FirstResolver<T> : ITemporalResolver<T, FirstState<T>, T?> where T : notnull
{
    public FirstState<T> Initialize() => new(default!, false);
    public FirstState<T> Apply(FirstState<T> state, Contribution<T> contribution)
    {
        if (state.HasValue || !contribution.IsPresent || contribution.IsNull) return state;
        return new(contribution.Payload!, true);
    }
    public T? GetGold(FirstState<T> state, GoldSnapshotId snapshot) => state.HasValue ? state.Value : default;
    public bool TryCorrect(FirstState<T> current, Contribution<T> before, Contribution<T> after, out FirstState<T> corrected)
    {
        corrected = current;
        return false; // Replay for FIRST
    }
}

public record FirstState<T>(T Value, bool HasValue) : IResolverState where T : notnull;

/// <summary>Optional trusted codec for immutable custom prefixes. Encode only bounded,
/// version-specific portable data. Decode must reject invalid input.</summary>
public interface IResolverCheckpointCodec
{
    byte[] Encode(IImmutableResolverState state);
    IImmutableResolverState Decode(ReadOnlySpan<byte> bytes);
}
