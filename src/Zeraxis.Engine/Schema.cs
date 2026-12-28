using System.Collections.Immutable;
using System.Globalization;
using Zeraxis.Core;
using Zeraxis.Resolvers;

namespace Zeraxis.Engine;

public sealed record ColumnDefinition(string Name, ValueKind Kind, string ResolverId = "LATEST", string Version = "1.0");

public partial class InMemoryEngine
{
    private readonly ResolverRegistry _registry;
    public InMemoryEngine() : this(new ResolverRegistry()) { }
    public InMemoryEngine(ResolverRegistry registry) =>
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));

    private Column BindColumn(ColumnId id, ColumnDefinition definition)
    {
        var (name, kind, resolverId, version) = definition;
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(resolverId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        resolverId = resolverId.ToUpperInvariant();
        var (implementation, options) = _registry.Resolve(resolverId, version);
        var resolution = version == "1.0" && Enum.TryParse<Resolution>(resolverId, true, out var builtIn)
            && Enum.IsDefined(builtIn) && builtIn.ToString().ToUpperInvariant() == resolverId
            ? builtIn : Resolution.Custom;
        if (!Enum.IsDefined(kind) || kind == ValueKind.Text && resolution is not (Resolution.Latest or Resolution.First))
            throw new ArgumentException("Resolver requires Int64 inputs.");
        if (resolution == Resolution.Custom)
        {
            bool compatible = implementation.GetType().GetInterfaces().Any(i => i.IsGenericType &&
                i.GetGenericTypeDefinition() == typeof(ITemporalResolver<,,>) &&
                i.GenericTypeArguments[0] == typeof(long) && i.GenericTypeArguments[2] == typeof(long?));
            if (!compatible || implementation.Initialize() is not { } initial || implementation.GetGold(initial, default) != null)
                throw new ArgumentException("Custom columns require Int64 inputs, nullable Int64 results and NULL on empty.");
        }
        return new(id, name, kind, resolution)
        {
            Implementation = implementation, Options = options, ResolverId = resolverId, Version = version
        };
    }

    public Table CreateResolvedTable(string name, params ColumnDefinition[] columns) =>
        DefineResolved(name, null, columns);

    public Column AddColumn(string tableName, ColumnDefinition definition)
    {
        lock (_gate)
        {
            CheckWriter();
            var view = Current;
            var table = view.Tables[tableName];
            string name = definition.Name;
            if (name.StartsWith("SYSTEM_", StringComparison.OrdinalIgnoreCase) ||
                table.Columns.Keys.Contains(name, StringComparer.OrdinalIgnoreCase) ||
                string.Equals(name, table.Rules?.KeyName, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Duplicate or reserved column.");
            var column = BindColumn(new(checked(_lastColumn + 1)), definition);
            var rules = table.Rules;
            if (rules != null)
                rules = rules with { Columns = rules.Columns.Add(name, new(false, 0, 0, 0)) };
            table = table with { Columns = table.Columns.Add(name, column), Rules = rules };
            rules?.CheckSchema(table);
            var next = new GoldSnapshot(view, tables: view.Tables.SetItem(tableName, table));
            next.RefreshRelations();
            _lastColumn = column.Id.Value;
            _snapshots.Add(next);
            Persist();
            return column;
        }
    }

    public Column AlterColumn(string tableName, string name, ColumnDefinition replacement,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            CheckWriter();
            var view = Current;
            var table = view.Tables[tableName];
            var old = table.Columns[name];
            var column = BindColumn(old.Id, replacement);
            if (column == old) return old;
            if (table.Columns.Values.Any(c => c.Id != old.Id && Same(c.Name, column.Name)) ||
                Same(table.Rules?.KeyName, column.Name) || column.Name.StartsWith("SYSTEM_", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Duplicate or reserved column name.");
            if ((column.Name != name || column.Kind != old.Kind) &&
                _grants.Values.Any(set => set.Any(t => t.Table == tableName && t.Column == name)))
                throw new InvalidOperationException("Cannot rename or retype a granted ETL target.");

            // HISTORY includes approved ancestors even when an amendment has replaced
            // their effective value. Every such input must remain projectable.
            if (column.Kind != old.Kind)
            {
                foreach (var revision in _audit.Values)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (revision.Status != Decision.Approved) continue;
                    var basis = GetSnapshot(revision.Base);
                    foreach (var input in revision.Inputs)
                        if (view.TableOf(input.Record) == tableName &&
                            basis.Tables[tableName].Columns[input.Column].Id == old.Id)
                            ConvertInput(input.Value, column.Kind);
                }
            }

            var rules = table.Rules;
            if (rules != null)
            {
                var rule = rules.Columns[name];
                if (rule.HasDefault && column.Kind != old.Kind)
                    throw new ArgumentException("Cannot retype a column with a default.");
                if (rule.Precision > 0 && (old.Kind != column.Kind || column.Resolver is Resolution.Count or Resolution.Avg))
                    throw new ArgumentException("Incompatible fixed-point change.");
                rules = rules with { Columns = rules.Columns.Remove(name).Add(column.Name,
                    column.Kind == old.Kind ? rule : rule with { MaxLength = 0, Precision = 0, Scale = 0 }) };
            }
            table = table with { Columns = table.Columns.Remove(name).Add(column.Name, column), Rules = rules };
            rules?.CheckSchema(table);
            var rows = view.Rows;
            var next = new GoldSnapshotId(checked(view.Id.Value + 1));
            foreach (var (id, row) in view.Rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (row.Table != tableName) continue;
                var updated = row;
                if (row.Cells.TryGetValue(old.Id, out var cell))
                {
                    var history = ConvertHistory(cell, old.Kind, column.Kind);
                    var rebuilt = Cell.Fold(column, history, next, view.Diagnostics, cancellationToken: cancellationToken);
                    updated = row with { Cells = row.Cells.SetItem(column.Id, rebuilt) };
                    rows = rows.SetItem(id, updated);
                }
                rules?.CheckRow(table, updated, view);
            }
            cancellationToken.ThrowIfCancellationRequested();
            rules?.CheckUnique(table, rows, view);
            var altered = new GoldSnapshot(view, tables: view.Tables.SetItem(tableName, table), rows: rows);
            if (view.Catalog.Active)
            {
                var catalog = view.Catalog.Rename(tableName, name, column.Name).Bind(altered);
                altered = new(view, tables: altered.Tables, rows: rows, catalog: catalog);
                altered.RefreshRelations();
            }
            _snapshots.Add(altered);
            Persist();
            return column;
        }

        static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    internal static object? ConvertInput(object? value, ValueKind target)
    {
        if (target == ValueKind.Text && value is long n) return n.ToString(CultureInfo.InvariantCulture);
        if (target == ValueKind.Int64 && value is string text)
        {
            if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) ||
                text != parsed.ToString(CultureInfo.InvariantCulture))
                throw new ArgumentException("Type migration requires canonical signed integers.");
            return parsed;
        }
        return value;
    }

    private static ImmutableSortedDictionary<(long, int), Contribution<object>> ConvertHistory(
        Cell cell, ValueKind from, ValueKind to)
    {
        if (from == to) return cell.History;
        var history = cell.History.ToBuilder();
        foreach (var (key, value) in cell.History)
            history[key] = value with { Payload = ConvertInput(value.Payload, to)! };
        return history.ToImmutable();
    }
}
