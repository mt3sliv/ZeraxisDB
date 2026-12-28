namespace Zeraxis.Core;

/// <summary>
/// Resolver input after validation. The engine stores the explicit operation on Input.
/// Used for both original (W0) and amendments (W>0).
/// </summary>
public readonly record struct Contribution<T>(
    RevisionId Revision,
    Amendment Amendment,
    int Ordinal,           // For multiple contributions per (Z,W,cell)
    bool IsPresent,
    bool IsNull,
    T Payload)
    where T : notnull;

public enum ContributionOperation
{
    Assign,           // Default for LATEST
    Contribute,       // For SUM, COUNT, etc.
    Retract,          // Remove a prior contribution
    InsertRow,
    DeleteRow,
    SchemaChange
}

/// <summary>
/// Resolver state for a column. Specific to resolver type.
/// </summary>
public interface IResolverState { }

/// <summary>
/// Non-generic base for registry (allows specific generic resolvers to be registered).
/// </summary>
public interface ITemporalResolver
{
    IResolverState Initialize();
    IResolverState Apply(IResolverState state, Contribution<object> contribution);
    object? GetGold(IResolverState state, GoldSnapshotId snapshot);
    bool TryCorrect(IResolverState currentState, Contribution<object> before, Contribution<object> after, out IResolverState corrected);
}

/// <summary>
/// Basic contract for a temporal resolver.
/// The reference implementation uses full replay for oracle correctness.
/// </summary>
public interface ITemporalResolver<TInput, TState, TResult> : ITemporalResolver
    where TInput : notnull
    where TState : IResolverState
{
    new TState Initialize();
    TState Apply(TState state, Contribution<TInput> contribution);
    TResult GetGold(TState state, GoldSnapshotId snapshot);

    /// <summary>
    /// Attempts incremental correction. Returns false if replay required.
    /// </summary>
    bool TryCorrect(TState currentState, Contribution<TInput> before, Contribution<TInput> after, out TState corrected);

    private static Contribution<TInput> ConvertInput(Contribution<object> input) =>
        new(input.Revision, input.Amendment, input.Ordinal, input.IsPresent, input.IsNull,
            input.IsPresent && !input.IsNull ? (TInput)input.Payload : default!);

    IResolverState ITemporalResolver.Initialize() => Initialize();
    IResolverState ITemporalResolver.Apply(IResolverState state, Contribution<object> input) =>
        Apply((TState)state, ConvertInput(input));
    object? ITemporalResolver.GetGold(IResolverState state, GoldSnapshotId snapshot) =>
        GetGold((TState)state, snapshot);
    bool ITemporalResolver.TryCorrect(IResolverState state, Contribution<object> before,
        Contribution<object> after, out IResolverState corrected)
    {
        bool accepted = TryCorrect((TState)state, ConvertInput(before), ConvertInput(after), out var candidate);
        corrected = accepted ? candidate : state;
        return accepted;
    }
}

