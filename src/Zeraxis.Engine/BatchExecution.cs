using System.Collections.Immutable;
using Zeraxis.Core;

namespace Zeraxis.Engine;

public partial class InMemoryEngine
{
    private readonly Dictionary<BatchScope, ImmutableHashSet<BatchTarget>> _grants = new();
    private readonly Dictionary<Guid, BatchExecution> _executions = new();
    private readonly Dictionary<Guid, ImmutableArray<BatchInput>> _staged = new();
    private readonly Dictionary<Guid, PreparedBatch> _prepared = new();
    private readonly Dictionary<Guid, string> _requests = new();
    private readonly Dictionary<Guid, PromotionResult> _committed = new();
    private readonly Dictionary<BatchScope, int> _numbers = new();

    private void ClearBatches()
    {
        _grants.Clear();
        _executions.Clear();
        _staged.Clear();
        _prepared.Clear();
        _requests.Clear();
        _committed.Clear();
        _numbers.Clear();
    }

    public void DefineScope(BatchScope scope, params BatchTarget[] targets)
    {
        lock (_gate)
        {
            CheckWriter();
            var view = Current;
            ArgumentException.ThrowIfNullOrWhiteSpace(scope.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(scope.BusinessKey);
            var grants = targets.ToImmutableHashSet();
            if (grants.Count == 0 || grants.Count != targets.Length)
                throw new ArgumentException("Declare distinct output targets.");
            foreach (var target in grants)
            {
                if (!view.Tables.TryGetValue(target.Table, out var table) || !table.Columns.ContainsKey(target.Column) ||
                    view.IsDerived(target.Table, target.Column))
                    throw new ArgumentException("Unknown table or column.");
                if (target.Record is { } id && (view.TableOf(id) != target.Table || view.KeyOf(id) == null))
                    throw new ArgumentException("Invalid output record.");
            }
            if (!_grants.TryAdd(scope, grants)) throw new InvalidOperationException("Scope already defined.");
            Persist();
        }
    }

    internal bool HasScope(BatchScope scope)
    {
        lock (_gate) { CheckOpen(); return _grants.ContainsKey(scope); }
    }

    public ImmutableHashSet<BatchTarget> GetScope(BatchScope scope)
    {
        lock (_gate) { CheckOpen(); return _grants[scope]; }
    }

    public BatchExecution GetAttempt(Guid executionId)
    {
        lock (_gate) { CheckOpen(); return _executions[executionId]; }
    }

    public ImmutableArray<BatchExecution> Attempts(BatchScope scope)
    {
        lock (_gate)
        {
            CheckOpen();
            return _executions.Values.Where(x => x.Batch.Scope == scope).OrderBy(x => x.Number).ToImmutableArray();
        }
    }

    public BatchExecution StageBatch(Batch batch, IEnumerable<BatchInput> inputs, string author = "embedded")
    {
        // Enumerate caller code outside the engine lock, then pin a base for the frozen request.
        var values = Canonical(inputs);
        lock (_gate) return Stage(batch, values, author, Current.Id, Guid.NewGuid());
    }

    private BatchExecution Stage(Batch batch, ImmutableArray<BatchInput> inputs, string author,
        GoldSnapshotId snapshot, Guid id)
    {
        CheckWriter();
        ArgumentException.ThrowIfNullOrWhiteSpace(author);
        ArgumentException.ThrowIfNullOrWhiteSpace(batch.PipelineVersion);
        var output = Digest(inputs);
        var digest = Digest(new
        {
            batch.Scope, batch.PipelineVersion, batch.Watermark,
            Snapshots = batch.InputSnapshots.OrderBy(x => x.Value),
            Revisions = batch.InputRevisions.OrderBy(x => x.Revision.Value).ThenBy(x => x.Amendment.Value),
            Dependencies = batch.Dependencies.Order(), Output = output
        });
        var number = checked(_numbers.GetValueOrDefault(batch.Scope) + 1);
        _numbers[batch.Scope] = number;
        var execution = new BatchExecution(id, number, batch, snapshot, author, DateTimeOffset.UtcNow,
            digest, output, inputs.Select(x => (x.Table, x.SourceKey)).Distinct().Count(), inputs.Length,
            AttemptStatus.Staged);
        _executions.Add(id, execution);
        if (_requests.TryGetValue(batch.IdempotencyKey, out var previous) && previous != digest)
            return Finish(execution, AttemptStatus.Failed, author, "Idempotency key conflicts with a different request.");
        if (!_grants.ContainsKey(batch.Scope))
            return Finish(execution, AttemptStatus.Failed, author, "No declared output scope.");
        _requests[batch.IdempotencyKey] = digest;
        if (_committed.TryGetValue(batch.IdempotencyKey, out var result))
            return Finish(execution, AttemptStatus.Replayed, author, null, result);
        _staged.Add(id, inputs);
        Persist();
        return execution;
    }

    private BatchExecution Finish(BatchExecution attempt, AttemptStatus status, string actor,
        string? diagnostic, PromotionResult? result = null)
    {
        var changes = attempt.Changes;
        if (status is AttemptStatus.Rejected or AttemptStatus.Failed or AttemptStatus.Abandoned or AttemptStatus.Replayed)
        {
            changes = changes.Select(r => r with { Status = Decision.Rejected, Actor = actor }).ToImmutableArray();
            // Original Z numbers are provisional until publication. Keep these under the
            // execution ID only. W numbers were reserved on validation and never repeat.
            foreach (var r in changes)
                if (!r.Amendment.IsOriginal) _audit.Add((r.Id, r.Amendment), r);
        }
        _staged.Remove(attempt.Id);
        _prepared.Remove(attempt.Id);
        _executions[attempt.Id] = attempt with
        {
            Changes = changes, Status = status, DecisionActor = actor,
            DecidedAt = DateTimeOffset.UtcNow, Diagnostic = diagnostic, Result = result
        };
        Persist();
        return _executions[attempt.Id];
    }

    public BatchExecution ValidateAttempt(Guid executionId)
    {
        lock (_gate)
        {
            CheckWriter();
            var attempt = _executions[executionId];
            if (attempt.Status is not (AttemptStatus.Staged or AttemptStatus.Validated)) return attempt;
            if (_committed.TryGetValue(attempt.Batch.IdempotencyKey, out var result))
                return Finish(attempt, AttemptStatus.Replayed, "engine", null, result);
            if (Current.Id != attempt.Base)
                return Finish(attempt, AttemptStatus.Failed, "engine", "Stale base snapshot. Restage the request.");
            if (attempt.Status == AttemptStatus.Validated) return attempt;
            try
            {
                var (validated, prepared) = Reconcile(attempt, _staged[executionId], Current);
                _prepared.Add(executionId, prepared);
                _staged.Remove(executionId);
                _executions[executionId] = validated;
                Persist();
                return validated;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or OverflowException)
            {
                // Dictionary exceptions can include private key values.
                string diagnostic = ex switch
                {
                    OverflowException => "Numeric overflow during batch validation.",
                    ArgumentException => "Invalid input type, ordinal or duplicate row key.",
                    _ => ex.Message
                };
                return Finish(attempt, AttemptStatus.Failed, "engine", diagnostic);
            }
        }
    }

    public BatchExecution RejectAttempt(Guid executionId, string actor, string reason) =>
        StopAttempt(executionId, actor, reason, AttemptStatus.Rejected);

    public BatchExecution AbandonAttempt(Guid executionId, string actor, string reason) =>
        StopAttempt(executionId, actor, reason, AttemptStatus.Abandoned);

    private BatchExecution StopAttempt(Guid id, string actor, string reason, AttemptStatus status)
    {
        lock (_gate)
        {
            CheckWriter();
            ArgumentException.ThrowIfNullOrWhiteSpace(actor);
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);
            var execution = _executions[id];
            if (execution.Status is not (AttemptStatus.Staged or AttemptStatus.Validated))
                throw new InvalidOperationException("Attempt already decided.");
            return Finish(execution, status, actor, reason);
        }
    }

    public PromotionResult PromoteAttempt(Guid attemptId, string actor = "embedded")
    {
        lock (_gate)
        {
            CheckWriter();
            ArgumentException.ThrowIfNullOrWhiteSpace(actor);
            if (_attempts.TryGetValue(attemptId, out var legacy))
                return PromoteBuilder(legacy.Attempt, legacy.Base, actor);
            if (!_executions.ContainsKey(attemptId))
                return new(GoldSnapshotId.Invalid, false, "Unknown attempt.");
            return PromoteFrozen(attemptId, actor);
        }
    }

    private PromotionResult PromoteFrozen(Guid id, string actor)
    {
        var execution = ValidateAttempt(id);
        if (execution.Result is { } prior) return prior;
        if (execution.Status != AttemptStatus.Validated)
            return new(GoldSnapshotId.Invalid, false, execution.Diagnostic ?? "Attempt not validated.");

        var prepared = _prepared[id];
        var batches = WithPublication(Current, execution.Batch.Scope, prepared.Publication);
        var changes = Install(prepared.View ?? Prepare(Current, execution.Changes), execution.Changes, actor, batches);
        var result = new PromotionResult(Current.Id, true, null) { ExecutionId = id, Commit = Current.Commit };
        _committed.Add(execution.Batch.IdempotencyKey, result);
        Finish(execution with { Changes = changes }, AttemptStatus.Promoted, actor, null, result);
        return result;
    }
}
