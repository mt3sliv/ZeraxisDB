using Zeraxis.Core;
using Zeraxis.Engine;

namespace Zeraxis.Sql;

internal sealed partial class Plan
{
    private static Table TableAt(GoldSnapshot view, SqlToken name)
    {
        var matches = view.Tables.Values.Where(t => Names.Equals(name.Value, t.Name)).ToArray();
        Require(matches.Length == 1, name, matches.Length == 0 ? $"Unknown table {name.Value}" : "Ambiguous table");
        return matches[0];
    }

    private static Column FindColumn(Table table, string name, SqlToken token)
    {
        var matches = table.Columns.Values.Where(c => Names.Equals(name, c.Name)).ToArray();
        Require(matches.Length == 1, token, matches.Length == 0 ? $"Unknown column {name}" : $"Ambiguous column {name}");
        return matches[0];
    }

    private static string KeyName(Table table) => table.Rules?.KeyName ?? "SYSTEM_KEY";
    private static Type KeyType(Table table) => table.Rules?.KeyKind == ValueKind.Int64 ? Number : Text;
    private static object? KeyValue(Table table, string? key) =>
        key != null && KeyType(table) == Number ? long.Parse(key, Invariant) : key;
    private static Type ColumnType(Table table, Column column) =>
        column.Resolver == Resolution.Avg ? Fixed : InputType(table, column);
    private static Type InputType(Table table, Column column) =>
        column.Kind == ValueKind.Text ? Text : table.Rules?.Columns[column.Name].Precision > 0 ? Fixed : Number;
    private static object? Project(Table table, Column column, object? value) =>
        value is long n && table.Rules?.Columns[column.Name] is { Precision: > 0 } rule
            ? n / rule.Factor : value;

    private GoldSnapshot Snapshot(Expr? expr)
    {
        var committed = db.TransactionBase ?? pin;
        if (expr == null) return committed;
        long id = Constant<long>(expr);
        Require(id >= 0 && id <= committed.Id.Value, expr.Token, "Snapshot outside pinned range");
        return db.GetSnapshot(new(id));
    }

    private RevisionId RevisionAt(GoldSnapshot view, Expr expr, RevisionId? maximum = null)
    {
        var id = new RevisionId(Constant<long>(expr));
        Require(view.Heads.ContainsKey(id.Value) && (maximum == null || id.Value <= maximum.Value.Value),
            expr.Token, "Unknown revision in this view");
        return id;
    }

    private IEnumerable<Revision> AcceptedChain(Revision revision)
    {
        while (true)
        {
            yield return revision;
            if (revision.Parent is not { } parent) yield break;
            revision = db.Inspect(revision.Id, parent);
        }
    }

    private Bound HistoricalCall(Expr expr, Field[] fields, string name)
    {
        bool valueAt = name == "VALUE_AT";
        Require((valueAt ? expr.Args.Length == 2 : expr.Args.Length is 3 or 4) && expr.Args[0].Op == "COLUMN",
            expr.Token, "Expected column, REVISION and, for contribution lookup, AMENDMENT and optional ORDINAL");
        var field = fields[Lookup(fields, expr.Args[0])];
        var origin = field.Origin ?? throw new SqlException("Expected a stored column", expr.Token);
        int identity = Array.FindIndex(fields, f => f.Alias == field.Alias && f.Hidden && f.Name == "SYSTEM_GTRI");
        var temporal = origin.View == pin ? db.TransactionBase ?? pin : origin.View;
        var z = RevisionAt(temporal, expr.Args[1], origin.Cutoff);
        int? ordinal = expr.Args.Length == 4 ? Limit(expr.Args[3]) : null;
        Revision? source = null;
        if (!valueAt)
        {
            int amendment = Limit(expr.Args[2]);
            source = AcceptedChain(temporal.Accepted(z)).SingleOrDefault(r => r.Amendment.Value == amendment)
                ?? throw new SqlException("Amendment is not approved in this view", expr.Token);
        }
        return new(valueAt ? field.Type : InputType(origin.Table, origin.Column), ctx =>
        {
            if (ctx.Row[identity] is not ulong raw) return null;
            var id = new Gtri(raw);
            if (source == null) return Project(origin.Table, origin.Column, temporal.ReadAt(id, field.Name, z).Value);
            var inputs = source.Inputs.Where(x => x.Record == id && db.GetSnapshot(source.Base).Tables[origin.Table.Name].Columns[x.Column].Id == origin.Column.Id &&
                (!ordinal.HasValue || x.Ordinal == ordinal)).Take(2).ToArray();
            Require(inputs.Length < 2, expr.Token, "Ambiguous contribution. Specify ORDINAL or use HISTORY");
            return Project(origin.Table, origin.Column, InMemoryEngine.ConvertInput(inputs.FirstOrDefault()?.Value, origin.Column.Kind));
        }, [identity]);
    }

    private Scan BindSource(Source source)
    {
        if (source.Mode == "UNIT") return new([], [Array.Empty<object?>()]);
        if (source.Derived != null) return DataScan(source.Alias, Query(source.Derived));
        if (source.Mode == "TABLE" && _relations.TryGetValue(source.Table.Value, out var relation))
        {
            Require(!source.ExplicitGold && source.Revision == null && source.Snapshot == null, source.Table, "CTE already has a snapshot");
            return DataScan(source.Alias, relation);
        }
        if (source.Mode == "TABLE" && Views != null && Views.TryGetValue(source.Table.Value, out var body))
        {
            Require(_viewDepth < 16 && !source.ExplicitGold && source.Snapshot == null && source.Revision == null, source.Table,
                "Recursive view or unsupported temporal qualifier");
            var nested = new Plan(db, pin, parameters) { Views = Views, _viewDepth = _viewDepth + 1, _describe = _describe };
            return DataScan(source.Alias, nested.Query(body));
        }
        bool current = source.Mode == "TABLE" && source.Snapshot == null && !source.ExplicitGold &&
            source.Revision == null && !source.Table.Value.StartsWith("SYSTEM_", StringComparison.OrdinalIgnoreCase);
        var view = current ? pin : Snapshot(source.Snapshot);
        RevisionId? z = source.Revision == null ? null : RevisionAt(view, source.Revision);
        if (source.Mode == "TABLE" && SystemSource(source, view, z) is { } system) return system;
        if (source.Mode == "CHANGES") return NetChanges(source);
        var table = TableAt(view, source.Table);
        if (source.Mode == "HISTORY") return History(source, table, view, z);
        var columns = table.Columns.Values.OrderBy(c => c.Id.Value).ToArray();
        var fields = new List<Field>
        {
            new(source.Alias, "SYSTEM_GTRI", Unsigned, true),
            new(source.Alias, KeyName(table), KeyType(table))
        };
        fields.AddRange(columns.Select(c => new Field(source.Alias, c.Name, ColumnType(table, c),
            Origin: new(view, table, c, z))));

        IEnumerable<object?[]> Read()
        {
            foreach (var (id, row) in view.Rows)
            {
                if (row.Table != table.Name) continue;
                var key = z.HasValue ? view.KeyAt(id, z.Value) : view.KeyOf(id);
                if (key == null) continue;
                var result = new object?[fields.Count];
                result[0] = id.Value;
                result[1] = KeyValue(table, key);
                for (int i = 0; i < columns.Length; i++)
                {
                    var c = columns[i];
                    var cell = z.HasValue ? view.ReadAt(id, c.Name, z.Value) : view.Read(id, c.Name);
                    result[i + 2] = Project(table, c, cell.Value);
                }
                yield return result;
            }
        }
        return new(fields.ToArray(), Read());
    }

    private Scan History(Source source, Table table, GoldSnapshot view, RevisionId? cutoff)
    {
        var arg = source.Arguments[0];
        var column = FindColumn(table, Constant<string>(arg), arg.Token);
        string alias = source.Alias;
        Field[] fields =
        [
            new(alias, "SYSTEM_GTRI", Unsigned), new(alias, KeyName(table), KeyType(table)),
            new(alias, "SYSTEM_REVISION", Number), new(alias, "SYSTEM_AMENDMENT", Number),
            new(alias, "SYSTEM_CORRECTION", Number, true), new(alias, "SYSTEM_ORDINAL", Number),
            new(alias, "SYSTEM_OPERATION", Text), new(alias, column.Name, InputType(table, column)),
            new(alias, "SYSTEM_PRESENT", Boolean), new(alias, "SYSTEM_NULL", Boolean),
            new(alias, "SYSTEM_SNAPSHOT", Number), new(alias, "SYSTEM_COMMIT", Number),
            new(alias, "SYSTEM_ACTOR", Text), new(alias, "SYSTEM_EXECUTION", typeof(Guid)),
            new(alias, "SYSTEM_PARENT", Number)
        ];
        IEnumerable<object?[]> Read()
        {
            foreach (var (z, head) in view.Heads)
            {
                if (z > cutoff?.Value) break;
                foreach (var revision in AcceptedChain(head))
                foreach (var input in revision.Inputs)
                {
                    if (view.TableOf(input.Record) != table.Name ||
                        db.GetSnapshot(revision.Base).Tables[table.Name].Columns[input.Column].Id != column.Id) continue;
                    long w = revision.Amendment.Value;
                    bool present = input.Operation != ContributionOperation.Retract;
                    var approval = revision.Published!.Value;
                    yield return [input.Record.Value, KeyValue(table, view.KeyAt(input.Record, revision.Id)),
                        z, w, w, (long)input.Ordinal, input.Operation.ToString().ToUpperInvariant(),
                        Project(table, column, InMemoryEngine.ConvertInput(input.Value, column.Kind)), present, present && input.Value == null, approval.Value,
                        db.GetSnapshot(approval).Commit.Value, revision.Actor, revision.ExecutionId, (long?)revision.Parent?.Value];
                }
            }
        }
        return new(fields, Read());
    }

    private Scan NetChanges(Source source)
    {
        var before = Snapshot(source.Arguments[0]);
        var after = Snapshot(source.Arguments[1]);
        Require(before.Id.Value <= after.Id.Value, source.Table, "Snapshot range is reversed");
        var table = TableAt(after, source.Table);
        var alias = source.Alias;
        var columns = table.Columns.Values.OrderBy(c => c.Id.Value).ToArray();
        Field[] fields = [new(alias, "SYSTEM_GTRI", Unsigned), new(alias, "SYSTEM_OPERATION", Text),
            new(alias, "SYSTEM_OLD_KEY", KeyType(table)), new(alias, KeyName(table), KeyType(table)),
            .. columns.Select(c => new Field(alias, c.Name, ColumnType(table, c)))];
        IEnumerable<object?[]> Read()
        {
            foreach (var (id, row) in after.Rows)
            {
                if (row.Table != table.Name) continue;
                var old = before.KeyOf(id);
                var now = after.KeyOf(id);
                if (old == now && (now == null || columns.All(c => (before.Tables[table.Name].Columns.Values
                    .SingleOrDefault(oldColumn => oldColumn.Id == c.Id) is { } previous
                    ? before.Read(id, previous.Name) : new GoldValue(CellStatus.Absent)) == after.Read(id, c.Name)))) continue;
                yield return [id.Value, old == null ? "INSERT" : now == null ? "DELETE" : "UPDATE",
                    KeyValue(table, old), KeyValue(table, now),
                    .. columns.Select(c => Project(table, c, after.Read(id, c.Name).Value))];
            }
        }
        return new(fields, Read());
    }
}
