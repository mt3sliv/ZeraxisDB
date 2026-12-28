using System.Data;
using Zeraxis.Engine;

namespace Zeraxis.Sql;

internal sealed partial class Plan
{
    internal DataTable AlterTable(Alter command)
    {
        var table = TableAt(pin, command.Table);
        if (command.Action == "ADD")
        {
            var kind = command.Argument.Value.ToUpperInvariant() switch
            {
                "TEXT" => ValueKind.Text, "BIGINT" or "INT" or "INTEGER" => ValueKind.Int64,
                _ => throw new SqlException("Expected BIGINT or TEXT", command.Argument)
            };
            return db.OnBase(pin, () =>
            {
                db.AddColumn(table.Name, new(command.Column.Value, kind, command.Version!));
                return Receipt("ALTERED");
            });
        }
        var column = FindColumn(table, command.Column.Value, command.Column);
        var definition = new ColumnDefinition(column.Name, column.Kind, column.ResolverId, column.Version);
        var argument = command.Argument.Value;
        definition = command.Action switch
        {
            "RENAME" => definition with { Name = argument },
            "TYPE" => definition with { Kind = argument.ToUpperInvariant() switch
            {
                "TEXT" => ValueKind.Text, "BIGINT" => ValueKind.Int64,
                _ => throw new SqlException("Expected BIGINT or TEXT", command.Argument)
            }},
            _ => definition with { ResolverId = argument, Version = command.Version ?? "1.0" }
        };
        return db.OnBase(pin, () =>
        {
            db.AlterColumn(table.Name, column.Name, definition);
            return Receipt("ALTERED");
        });
    }

    private DataTable InsertRows(Write command, Table table, string actor)
    {
        using var branch = db.BeginWrites(pin);
        long count = 0;
        if (command.Rows != null)
        {
            var rows = Query(command.Rows);
            Require(rows.Columns.Count == command.Columns.Length, command.Start, "Column count mismatch");
            var targets = command.Columns.Select(t => Names.Equals(t.Value, KeyName(table))
                ? null : FindColumn(table, t.Value, t)).ToArray();
            Require(targets.All(c => c == null || !pin.IsDerived(table.Name, c.Name)),
                command.Start, "Derived columns are read-only");
            Require(targets.Count(c => c == null) == 1 && targets.Distinct().Count() == targets.Length,
                command.Table, "Expected primary key and distinct columns");
            for (int i = 0; i < targets.Length; i++)
            {
                var type = targets[i] is { } column ? InputType(table, column) : KeyType(table);
                var source = rows.Columns[i].DataType;
                Require(type == source || source == Unknown || type == Fixed && source == Number,
                    command.Columns[i], "Incompatible source type");
            }
            foreach (var row in Values(rows))
            {
                var payload = new List<(string, object?)>();
                string? key = null;
                for (int i = 0; i < targets.Length; i++)
                {
                    var value = Encode(table, targets[i], row[i], command.Columns[i]);
                    if (targets[i] == null) key = (string)value!;
                    else payload.Add((targets[i]!.Name, value));
                }
                branch.InsertAs(actor, table.Name, key!, payload.ToArray());
                count++;
            }
        }
        else
        {
            foreach (var tuple in command.Tuples!)
            {
                new Plan(branch, branch.Current, parameters).Mutate(command with { Tuples = null, Values = tuple }, null, actor);
                count++;
            }
        }
        var committed = db.CommitWrites(pin, branch, actor);
        return Receipt("INSERTED", count, snapshot: committed);
    }
}
