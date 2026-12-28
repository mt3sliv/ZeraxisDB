using System.Collections.Immutable;
using System.Data;
using Zeraxis.Core;
using Zeraxis.Engine;

namespace Zeraxis.Sql;

internal sealed class BatchBuffer(Batch batch, GoldSnapshot basis)
{
    internal bool Aborted { get; set; }
    internal Batch Batch { get; } = batch;
    internal GoldSnapshot Basis { get; } = basis;
    internal List<BatchInput> Inputs { get; } = [];
}

internal sealed partial class Plan
{
    internal DataTable Receipt(string status, long affected = 0, Gtri? id = null, Guid? execution = null,
        GoldSnapshotId? snapshot = null)
    {
        var result = new DataTable { Locale = Invariant };
        result.Columns.Add("STATUS", Text);
        result.Columns.Add("ROWS_AFFECTED", Number);
        result.Columns.Add("SYSTEM_SNAPSHOT", Number);
        result.Columns.Add("SYSTEM_GTRI", Unsigned);
        result.Columns.Add("SYSTEM_EXECUTION", typeof(Guid));
        result.Rows.Add(status, affected, (snapshot ?? db.Current.Id).Value, id?.Value, execution);
        return result;
    }

    internal DataTable CreateTable(Create command)
    {
        Require(!command.Table.Value.StartsWith("SYSTEM_", StringComparison.OrdinalIgnoreCase),
            command.Table, "Reserved table name");
        if (pin.Tables.Keys.Any(k => Names.Equals(k, command.Table.Value)))
        {
            Require(command.IfMissing, command.Table, "Table already exists");
            return Receipt("EXISTS", snapshot: pin.Id);
        }
        var keys = command.Columns.Where(c => c.Primary).ToArray();
        Require(keys.Length == 1 && command.Columns.Length >= 2, command.Table,
            "Declare one PRIMARY KEY and at least one value column");
        var names = new HashSet<string>(Names);
        var rules = ImmutableDictionary.CreateBuilder<string, ColumnRule>();
        var columns = new List<(string, ValueKind, Resolution)>();
        foreach (var c in command.Columns)
        {
            Require(!c.Name.Value.StartsWith("SYSTEM_", StringComparison.OrdinalIgnoreCase) && names.Add(c.Name.Value),
                c.Name, "Duplicate or reserved column name");
            Require(c.Type is "BIGINT" or "TEXT" or "VARCHAR" or "DECIMAL", c.Name, "Unsupported type");
            Require(c.Resolver is "LATEST" or "SUM" or "AVG" or "COUNT" or "MIN" or "MAX" or "FIRST",
                c.Name, "Unknown built-in resolver");
            if (c.Type == "VARCHAR") Require(c.Width is > 0 and <= 2_000_000, c.Name, "Invalid VARCHAR length");
            if (c.Type == "DECIMAL")
                Require(c.Width is >= 1 and <= 18 && c.Scale <= c.Width, c.Name, "Expected DECIMAL(p,s), 1 <= p <= 18, 0 <= s <= p");
            if (c.Primary)
            {
                Require(c.Default == null, c.Name, "Primary keys require explicit values");
                Require(c.Type != "DECIMAL" && c.Resolver == "LATEST", c.Name, "Use BIGINT or text as the primary key");
                continue;
            }
            var kind = c.Type is "BIGINT" or "DECIMAL" ? ValueKind.Int64 : ValueKind.Text;
            Require(kind == ValueKind.Int64 || c.Resolver is "LATEST" or "FIRST", c.Name, "Numeric input required");
            Require(c.Type != "DECIMAL" || c.Resolver is not ("COUNT" or "AVG"), c.Name, "Use BIGINT inputs");
            columns.Add((c.Name.Value, kind, Enum.Parse<Resolution>(c.Resolver, true)));
            var rule = new ColumnRule(c.Required, c.Type == "VARCHAR" ? c.Width : 0,
                c.Type == "DECIMAL" ? c.Width : 0, c.Scale) { Unique = c.Unique };
            if (c.Default != null)
            {
                var value = Bind(c.Default, [], false).Eval(new([]));
                if (rule.Precision > 0 && value is decimal or long)
                {
                    var scaled = Convert.ToDecimal(value, Invariant) * rule.Factor;
                    Require(scaled == decimal.Truncate(scaled), c.Name, "Default requires rounding");
                    value = checked((long)scaled);
                }
                rule = rule with { HasDefault = true, Default = value };
            }
            rules.Add(c.Name.Value, rule);
        }
        var primary = keys[0];
        var metadata = new TableRules(primary.Name.Value, primary.Type == "BIGINT" ? ValueKind.Int64 : ValueKind.Text,
            primary.Width, rules.ToImmutable());
        return db.OnBase(pin, () =>
        {
            var graph = Rules(command.Rules, command.Table, command.Columns);
            db.DefineTable(command.Table.Value, metadata, columns.ToArray(), graph.Keys, graph.Foreign, graph.Formulas);
            return Receipt("CREATED");
        });
    }

    private static object? Encode(Table table, Column? column, object? value, SqlToken token)
    {
        if (column == null)
        {
            Require(value != null && value.GetType() == KeyType(table), token, "Primary key missing or incorrectly typed");
            return Convert.ToString(value, Invariant)!;
        }
        if (value == null) return null;
        if (table.Rules?.Columns[column.Name] is { Precision: > 0 } rule)
        {
            decimal scaled = Convert.ToDecimal(value, Invariant) * rule.Factor;
            Require(scaled == decimal.Truncate(scaled), token, "Decimal scale would require rounding");
            value = checked((long)scaled);
        }
        return value;
    }

    private (Column? Column, Bound Value, SqlToken Token)[] Assignments(Write command, Table table, Field[] fields)
    {
        Require(command.Columns.Length == command.Values.Length, command.Start, "Column and value counts differ");
        var names = new HashSet<string>(Names);
        return command.Columns.Select((token, i) =>
        {
            Require(names.Add(token.Value), token, "Duplicate assignment");
            bool key = Names.Equals(token.Value, KeyName(table));
            Column? column = key ? null : FindColumn(table, token.Value, token);
            Require(column == null || !pin.IsDerived(table.Name, column.Name), token, "Derived column is read-only");
            Require(command.Kind != "UPDATE" || column?.Resolver is null or Resolution.Latest, token,
                "UPDATE requires LATEST. Use CONTRIBUTE");
            var bound = Bind(command.Values[i], fields, false);
            var type = column == null ? KeyType(table) : InputType(table, column);
            Require(bound.Type == type || bound.Type == Unknown || type == Fixed && bound.Type == Number,
                token, $"Incorrect type for {token.Value}");
            return (column, bound, token);
        }).ToArray();
    }

    internal DataTable Mutate(Write command, BatchBuffer? buffer, string actor)
    {
        var table = TableAt(pin, command.Table);
        if (command.Kind is "INSERT" or "CONTRIBUTE" && command.Columns.Length == 0)
        {
            string[] names = [KeyName(table), .. table.Columns.Values.Where(c => !pin.IsDerived(table.Name, c.Name)).OrderBy(c => c.Id.Value).Select(c => c.Name)];
            command = command with { Columns = names.Select(n => command.Table with { Value = n }).ToArray() };
        }
        if (command.Rows != null || command.Tuples?.Length > 1) return InsertRows(command, table, actor);
        if (command.Kind is "INSERT" or "CONTRIBUTE")
        {
            var values = Assignments(command, table, []);
            string? key = null;
            var payload = new List<(string Column, object? Value)>();
            foreach (var (column, value, token) in values)
            {
                var encoded = Encode(table, column, value.Eval(new([])), token);
                if (column == null) key = (string)encoded!;
                else payload.Add((column.Name, encoded));
            }
            if (key == null) throw new SqlException($"Supply primary key {KeyName(table)}", command.Table);
            if (command.Kind == "INSERT")
                return db.OnBase(pin, () => Receipt("INSERTED", 1, db.InsertAs(actor, table.Name, key, payload.ToArray())));

            Require(payload.Count > 0, command.Table, "CONTRIBUTE requires at least one input");
            var id = pin.Find(table.Name, key);
            if (buffer != null)
            {
                Require(buffer.Basis == pin, command.Start, "Stale batch. Roll back and restart");
                if (command.SourceKey == null)
                    throw new SqlException("Batch contribution requires SOURCE KEY for stable matching", command.Start);
                string source = Constant<string>(command.SourceKey);
                Require(!string.IsNullOrWhiteSpace(source), command.SourceKey.Token, "Empty source identity");
                var prior = pin.Batches.GetValueOrDefault(buffer.Batch.Scope)?.Outputs;
                var binding = prior?.FirstOrDefault(pair => pair.Key.Table == table.Name && pair.Key.SourceKey == source).Value;
                if (binding?.InitialKey != null)
                {
                    Require(binding.InitialKey == key, command.Table, "Source initial key changed");
                    id = null;
                }
                var grants = db.GetScope(buffer.Batch.Scope);
                var items = payload.Select(item =>
                {
                    Require(grants.Contains(new(table.Name, item.Column, id)), command.Table, "Target outside the declared scope");
                    return new BatchInput(table.Name, source, item.Column, item.Value, id, id == null ? key : null);
                }).ToArray();
                buffer.Inputs.AddRange(items);
                return Receipt("BUFFERED", items.Length);
            }

            Require(command.SourceKey == null, command.Start, "SOURCE KEY requires BEGIN BATCH");
            if (id == null) throw new SqlException("Unknown contribution target", command.Table);
            var inputs = payload.Select(item =>
            {
                Require(table.Columns[item.Column].Resolver != Resolution.Latest, command.Table,
                    "Use UPDATE for LATEST");
                return new Input(id.Value, item.Column, ContributionOperation.Contribute, item.Value);
            }).ToArray();
            return db.OnBase(pin, () =>
            {
                db.WriteRows([.. inputs], [], actor);
                return Receipt("CONTRIBUTED", 1, id);
            });
        }

        var scan = BindSource(new(command.Table, table.Name, "TABLE", [], null, null));
        var assignments = Assignments(command, table, scan.Fields);
        var filter = command.Predicate == null ? null : Predicate(Bind(command.Predicate, scan.Fields, false), command.Predicate.Token);
        var changes = ImmutableArray.CreateBuilder<RowChange>();
        var updates = ImmutableArray.CreateBuilder<Input>();
        long affected = 0;
        foreach (var row in scan.Rows)
        {
            if (filter != null && filter.Eval(new(row)) is not true) continue;
            var id = new Gtri((ulong)row[0]!);
            affected++;
            if (command.Kind == "DELETE")
                changes.Add(new(id, table.Name, pin.KeyOf(id)!, RowAction.Delete));
            foreach (var (column, value, token) in assignments)
            {
                var encoded = Encode(table, column, value.Eval(new(row)), token);
                if (column == null) changes.Add(new(id, table.Name, (string)encoded!, RowAction.ChangeKey));
                else updates.Add(Input.Assign(id, column.Name, encoded));
            }
        }
        return db.OnBase(pin, () =>
        {
            db.WriteRows(updates.ToImmutable(), changes.ToImmutable(), actor);
            return Receipt(command.Kind == "DELETE" ? "DELETED" : "UPDATED", affected);
        });
    }

    private Guid ExecutionId(Expr expr)
    {
        var value = Bind(expr, [], false).Eval(new([]));
        if (value is Guid id) return id;
        if (value is string text && Guid.TryParse(text, out var parsed)) return parsed;
        throw new SqlException("Expected a GUID execution or idempotency key", expr.Token);
    }

    internal DataTable Command(Control control, ref BatchBuffer? buffer, string actor)
    {
        var args = control.Args;
        switch (control.Kind)
        {
            case "BEGIN":
                Require(buffer == null, control.Start, "A batch is already open");
                var batch = new Batch(Constant<string>(args[0]), Constant<string>(args[1]),
                    args.Length == 3 ? ExecutionId(args[2]) : null);
                Require(db.HasScope(batch.Scope), control.Start, "Define the batch scope through DefineScope before BEGIN");
                buffer = new(batch, pin);
                return Receipt("OPEN");
            case "ROLLBACK":
                Require(buffer != null, control.Start, "No open batch");
                buffer = null;
                return Receipt("ROLLED_BACK");
            case "COMMIT":
                var open = buffer ?? throw new SqlException("No open batch", control.Start);
                var staged = db.OnBase(open.Basis, () => db.StageBatch(open.Batch, open.Inputs, actor));
                buffer = null;
                Require(staged.Status != AttemptStatus.Failed, control.Start, staged.Diagnostic ?? "Staging failed");
                return Receipt(staged.Status.ToString().ToUpperInvariant(), execution: staged.Result?.ExecutionId ?? staged.Id,
                    snapshot: staged.Result?.NewSnapshotId ?? staged.Base);
        }
        var id = ExecutionId(args[0]);
        if (control.Kind == "PROMOTE")
        {
            var result = db.PromoteAttempt(id, actor);
            Require(result.Success, control.Start, result.Message ?? "Promotion failed");
            return Receipt("PROMOTED", execution: result.ExecutionId, snapshot: result.NewSnapshotId);
        }
        var run = control.Kind == "REJECT" ? db.RejectAttempt(id, actor, Constant<string>(args[1])) : db.ValidateAttempt(id);
        Require(run.Status == (control.Kind == "REJECT" ? AttemptStatus.Rejected : AttemptStatus.Validated), control.Start,
            run.Diagnostic ?? "Invalid attempt status");
        return Receipt(run.Status.ToString().ToUpperInvariant(), execution: id);
    }
}
