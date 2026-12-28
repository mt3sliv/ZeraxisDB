using Zeraxis.Core;

namespace Zeraxis.Engine;

public partial class InMemoryEngine
{
    private readonly Dictionary<Guid, (Attempt Attempt, GoldSnapshotId Base)> _attempts = new();

    // Compatibility entry point. The initial Name assignment is itself a logical revision.
    public TableRecord GetOrCreateRecord(Gtri gtri, string initialName = "Unnamed")
    {
        lock (_gate)
        {
            CheckWriter();
            if (!Current.Rows.ContainsKey(gtri))
            {
                if (!_reservations.Remove(gtri)) throw new ArgumentException("Allocate the GTRI first.");
                const string table = "Default";
                if (!Current.Tables.ContainsKey(table))
                    CreateTable(table, ("Name", ValueKind.Text, Resolution.Latest),
                        ("Balance", ValueKind.Int64, Resolution.Sum));
                CommitOriginal([Input.Assign(gtri, "Name", initialName)], new(gtri, table, gtri.ToString(), RowAction.Insert));
            }
            if (Current.KeyOf(gtri) == null) throw new InvalidOperationException("Deleted row.");
            return new(this, gtri);
        }
    }

    public long? GetGoldBalance(Gtri gtri, GoldSnapshotId? snapshotId = null) =>
        (long?)(snapshotId is { } id ? GetSnapshot(id) : Current).Read(gtri, "Balance").Value;

    public string? GetGoldName(Gtri gtri, GoldSnapshotId? snapshotId = null) =>
        (string?)(snapshotId is { } id ? GetSnapshot(id) : Current).Read(gtri, "Name").Value;

    private Input Original(Gtri id, string column, Contribution<object> input)
    {
        if (input.Revision.Value != Current.NextZ || !input.Amendment.IsOriginal || !input.IsPresent)
            throw new ArgumentException("Expected next original revision. Use StageAmendment for corrections.");
        var definition = Current.Tables[Current.Rows[id].Table].Columns[column];
        var operation = definition.Resolver != Resolution.Latest ? ContributionOperation.Contribute : ContributionOperation.Assign;
        return new(id, column, operation, input.IsNull ? null : input.Payload ??
            throw new ArgumentException("Missing payload."), input.Ordinal);
    }

    public void ApplyContribution(Gtri gtri, string column, Contribution<object> contrib)
    {
        lock (_gate) Append(Original(gtri, column, contrib));
    }

    // Compatibility builder. Its first submission fixes the permitted Balance records.
    public Attempt StageBatch(Batch batch)
    {
        lock (_gate)
        {
            CheckWriter();
            var attempt = new Attempt(batch);
            _attempts.Add(attempt.Id, (attempt, Current.Id));
            return attempt;
        }
    }

    private PromotionResult PromoteBuilder(Attempt attempt, GoldSnapshotId snapshot, string actor)
    {
        if (attempt.Status != "Staged")
            return PromoteFrozen(attempt.Id, actor);
        var view = GetSnapshot(snapshot);
        var inputs = new List<BatchInput>();
        foreach (var (id, values) in attempt.StagedContributions)
        {
            if (view.TableOf(id) is not { } table || view.KeyOf(id) == null ||
                !view.Tables[table].Columns.ContainsKey("Balance"))
                return new(GoldSnapshotId.Invalid, false, "Unknown Balance target.");
            foreach (var c in values)
            {
                if (!c.IsPresent || !c.Amendment.IsOriginal || c.Ordinal < 0 ||
                    (!c.IsNull && c.Payload is not long))
                    return new(GoldSnapshotId.Invalid, false, "Expected original Int64 or NULL.");
                inputs.Add(new(table, id.ToString(), "Balance", c.IsNull ? null : c.Payload,
                    id, ContributionKey: c.Ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
        }
        if (inputs.Count == 0)
            return new(GoldSnapshotId.Invalid, false, "Use explicit scoped replacement for an empty set.");
        if (!_grants.ContainsKey(attempt.Batch.Scope))
        {
            if (snapshot != Current.Id)
                return new(GoldSnapshotId.Invalid, false, "Stale base snapshot.");
            DefineScope(attempt.Batch.Scope, inputs.Select(x => new BatchTarget(x.Table, x.Column, x.Record))
                .Distinct().ToArray());
        }
        Stage(attempt.Batch, Canonical(inputs), "embedded", snapshot, attempt.Id);
        var result = PromoteFrozen(attempt.Id, actor);
        attempt.Status = _executions[attempt.Id].Status.ToString();
        return result;
    }
}

public sealed class TableRecord
{
    private readonly InMemoryEngine _engine;
    internal TableRecord(InMemoryEngine engine, Gtri id) => (_engine, Gtri) = (engine, id);
    public Gtri Gtri { get; }
    public long? GetBalance() => _engine.GetGoldBalance(Gtri);
    public string? GetName() => _engine.GetGoldName(Gtri);
    public void Apply(string column, Contribution<object> input) => _engine.ApplyContribution(Gtri, column, input);
    public IEnumerable<Contribution<object>> GetEffectiveHistory(string column) =>
        _engine.Current.EffectiveHistory(Gtri, column);
}
