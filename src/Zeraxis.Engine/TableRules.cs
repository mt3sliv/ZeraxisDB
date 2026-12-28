using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using Zeraxis.Core;

[assembly: InternalsVisibleTo("Zeraxis.Sql")]

namespace Zeraxis.Engine;

/// <summary>Decimal values are stored in signed Int64 units of 10^-Scale.</summary>
public sealed record ColumnRule(bool Required, int MaxLength, int Precision, int Scale)
{
    public bool Unique { get; init; }
    public bool HasDefault { get; init; }
    public object? Default { get; init; }

    public decimal Factor
    {
        get
        {
            decimal factor = 1;
            for (int i = 0; i < Scale; i++) factor *= 10;
            return factor;
        }
    }

    internal void Check(object? value)
    {
        if (value is string s && MaxLength > 0 && s.Length > MaxLength)
            throw new ArgumentException("Text exceeds declared length.");
        if (value is long n && Precision > 0 &&
            decimal.Abs(n).ToString(CultureInfo.InvariantCulture).Length > Precision)
            throw new OverflowException("Decimal precision exceeded.");
    }
}

public sealed record TableRules(string KeyName, ValueKind KeyKind, int KeyLength,
    ImmutableDictionary<string, ColumnRule> Columns)
{
    internal void CheckSchema(Table table)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(KeyName);
        if (!Enum.IsDefined(KeyKind) || KeyLength < 0 || KeyKind != ValueKind.Text && KeyLength != 0 ||
            Columns.Count != table.Columns.Count || table.Columns.ContainsKey(KeyName))
            throw new ArgumentException("Invalid key or column metadata.");
        foreach (var (name, rule) in Columns)
        {
            var column = table.Columns[name];
            if (rule.HasDefault)
            {
                if (rule.Default != null && (column.Kind == ValueKind.Text ? rule.Default is not string : rule.Default is not long))
                    throw new ArgumentException("Default has wrong type.");
                rule.Check(rule.Default);
            }
            if (rule.MaxLength < 0 || rule.Precision is < 0 or > 18 || rule.Scale < 0 || rule.Scale > rule.Precision ||
                (column.Kind == ValueKind.Text ? rule.Precision != 0 : rule.MaxLength != 0))
                throw new ArgumentException("Invalid column rule.");
        }
    }

    internal void CheckKey(string key)
    {
        if (KeyLength > 0 && key.Length > KeyLength) throw new ArgumentException("Key exceeds declared length.");
        if (KeyKind == ValueKind.Int64 && (!long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var n) || n.ToString(CultureInfo.InvariantCulture) != key))
            throw new ArgumentException("Expected canonical BIGINT primary key.");
    }

    internal void CheckUnique(Table table, ImmutableDictionary<Gtri, Row> rows, GoldSnapshot view)
    {
        foreach (var (name, rule) in Columns)
        {
            if (!rule.Unique || view.IsDerived(table.Name, name)) continue;
            var column = table.Columns[name];
            var seen = new HashSet<object>();
            foreach (var row in rows.Values)
            {
                if (row.Table != table.Name || row.Deleted.HasValue) continue;
                var gold = row.Cells.GetValueOrDefault(column.Id)?.Gold ?? column.Empty;
                if (gold.Value != null && !seen.Add(gold.Value))
                    throw new InvalidOperationException($"Duplicate value for UNIQUE column {name}.");
            }
        }
    }

    internal void CheckRow(Table table, Row row, GoldSnapshot view)
    {
        if (row.Deleted.HasValue) return;
        CheckKey(row.Key);
        foreach (var (name, rule) in Columns)
        {
            var column = table.Columns[name];
            if (view.IsDerived(table.Name, name)) continue;
            object? value = (row.Cells.GetValueOrDefault(column.Id)?.Gold ?? column.Empty).Value;
            if (rule.Required && value == null) throw new ArgumentException($"Column {name} cannot be NULL.");
            rule.Check(value);
        }
    }
}

public partial class InMemoryEngine
{
    // Binding and evaluation can run on an immutable pin. Only the final write needs
    // to hold the writer gate. A mismatched base never writes against a different view.
    internal T OnBase<T>(GoldSnapshot expected, Func<T> write)
    {
        lock (_gate)
        {
            CheckWriter();
            if (Current != expected) throw new InvalidOperationException("Stale statement snapshot. Retry the statement.");
            return write();
        }
    }

    internal void WriteRows(ImmutableArray<Input> inputs, ImmutableArray<RowChange> lifecycle, string actor)
    {
        lock (_gate)
        {
            CheckWriter();
            var view = Current;
            if (lifecycle.Length == 0)
            {
                if (!inputs.IsEmpty) CommitOriginal(inputs, null, actor);
                return;
            }
            if (lifecycle.Length > 1 && lifecycle.All(c => c.Action == RowAction.ChangeKey))
            {
                // Move into free keys first. A cycle cannot be represented as
                // individually valid logical revisions without a synthetic key.
                var pending = lifecycle.ToDictionary(c => c.Record);
                var destinations = lifecycle.ToDictionary(c => (c.Table, c.Key));
                var free = new Queue<RowChange>(lifecycle.Where(c =>
                    view.Find(c.Table, c.Key) is not { } owner || owner == c.Record));
                var byRow = inputs.ToLookup(i => i.Record);
                var edits = ImmutableArray.CreateBuilder<Revision>(pending.Count);
                while (free.TryDequeue(out var change))
                {
                    pending.Remove(change.Record);
                    edits.Add(new(new(view.NextZ + edits.Count), Amendment.Original, null, [.. byRow[change.Record]],
                        view.Id, Decision.Pending, actor, Lifecycle: change));
                    var oldKey = view.KeyOf(change.Record)!;
                    if (destinations.TryGetValue((change.Table, oldKey), out var next) && pending.ContainsKey(next.Record))
                        free.Enqueue(next);
                }
                if (pending.Count > 0) throw new InvalidOperationException("Occupied key or cyclic key update.");
                var replacements = edits.MoveToImmutable();
                Install(Prepare(view, replacements), replacements, actor);
                Persist();
                return;
            }
            if (lifecycle.Length == 1 && lifecycle[0].Action == RowAction.ChangeKey)
            {
                var change = lifecycle[0];
                if (view.TableOf(change.Record) != change.Table || view.KeyOf(change.Record) == null ||
                    inputs.Any(input => input.Record != change.Record))
                    throw new ArgumentException("Invalid key change target.");
                CommitOriginal(inputs, change, actor);
                return;
            }
            if (!inputs.IsEmpty || lifecycle.Any(change => change.Action != RowAction.Delete ||
                view.TableOf(change.Record) != change.Table || view.KeyOf(change.Record) == null))
                throw new ArgumentException("Invalid delete target.");
            var changes = lifecycle.Select((change, i) => new Revision(new(view.NextZ + i), Amendment.Original,
                null, [], view.Id, Decision.Pending, actor, Lifecycle: change)).ToImmutableArray();
            Install(Prepare(view, changes), changes, actor);
            Persist();
        }
    }
}
