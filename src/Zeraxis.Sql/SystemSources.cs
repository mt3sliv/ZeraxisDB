using Zeraxis.Core;
using Zeraxis.Engine;

namespace Zeraxis.Sql;

internal sealed partial class Plan
{
    private Scan? SystemSource(Source source, GoldSnapshot view, RevisionId? cutoff)
    {
        string name = source.Table.Value.ToUpperInvariant();
        if (!name.StartsWith("SYSTEM_", StringComparison.Ordinal)) return null;
        Require(cutoff == null, source.Table, "System views accept AT SNAPSHOT only");
        Scan Describe(IEnumerable<object?[]> rows, params (string Name, Type Type)[] fields) =>
            new(fields.Select(f => new Field(source.Alias, f.Name, f.Type)).ToArray(), rows);
        IEnumerable<GoldSnapshot> Snapshots()
        {
            for (GoldSnapshot? s = view; s != null; s = s.Parent) yield return s;
        }
        IEnumerable<object?[]> Revisions()
        {
            foreach (var head in view.Heads.Values)
            foreach (var r in AcceptedChain(head))
            {
                if ((name == "SYSTEM_REVISIONS") != r.Amendment.IsOriginal) continue;
                yield return [r.Id.Value, (long)r.Amendment.Value, (long?)r.Parent?.Value, r.Actor,
                    r.Published!.Value.Value, r.ExecutionId, (long)r.Inputs.Length];
            }
        }
        IEnumerable<object?[]> Columns()
        {
            foreach (var table in view.Tables.Values)
            foreach (var c in table.Columns.Values)
                yield return [table.Name, c.Name, (long)c.Id.Value, c.ResolverId, c.Version];
        }
        IEnumerable<object?[]> Lifecycle()
        {
            foreach (var head in view.Heads.Values)
            {
                if (head.Lifecycle is not { } change) continue;
                var original = db.Inspect(head.Id, Amendment.Original);
                yield return [change.Table, change.Record.Value, change.Key, head.Id.Value,
                    change.Action.ToString().ToUpperInvariant(), original.Published!.Value.Value];
            }
        }
        IEnumerable<object?[]> Runs()
        {
            foreach (var snapshot in Snapshots())
            foreach (var (scope, output) in snapshot.Batches)
            {
                if (output.Snapshot != snapshot.Id) continue;
                var run = db.GetAttempt(output.ExecutionId);
                if (name == "SYSTEM_BATCHES")
                {
                    var active = view.Batches[scope];
                    yield return [scope.Name, scope.BusinessKey, run.Id, (long)run.Number, output.Snapshot.Value,
                        output.Supersedes, run.Batch.PipelineVersion, run.Batch.Watermark,
                        active.ExecutionId == run.Id, active.ExecutionId == run.Id && active.Stale];
                }
                else
                {
                    foreach (var dep in run.Batch.Dependencies) yield return [run.Id, dep, null, null, null];
                    foreach (var s in run.Batch.InputSnapshots) yield return [run.Id, null, s.Value, null, null];
                    foreach (var r in run.Batch.InputRevisions)
                        yield return [run.Id, null, null, r.Revision.Value, (long)r.Amendment.Value];
                }
            }
        }
        return name switch
        {
            "SYSTEM_RELATIONSHIPS" => Describe(view.ForeignKeys.SelectMany(f => f.Columns.Select((c, i) =>
                new object?[] { f.Name, f.Source, c, f.Target, f.References[i], (long)i,
                    f.Policy == RelationPolicy.BusinessTime ? "BUSINESS_TIME" : f.Policy.ToString().ToUpperInvariant() })),
                ("RELATION_NAME", Text), ("SOURCE_TABLE", Text), ("SOURCE_COLUMN", Text),
                ("TARGET_TABLE", Text), ("TARGET_COLUMN", Text), ("ORDINAL", Number), ("POLICY", Text)),
            "SYSTEM_LINKS" => Describe(view.Relationships.Select(l => new object?[]
                { l.Name, l.Source.Value, l.Target.Value, l.BoundAt.Value }),
                ("RELATION_NAME", Text), ("SOURCE_GTRI", Unsigned), ("TARGET_GTRI", Unsigned), ("BOUND_AT", Number)),
            "SYSTEM_DERIVATIONS" => Describe(view.Derivations.Select(d => new object?[]
                { d.Table, d.Column, d.Operation.ToString().ToUpperInvariant(), d.Relation, d.Input, d.Right, (long)d.Version }),
                ("TABLE_NAME", Text), ("COLUMN_NAME", Text), ("OPERATION", Text), ("RELATION_NAME", Text),
                ("INPUT_COLUMN", Text), ("RIGHT_COLUMN", Text), ("VERSION", Number)),
            "SYSTEM_DERIVED_VALUES" => Describe(view.Root.Values.Select(p => new object?[]
                { p.Key.Record.Value, p.Key.Column, (long)p.Value.Version, p.Value.InputSnapshot.Value,
                  view.IsStale(p.Key.Record, p.Key.Column) }),
                ("SYSTEM_GTRI", Unsigned), ("COLUMN_NAME", Text), ("VERSION", Number), ("INPUT_SNAPSHOT", Number),
                ("STALE", Boolean)),
            "SYSTEM_DEPENDENCIES" => Describe(view.Root.Values.Keys.SelectMany(k => view.Lineage(k.Record, k.Column)
                .Select(d => new object?[] { k.Record.Value, k.Column, d.Record.Value, d.Column, d.Snapshot.Value })),
                ("SYSTEM_GTRI", Unsigned), ("COLUMN_NAME", Text), ("INPUT_GTRI", Unsigned),
                ("INPUT_COLUMN", Text), ("INPUT_SNAPSHOT", Number)),
            "SYSTEM_SNAPSHOTS" or "SYSTEM_COMMITS" => Describe(
                Snapshots().Select(s => new object?[] { s.Id.Value, s.Commit.Value, s.Parent?.Id.Value }),
                ("SYSTEM_SNAPSHOT", Number), ("SYSTEM_COMMIT", Number), ("SYSTEM_PARENT", Number)),
            "SYSTEM_REVISIONS" or "SYSTEM_AMENDMENTS" => Describe(Revisions(), ("SYSTEM_REVISION", Number),
                ("SYSTEM_AMENDMENT", Number), ("SYSTEM_PARENT", Number), ("SYSTEM_ACTOR", Text),
                ("SYSTEM_SNAPSHOT", Number), ("SYSTEM_EXECUTION", typeof(Guid)), ("INPUT_COUNT", Number)),
            "SYSTEM_COLUMNS" => Describe(Columns(), ("TABLE_NAME", Text), ("COLUMN_NAME", Text),
                ("COLUMN_ID", Number), ("RESOLVER", Text), ("VERSION", Text)),
            "SYSTEM_LIFECYCLE" => Describe(Lifecycle(), ("TABLE_NAME", Text), ("SYSTEM_GTRI", Unsigned),
                ("SYSTEM_KEY", Text), ("SYSTEM_REVISION", Number), ("SYSTEM_OPERATION", Text), ("SYSTEM_SNAPSHOT", Number)),
            "SYSTEM_BATCHES" => Describe(Runs(), ("BATCH_NAME", Text), ("BUSINESS_KEY", Text),
                ("SYSTEM_EXECUTION", typeof(Guid)), ("ATTEMPT_NUMBER", Number), ("SYSTEM_SNAPSHOT", Number),
                ("SUPERSEDES", typeof(Guid)), ("PIPELINE_VERSION", Text), ("WATERMARK", Text), ("ACTIVE", Boolean), ("STALE", Boolean)),
            "SYSTEM_LINEAGE" => Describe(Runs(), ("SYSTEM_EXECUTION", typeof(Guid)), ("DEPENDENCY", typeof(Guid)),
                ("INPUT_SNAPSHOT", Number), ("SYSTEM_REVISION", Number), ("SYSTEM_AMENDMENT", Number)),
            _ => null
        };
    }
}
