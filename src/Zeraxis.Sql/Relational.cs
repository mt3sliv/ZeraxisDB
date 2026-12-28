using System.Data;

namespace Zeraxis.Sql;

internal sealed partial class Plan
{
    private sealed record Outer(Field[] Fields, object?[]? Row, HashSet<int> References);
    private Outer? _outer;
    private bool _describe;
    private int _viewDepth;
    internal IReadOnlyDictionary<string, Select>? Views { get; init; }
    internal void Describe(Select query)
    {
        _describe = true;
        Query(query);
    }

    private Plan Child()
    {
        var child = new Plan(db, pin, parameters) { _outer = _outer, _describe = _describe, Views = Views, _viewDepth = _viewDepth };
        foreach (var pair in _relations) child._relations.Add(pair.Key, pair.Value);
        return child;
    }

    private Bound Subquery(Expr expr, Field[] fields, Bound[] args)
    {
        var nested = Child();
        var references = new HashSet<int>();
        nested._outer = new(fields, null, references);
        nested._describe = true;
        var shape = nested.Query(expr.Subquery!);
        bool exists = expr.Op == "EXISTS", scalar = expr.Op == "SCALAR";
        Require(exists || shape.Columns.Count == 1, expr.Token, "Expected a single column");
        var type = exists ? Boolean : shape.Columns[0].DataType;
        if (!exists && !scalar) Common([args[0].Type, type], expr.Token);
        DataTable? cached = null;
        nested._describe = false;
        return new(scalar ? type : Boolean, context =>
        {
            nested._outer = new(fields, context.Row, references);
            var data = cached ?? nested.Query(expr.Subquery!);
            if (references.Count == 0) cached = data;
            if (exists) return data.Rows.Count > 0;
            if (!scalar) return Contains(args[0].Eval(context), Values(data).Select(r => r[0]));
            Require(data.Rows.Count <= 1, expr.Token, "Scalar subquery returned multiple rows");
            return Values(data).FirstOrDefault()?[0];
        }, [.. references, .. args.SelectMany(a => a.References)], args.Any(a => a.Aggregate));
    }

    private readonly Dictionary<string, DataTable> _relations = new(Names);
    private readonly List<Action<Context[]>> _windows = [];

    private static Scan DataScan(string alias, DataTable data) => new(
        data.Columns.Cast<DataColumn>().Select(c => new Field(alias, c.ColumnName, c.DataType)).ToArray(),
        Values(data));

    private static IEnumerable<object?[]> Values(DataTable data) =>
        data.Rows.Cast<DataRow>().Select(r => r.ItemArray.Select(v => v is DBNull ? null : v).ToArray());

    internal DataTable Query(Select query)
    {
        var scope = Child();
        var names = new HashSet<string>(Names);
        foreach (var cte in query.Ctes)
        {
            Require(names.Add(cte.Name.Value), cte.Name, "Duplicate common table expression");
            var data = scope.Query(cte.Query);
            if (cte.Names.Length > 0)
            {
                Require(cte.Names.Length == data.Columns.Count, cte.Name, "Column count mismatch");
                var renamed = new DataTable { Locale = Invariant };
                for (int i = 0; i < cte.Names.Length; i++)
                    renamed.Columns.Add(cte.Names[i].Value, data.Columns[i].DataType);
                foreach (DataRow row in data.Rows) renamed.Rows.Add(row.ItemArray);
                data = renamed;
            }
            scope._relations[cte.Name.Value] = data;
        }
        if (query.Terms.Length == 0) return scope.Simple(query);
        var result = scope.Simple(query with { Order = [], Offset = null, Limit = null });
        var pending = new Stack<(DataTable Data, string Operator)>();
        foreach (var term in query.Terms)
        {
            if (term.Operation != "INTERSECT" && pending.TryPop(out var left))
                result = Combine(left.Data, result, left.Operator, query.Start);
            var rhs = scope.Query(term.Query);
            if (term.Operation == "INTERSECT") result = Combine(result, rhs, term.Operation, query.Start);
            else { pending.Push((result, term.Operation)); result = rhs; }
        }
        if (pending.TryPop(out var last)) result = Combine(last.Data, result, last.Operator, query.Start);
        var scan = DataScan("", result);
        IOrderedEnumerable<object?[]>? ordered = null;
        foreach (var sort in query.Order)
        {
            var e = sort.Expression;
            Require(e.Op == "COLUMN" || e is { Op: "LITERAL", Token.Type: SqlTokenType.IntegerLiteral },
                e.Token, "Expected result name or position");
            int index = e.Op == "COLUMN" ? Lookup(scan.Fields, e) : Limit(e) - 1;
            Require(index >= 0 && index < scan.Fields.Length, e.Token, "Sort position outside result");
            var comparer = Comparer<object?>.Create((a,b) => sort.Descending ? Compare(b,a) : Compare(a,b));
            ordered = ordered == null ? scan.Rows.OrderBy(r => r[index], comparer) :
                ordered.ThenBy(r => r[index], comparer);
        }
        var output = result.Clone();
        int skip = query.Offset == null ? 0 : Limit(query.Offset);
        int take = query.Limit == null ? int.MaxValue : Limit(query.Limit);
        foreach (var row in (ordered ?? scan.Rows).Skip(skip).Take(take)) output.Rows.Add(row);
        return output;
    }

    private static DataTable Combine(DataTable left, DataTable right, string op, SqlToken token)
    {
        Require(left.Columns.Count == right.Columns.Count, token, "Set column count mismatch");
        var result = new DataTable { Locale = Invariant };
        for (int i = 0; i < left.Columns.Count; i++)
        {
            var type = Common([left.Columns[i].DataType, right.Columns[i].DataType], token);
            result.Columns.Add(left.Columns[i].ColumnName, type);
        }
        IEnumerable<object?[]> Cast(DataTable t) => Values(t).Select(row =>
            row.Select((value, i) => Promote(value, result.Columns[i].DataType)).ToArray());
        var l = Cast(left);
        var r = Cast(right);
        var comparer = new KeyComparer();
        var rows = op switch
        {
            "UNION ALL" => l.Concat(r),
            "UNION" => l.Union(r, comparer),
            "INTERSECT" => l.Intersect(r, comparer),
            "EXCEPT" => l.Except(r, comparer),
            _ => throw new SqlException("Unknown set operator", token)
        };
        foreach (var row in rows) result.Rows.Add(row);
        return result;
    }

    private Bound BindWindow(Expr expr, Field[] fields, bool allowed)
    {
        var token = expr.Token;
        var window = expr.Window!;
        string name = token.Value.ToUpperInvariant();
        bool rank = name is "RANK" or "DENSE_RANK" or "ROW_NUMBER";
        bool shift = name is "LEAD" or "LAG";
        Require(allowed && expr.Qualifier == null, token, "Unexpected window function");
        Require(rank ? expr.Args.Length == 0 : shift ? expr.Args.Length is 1 or 2 :
            name is "COUNT" or "SUM" or "MIN" or "MAX" or "AVG", token, "Invalid window call");
        var partition = window.Partition.Select(e => Bind(e, fields, false)).ToArray();
        var order = window.Order.Select(s => (Key: Bind(s.Expression, fields, false), s.Descending)).ToArray();
        var operand = rank ? Bound.Constant(1L) : shift ? Bind(expr.Args[0], fields, false) : Aggregate(expr, fields, name);
        int distance = shift && expr.Args.Length == 2 ? Limit(expr.Args[1]) : 1;
        var values = new Dictionary<object?[], object?>(ReferenceEqualityComparer.Instance);
        int CompareOrder(Context x, Context y)
        {
            foreach (var (key, desc) in order)
            {
                int n = Compare(key.Eval(x), key.Eval(y));
                if (n != 0) return desc ? -n : n;
            }
            return 0;
        }
        _windows.Add(rows =>
        {
            foreach (var group in rows.GroupBy(c => partition.Select(p => p.Eval(c)).ToArray(), new KeyComparer()))
            {
                var sorted = group.Order(Comparer<Context>.Create(CompareOrder)).ToArray();
                int dense = 0, first = 0;
                object? total = null;
                for (int i = 0; i < sorted.Length; i++)
                {
                    if (i == 0 || CompareOrder(sorted[i-1], sorted[i]) != 0)
                    {
                        first = i;
                        dense++;
                        if (!rank && !shift && window.Preceding == null)
                        {
                            int end = i + 1;
                            while (end < sorted.Length && CompareOrder(sorted[i], sorted[end]) == 0) end++;
                            total = operand.Eval(new([], sorted.Take(end).Select(c => c.Row).ToArray()));
                        }
                    }
                    if (!rank && !shift && window.Preceding is { } distanceBack)
                    {
                        int start = Math.Max(0, i - distanceBack);
                        total = operand.Eval(new([], sorted.Skip(start).Take(i - start + 1).Select(c => c.Row).ToArray()));
                    }
                    long next = name == "LEAD" ? (long)i + distance : i - distance;
                    values[sorted[i].Row] = rank ? (long)(name == "DENSE_RANK" ? dense :
                        name == "RANK" ? first + 1 : i + 1) : shift ?
                        next < 0 || next >= sorted.Length ? null : operand.Eval(sorted[next]) : total;
                }
            }
        });
        return new(operand.Type, c => values[c.Row], []);
    }
}
