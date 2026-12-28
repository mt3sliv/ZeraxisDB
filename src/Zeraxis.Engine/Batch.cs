using System.Collections.Immutable;
using Zeraxis.Core;

namespace Zeraxis.Engine;

public readonly record struct RevisionInput(RevisionId Revision, Amendment Amendment);
public readonly record struct BatchScope(string Name, string BusinessKey);

/// <summary>A grant for one existing record or, with no record, rows created by this scope.</summary>
public sealed record BatchTarget(string Table, string Column, Gtri? Record = null);

public sealed class Batch
{
    public string Name { get; }
    public string BusinessKey { get; }
    public BatchScope Scope => new(Name, BusinessKey);
    public Guid IdempotencyKey { get; }
    public string PipelineVersion { get; init; } = "1.0";
    public string? Watermark { get; init; }
    public ImmutableArray<GoldSnapshotId> InputSnapshots { get; init; } = [];
    public ImmutableArray<RevisionInput> InputRevisions { get; init; } = [];
    public ImmutableArray<Guid> Dependencies { get; init; } = [];

    public Batch(string name, string businessKey, Guid? idempotencyKey = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(businessKey);
        Name = name;
        BusinessKey = businessKey;
        IdempotencyKey = idempotencyKey ?? Guid.NewGuid();
        if (IdempotencyKey == Guid.Empty) throw new ArgumentException("Empty idempotency key.");
    }
}

/// <summary>SourceKey identifies the row. ContributionKey distinguishes inputs to the same cell.</summary>
public sealed record BatchInput(string Table, string SourceKey, string Column, object? Value,
    Gtri? Record = null, string? NewKey = null, string ContributionKey = "default")
{
    public OutputKey Key => new(Table, SourceKey, Column, ContributionKey);
}

public readonly record struct OutputKey(string Table, string SourceKey, string Column, string ContributionKey);
public sealed record OwnedInput(Gtri Record, RevisionId Revision, int Ordinal, string Fingerprint,
    bool Present, string? InitialKey);
public sealed record BatchPublication(Guid ExecutionId, GoldSnapshotId Snapshot, Guid? Supersedes,
    ImmutableDictionary<OutputKey, OwnedInput> Outputs, ImmutableArray<Guid> Dependencies, bool Stale = false);

public enum AttemptStatus { Staged, Validated, Promoted, Replayed, Rejected, Failed, Abandoned }

public sealed record BatchExecution(Guid Id, int Number, Batch Batch, GoldSnapshotId Base,
    string Author, DateTimeOffset StagedAt, string InputDigest, string OutputDigest,
    int SourceRows, int InputCount, AttemptStatus Status)
{
    public ImmutableArray<Revision> Changes { get; init; } = [];
    public int Added { get; init; }
    public int Updated { get; init; }
    public int Retracted { get; init; }
    public DateTimeOffset? ValidatedAt { get; init; }
    public string? DecisionActor { get; init; }
    public DateTimeOffset? DecidedAt { get; init; }
    public string? Diagnostic { get; init; }
    public PromotionResult? Result { get; init; }
}

// Compatibility builder for the original embedded Balance API.
public class Attempt(Batch batch)
{
    public Guid Id { get; } = Guid.NewGuid();
    public Batch Batch { get; } = batch;
    public Dictionary<Gtri, List<Contribution<object>>> StagedContributions { get; } = new();
    public string Status { get; internal set; } = "Staged";
}

public record PromotionResult(GoldSnapshotId NewSnapshotId, bool Success, string? Message)
{
    public Guid? ExecutionId { get; init; }
    public CommitId? Commit { get; init; }
}

