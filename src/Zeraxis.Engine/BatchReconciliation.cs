using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Zeraxis.Core;

namespace Zeraxis.Engine;

public partial class InMemoryEngine
{
    private sealed record PreparedBatch(GoldSnapshot? View, BatchPublication Publication);

    // Only immutable, explicitly supported scalar values reach this serializer.
    private static string Digest<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static ImmutableArray<BatchInput> Canonical(IEnumerable<BatchInput> inputs)
    {
        var copy = inputs.ToArray();
        foreach (var input in copy)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentException.ThrowIfNullOrWhiteSpace(input.Table);
            ArgumentException.ThrowIfNullOrWhiteSpace(input.Column);
            ArgumentException.ThrowIfNullOrWhiteSpace(input.SourceKey);
            ArgumentException.ThrowIfNullOrWhiteSpace(input.ContributionKey);
            if (input.Value is not (null or long or string))
                throw new ArgumentException("Batch values must be Int64, string or NULL.");
        }
        return copy.OrderBy(x => x.Table, StringComparer.Ordinal)
            .ThenBy(x => x.SourceKey, StringComparer.Ordinal)
            .ThenBy(x => x.Column, StringComparer.Ordinal)
            .ThenBy(x => x.ContributionKey, StringComparer.Ordinal).ToImmutableArray();
    }

    private (BatchExecution Execution, PreparedBatch Prepared) Reconcile(BatchExecution execution,
        ImmutableArray<BatchInput> inputs, GoldSnapshot view)
    {
        var scope = execution.Batch.Scope;
        if (!_grants.TryGetValue(scope, out var grants))
            throw new InvalidOperationException("No declared output scope.");
        CheckLineage(view, execution.Batch);
        var previous = view.Batches.GetValueOrDefault(scope);
        var prior = previous?.Outputs ?? ImmutableDictionary<OutputKey, OwnedInput>.Empty;
        var outputs = prior.ToBuilder();
        var bindings = prior.GroupBy(x => (x.Key.Table, x.Key.SourceKey))
            .ToDictionary(g => g.Key, g => (g.First().Value.Record, g.First().Value.InitialKey));
        var seen = new HashSet<OutputKey>();
        var edits = new SortedDictionary<long, List<Input>>();
        var additions = new List<(BatchInput Source, Input Input, string Fingerprint)>();
        var changes = ImmutableArray.CreateBuilder<Revision>();
        long nextZ = view.NextZ;
        int updated = 0, retracted = 0;

        Revision Original(ImmutableArray<Input> values, RowChange? lifecycle = null) =>
            new(new(nextZ++), Amendment.Original, null, values, view.Id, Decision.Pending,
                execution.Author, Lifecycle: lifecycle, ExecutionId: execution.Id);

        void Edit(OwnedInput old, Input input)
        {
            if (!edits.TryGetValue(old.Revision.Value, out var list))
                edits.Add(old.Revision.Value, list = []);
            list.Add(input with { Ordinal = old.Ordinal });
        }

        foreach (var item in inputs)
        {
            if (!seen.Add(item.Key)) throw new InvalidOperationException("Duplicate source contribution key.");
            if (!grants.Contains(new(item.Table, item.Column, item.Record)))
                throw new InvalidOperationException("Target outside declared output scope.");
            if (item.Record.HasValue == (item.NewKey != null))
                throw new InvalidOperationException("Specify one existing GTRI or one initial key.");
            var source = (item.Table, item.SourceKey);
            if (!bindings.TryGetValue(source, out var binding))
            {
                if (item.Record is { } existing)
                {
                    if (view.TableOf(existing) != item.Table || view.KeyOf(existing) == null)
                        throw new InvalidOperationException("Unknown or deleted target.");
                    binding = (existing, null);
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(item.NewKey) || view.Find(item.Table, item.NewKey) != null)
                        throw new InvalidOperationException("New row key is empty or already occupied.");
                    var created = NextGtri();
                    binding = (created, item.NewKey);
                    changes.Add(Original([], new(created, item.Table, item.NewKey, RowAction.Insert)));
                }
                bindings.Add(source, binding);
            }
            if (binding.InitialKey != item.NewKey || (item.Record.HasValue && item.Record != binding.Record))
                throw new InvalidOperationException("A stable source cannot be rebound.");
            if (view.TableOf(binding.Record) != null && view.KeyOf(binding.Record) == null)
                throw new InvalidOperationException("Source target was deleted. Use a new identity.");

            var column = view.Tables[item.Table].Columns[item.Column];
            var operation = column.Resolver != Resolution.Latest ? ContributionOperation.Contribute : ContributionOperation.Assign;
            var input = new Input(binding.Record, item.Column, operation, item.Value);
            var fingerprint = Digest(item);
            if (!prior.TryGetValue(item.Key, out var old))
                additions.Add((item, input, fingerprint));
            else if (!old.Present || old.Fingerprint != fingerprint)
            {
                Edit(old, input);
                outputs[item.Key] = old with { Present = true, Fingerprint = fingerprint };
                updated++;
            }
        }

        foreach (var (key, old) in prior)
        {
            if (!old.Present || seen.Contains(key)) continue;
            Edit(old, Input.Retract(old.Record, key.Column));
            outputs[key] = old with { Present = false };
            retracted++;
        }

        if (additions.Count > 0)
        {
            var group = ImmutableArray.CreateBuilder<Input>(additions.Count);
            foreach (var (item, input, fingerprint) in additions)
            {
                int ordinal = group.Count;
                group.Add(input with { Ordinal = ordinal });
                outputs[item.Key] = new(input.Record, new(nextZ), ordinal, fingerprint, true, item.NewKey);
            }
            changes.Add(Original(group.MoveToImmutable()));
        }

        foreach (var (z, values) in edits)
        {
            var id = new RevisionId(z);
            var parent = view.Accepted(id);
            if (parent.ExecutionId is not { } owner || _executions[owner].Batch.Scope != scope)
                throw new InvalidOperationException("Revision belongs to a different batch.");
            var w = new Amendment(checked(_lastW.GetValueOrDefault(id) + 1));
            changes.Add(new(id, w, parent.Amendment, values.OrderBy(x => x.Ordinal).ToImmutableArray(),
                view.Id, Decision.Pending, execution.Author, ExecutionId: execution.Id));
        }

        var resolved = execution with
        {
            Changes = changes.ToImmutable(), Status = AttemptStatus.Validated,
            Added = additions.Count, Retracted = retracted, Updated = updated
        };
        var prepared = Prepare(view, resolved.Changes);
        foreach (var change in resolved.Changes)
            if (!change.Amendment.IsOriginal) _lastW[change.Id] = change.Amendment.Value;
        var publication = new BatchPublication(execution.Id, prepared.Id, previous?.ExecutionId,
            outputs.ToImmutable(), execution.Batch.Dependencies);
        return (resolved with { ValidatedAt = DateTimeOffset.UtcNow }, new(prepared, publication));
    }

    private void CheckLineage(GoldSnapshot view, Batch batch)
    {
        if (batch.InputSnapshots.Any(id => id.Value < 0 || id.Value > view.Id.Value))
            throw new InvalidOperationException("Unknown input snapshot.");
        foreach (var source in batch.InputRevisions)
        {
            if (!view.Heads.TryGetValue(source.Revision.Value, out var head) || head.Amendment != source.Amendment)
                throw new InvalidOperationException("Missing or superseded revision input.");
            if (head.ExecutionId.HasValue)
                throw new InvalidOperationException("Reference a batch by its effective execution ID.");
        }
        if (batch.Dependencies.Distinct().Count() != batch.Dependencies.Length)
            throw new InvalidOperationException("Duplicate dependency.");
        var queue = new Stack<Guid>(batch.Dependencies);
        var visited = new HashSet<Guid>();
        while (queue.TryPop(out var id))
        {
            if (!visited.Add(id)) continue;
            if (!_executions.TryGetValue(id, out var dependency) ||
                !view.Batches.TryGetValue(dependency.Batch.Scope, out var active) ||
                active.Stale || active.ExecutionId != id)
                throw new InvalidOperationException("Unknown, stale or superseded dependency.");
            if (dependency.Batch.Scope == batch.Scope)
                throw new InvalidOperationException("Cyclic batch dependency.");
            foreach (var parent in active.Dependencies) queue.Push(parent);
        }
    }

    private static ImmutableDictionary<BatchScope, BatchPublication> WithPublication(
        GoldSnapshot view, BatchScope scope, BatchPublication publication)
    {
        var result = view.Batches.SetItem(scope, publication);
        if (publication.Supersedes is not { } old) return result;
        return Invalidate(result, [old]);
    }

    private ImmutableDictionary<BatchScope, BatchPublication> WithCorrection(GoldSnapshot view, Revision revision)
    {
        var result = view.Batches;
        var invalidated = new HashSet<Guid>();
        foreach (var (scope, output) in view.Batches)
        {
            if (output.Stale || !_executions[output.ExecutionId].Batch.InputRevisions
                .Any(input => input.Revision == revision.Id)) continue;
            invalidated.Add(output.ExecutionId);
            result = result.SetItem(scope, output with { Stale = true });
        }
        return invalidated.Count == 0 ? result : Invalidate(result, invalidated);
    }

    private static ImmutableDictionary<BatchScope, BatchPublication> Invalidate(
        ImmutableDictionary<BatchScope, BatchPublication> result, HashSet<Guid> invalidated)
    {
        bool changed;
        do
        {
            changed = false;
            foreach (var (key, output) in result)
            {
                if (output.Stale || !output.Dependencies.Any(invalidated.Contains)) continue;
                result = result.SetItem(key, output with { Stale = true });
                changed |= invalidated.Add(output.ExecutionId);
            }
        } while (changed);
        return result;
    }
}
