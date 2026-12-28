using System.Collections;
using System.Data;

namespace Zeraxis.Sql;

internal sealed partial class Plan
{
    private sealed class KeyComparer : IEqualityComparer<object?[]>
    {
        public bool Equals(object?[]? x, object?[]? y) => StructuralComparisons.StructuralEqualityComparer.Equals(x, y);
        public int GetHashCode(object?[] obj) => StructuralComparisons.StructuralEqualityComparer.GetHashCode(obj);
    }

    private static IEnumerable<object?[]> NestedLoop(Scan left, Scan right, Bound? predicate, string kind)
    {
        var inner = right.Rows.ToArray();
        var matched = new bool[inner.Length];
        foreach (var row in left.Rows)
        {
            bool found = false;
            for (int i = 0; i < inner.Length; ++i)
            {
                var match = inner[i];
                object?[] joined = [.. row, .. match];
                if (predicate != null && predicate.Eval(new(joined)) is not true) continue;
                matched[i] = true;
                found = true;
                yield return joined;
            }
            if (!found && kind is "LEFT" or "FULL") yield return [.. row, .. new object?[right.Fields.Length]];
        }
        if (kind is "RIGHT" or "FULL")
            for (int i = 0; i < inner.Length; ++i)
                if (!matched[i]) yield return [.. new object?[left.Fields.Length], .. inner[i]];
    }

    private readonly List<(Expr Expression, Bound Value)> _groupExpressions = [];

    private static bool Equivalent(Expr a, Expr b)
    {
        if (a.Subquery != null || b.Subquery != null || a.Window != null || b.Window != null) return false;
        if (a.Op != b.Op || !Names.Equals(a.Qualifier, b.Qualifier) || a.Args.Length != b.Args.Length) return false;
        if (a.Op == "LITERAL" ? a.Token.Type != b.Token.Type || a.Token.Value != b.Token.Value :
            !Names.Equals(a.Token.Value, b.Token.Value)) return false;
        return a.Args.Zip(b.Args).All(pair => Equivalent(pair.First, pair.Second));
    }

    private DataTable Simple(Select query)
    {
        var scan = BindSource(query.Source);
        foreach (var join in query.Joins)
        {
            Require(!scan.Fields.Any(f => Names.Equals(f.Alias, join.Source.Alias)),
                join.Source.Table, "Duplicate table alias");
            var right = BindSource(join.Source);
            Field[] combined = [.. scan.Fields, .. right.Fields];
            var on = join.Predicate == null ? null : Predicate(Bind(join.Predicate, combined, false), join.Predicate.Token);
            scan = new(combined, NestedLoop(scan, right, on, join.Kind));
        }

        var fields = scan.Fields;
        var filter = query.Where == null ? null : Predicate(Bind(query.Where, fields, false), query.Where.Token);
        var groupedColumns = new HashSet<int>();
        foreach (var item in query.Group)
        {
            var expr = item;
            if (item is { Op: "LITERAL", Token.Type: SqlTokenType.IntegerLiteral })
            {
                int ordinal = Limit(item);
                Require(ordinal > 0 && ordinal <= query.Columns.Length && query.Columns.All(c => c.Expression.Op != "*ALL"),
                    item.Token, "Invalid GROUP BY position");
                expr = query.Columns[ordinal - 1].Expression;
            }
            var key = Bind(expr, fields, false);
            if (expr.Op == "COLUMN") groupedColumns.UnionWith(key.References);
            _groupExpressions.Add((expr, key));
        }
        var having = query.Having == null ? null : Predicate(Bind(query.Having, fields), query.Having.Token);
        var outputs = new List<(string Name, Bound Value)>();
        foreach (var item in query.Columns)
        {
            var expr = item.Expression;
            if (expr.Op != "*ALL")
            {
                var value = Bind(expr, fields);
                string name = item.Alias ?? (expr.Op switch
                {
                    "COLUMN" => value.References.Length == 0 ? expr.Token.Value : fields[value.References[0]].Name,
                    "CALL" => expr.Token.Value.ToUpperInvariant(),
                    _ => $"Column{outputs.Count + 1}"
                });
                outputs.Add((name, value));
                continue;
            }
            Require(item.Alias == null, expr.Token, "A wildcard cannot have an alias");
            int start = outputs.Count;
            for (int i = 0; i < fields.Length; i++)
            {
                var f = fields[i];
                if (f.Hidden || expr.Qualifier != null && !Names.Equals(f.Alias, expr.Qualifier)) continue;
                int index = i;
                outputs.Add((f.Name, new(f.Type, ctx => ctx.Row[index], [index])));
            }
            Require(outputs.Count > start, expr.Token, "Unknown wildcard qualifier");
        }

        var sorts = query.Order.Select(sort =>
        {
            var expr = sort.Expression;
            if (expr is { Op: "LITERAL", Token.Type: SqlTokenType.IntegerLiteral })
            {
                int position = Limit(expr);
                Require(position >= 1 && position <= outputs.Count, expr.Token, "ORDER BY position out of range");
                return (Value: outputs[position - 1].Value, sort.Descending);
            }
            if (expr is { Op: "COLUMN", Qualifier: null })
            {
                var matches = outputs.Where(o => Names.Equals(o.Name, expr.Token.Value)).ToArray();
                Require(matches.Length <= 1, expr.Token, "Ambiguous ORDER BY name");
                if (matches.Length == 1) return (matches[0].Value, sort.Descending);
            }
            Require(!query.Distinct, expr.Token, "Use a projected name for ORDER BY with DISTINCT");
            return (Value: Bind(expr, fields), sort.Descending);
        }).ToArray();
        var evaluated = outputs.Select(o => o.Value).Concat(sorts.Select(s => s.Value)).ToList();
        if (having != null) evaluated.Add(having);
        bool grouped = _groupExpressions.Count != 0 || evaluated.Any(b => b.Aggregate);
        Require(grouped || having == null, query.Start, "HAVING requires grouping or an aggregate");
        if (grouped)
            Require(evaluated.All(b => b.References.All(groupedColumns.Contains)), query.Start,
                "Non-aggregated columns must appear in GROUP BY");
        int offset = query.Offset == null ? 0 : Limit(query.Offset);
        int limit = query.Limit == null ? int.MaxValue : Limit(query.Limit);

        // All references, types, cutoffs and bounds have been checked before opening the scans.
        IEnumerable<Context> Contexts()
        {
            var filtered = scan.Rows.Where(row => filter == null || filter.Eval(new(row)) is true);
            if (!grouped)
            {
                foreach (var row in filtered) yield return new(row);
            }
            else if (_groupExpressions.Count == 0)
                yield return new(new object?[fields.Length], filtered.ToArray());
            else
            {
                foreach (var group in filtered.GroupBy(row => _groupExpressions.Select(g => g.Value.Eval(new(row))).ToArray(), new KeyComparer()))
                    yield return new(group.First(), group.ToArray());
            }
        }

        IEnumerable<Context> contexts = Contexts().Where(c => having == null || having.Eval(c) is true);
        if (!_describe && _windows.Count > 0)
        {
            Require(!grouped, query.Start, "Use a derived table to window grouped results");
            var materialized = contexts.ToArray();
            foreach (var window in _windows) window(materialized);
            contexts = materialized;
        }
        IOrderedEnumerable<Context>? ordered = null;
        foreach (var (key, desc) in sorts)
        {
            var comparer = Comparer<object?>.Create((a, b) => desc ? Compare(b, a) : Compare(a, b));
            ordered = ordered == null ? contexts.OrderBy(key.Eval, comparer) : ordered.ThenBy(key.Eval, comparer);
        }
        var rows = (ordered ?? contexts).Select(c => outputs.Select(o => o.Value.Eval(c)).ToArray());
        if (query.Distinct) rows = rows.Distinct(new KeyComparer());

        var result = new DataTable { Locale = Invariant, CaseSensitive = true };
        var used = new HashSet<string>(Names);
        foreach (var (name, value) in outputs)
        {
            string label = name;
            for (int n = 2; !used.Add(label); n++) label = $"{name}_{n}";
            result.Columns.Add(label, value.Type);
        }
        if (_describe) return result;
        foreach (var row in rows.Skip(offset).Take(limit))
            result.Rows.Add(row.Select(v => v ?? DBNull.Value).ToArray());
        return result;
    }
}
