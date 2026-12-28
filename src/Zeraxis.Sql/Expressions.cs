using System.Globalization;
using Zeraxis.Core;
using Zeraxis.Engine;

namespace Zeraxis.Sql;

internal sealed record Origin(GoldSnapshot View, Table Table, Column Column, RevisionId? Cutoff);
internal sealed record Field(string Alias, string Name, Type Type, bool Hidden = false, Origin? Origin = null);
internal sealed record Scan(Field[] Fields, IEnumerable<object?[]> Rows);
internal readonly record struct Context(object?[] Row, IReadOnlyList<object?[]>? Group = null);
internal sealed record Bound(Type Type, Func<Context, object?> Eval, int[] References, bool Aggregate = false)
{
    public static Bound Constant(object? value) => new(value?.GetType() ?? typeof(object), _ => value, []);
}

internal sealed partial class Plan(InMemoryEngine db, GoldSnapshot pin, IReadOnlyDictionary<string, object?> parameters)
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly Type Unknown = typeof(object), Number = typeof(long), Text = typeof(string),
        Boolean = typeof(bool), Unsigned = typeof(ulong), Fixed = typeof(decimal);

    private static bool Numeric(Type type) => type == Number || type == Fixed || type == Unsigned;
    private static void Require(bool condition, SqlToken token, string message)
    {
        if (!condition) throw new SqlException(message, token);
    }

    private static int Lookup(Field[] fields, Expr expr)
    {
        int index = -1;
        for (int i = 0; i < fields.Length; i++)
        {
            if (!Names.Equals(fields[i].Name, expr.Token.Value) ||
                expr.Qualifier != null && !Names.Equals(fields[i].Alias, expr.Qualifier)) continue;
            Require(index < 0, expr.Token, $"Ambiguous column {expr.Token.Value}");
            index = i;
        }
        Require(index >= 0, expr.Token, $"Unknown column {expr.Token.Value}");
        return index;
    }

    private object? Literal(SqlToken token)
    {
        switch (token.Type)
        {
            case SqlTokenType.StringLiteral: return token.Value;
            case SqlTokenType.IntegerLiteral: return long.Parse(token.Value, Invariant);
            case SqlTokenType.DecimalLiteral:
                Require(token.Value.Replace(".", "").Length <= 28, token, "Numeric literal exceeds 28 digits");
                return decimal.Parse(token.Value, Invariant);
            case SqlTokenType.Parameter:
                if (!parameters.TryGetValue(token.Value[1..], out var value))
                    throw new SqlException($"Missing parameter {token.Value}", token);
                return value switch
                {
                    DBNull or null => null,
                    byte or short or int or sbyte or ushort or uint => Convert.ToInt64(value, Invariant),
                    Gtri id when id.IsValid => id.Value,
                    RevisionId z => z.Value,
                    Amendment w => (long)w.Value,
                    GoldSnapshotId snapshot => snapshot.Value,
                    string or long or ulong or decimal or bool or Guid => value,
                    _ => throw new SqlException($"Unsupported parameter type for {token.Value}", token)
                };
            default: return Names.Equals(token.Value, "NULL") ? null : Names.Equals(token.Value, "TRUE");
        }
    }

    private T Constant<T>(Expr expr)
    {
        var result = Bind(expr, [], false).Eval(new([]));
        return result is T typed ? typed : throw new SqlException($"Expected a non-null {typeof(T).Name}", expr.Token);
    }

    private int Limit(Expr e)
    {
        long n = Constant<long>(e);
        Require(n >= 0 && n <= int.MaxValue, e.Token, "Expected a number between zero and 2147483647");
        return (int)n;
    }

    private static int Compare(object? a, object? b)
    {
        if (a == null || b == null) return a == b ? 0 : a == null ? -1 : 1;
        if (a is string s) return string.CompareOrdinal(s, (string)b);
        if (Numeric(a.GetType())) return Convert.ToDecimal(a, Invariant).CompareTo(Convert.ToDecimal(b, Invariant));
        return ((IComparable)a).CompareTo(b);
    }

    private static Bound Predicate(Bound bound, SqlToken token)
    {
        Require(bound.Type == Boolean || bound.Type == Unknown, token, "Expected a Boolean condition");
        return bound;
    }

    private Bound Bind(Expr expr, Field[] fields, bool aggregates = true)
    {
        var token = expr.Token;
        if (aggregates && expr.Op != "COLUMN")
            foreach (var group in _groupExpressions)
                if (Equivalent(expr, group.Expression)) return group.Value with { References = [] };
        if (expr.Op == "LITERAL") return Bound.Constant(Literal(token));
        if (expr.Op == "COLUMN")
        {
            bool local = fields.Any(f => expr.Qualifier == null ?
                Names.Equals(f.Name, token.Value) : Names.Equals(f.Alias, expr.Qualifier));
            if (!local && _outer is { } outer)
            {
                int key = Lookup(outer.Fields, expr);
                outer.References.Add(key);
                return new(outer.Fields[key].Type, _ => outer.Row![key], []);
            }
            int index = Lookup(fields, expr);
            return new(fields[index].Type, ctx => ctx.Row[index], [index]);
        }
        if (expr.Op == "*ALL") throw new SqlException("Wildcard requires a projection or COUNT(*)", token);
        if (expr.Window != null) return BindWindow(expr, fields, aggregates);
        if (expr.Op is "SCALAR" or "EXISTS" or "IN" or "BETWEEN" or "LIKE" or "||" or "CASE")
            return Extended(expr, fields, aggregates);
        if (expr.Op == "CALL")
        {
            string name = token.Value.ToUpperInvariant();
            if (name is not ("COUNT" or "SUM" or "AVG" or "MIN" or "MAX"))
            {
                Require(expr.Qualifier == null, token, "DISTINCT requires an aggregate");
                if (name == "RELATED_VALUE") return RelatedValue(expr, fields);
                if (name is not ("VALUE_AT" or "CONTRIBUTION_AT")) return Extended(expr, fields, aggregates);
            }
            if (name is "VALUE_AT" or "CONTRIBUTION_AT") return HistoricalCall(expr, fields, name);
            Require(aggregates, token, "Aggregate is not valid here");
            return Aggregate(expr, fields, name);
        }

        if (expr.Op == "U-" && expr.Args[0] is { Token.Type: SqlTokenType.IntegerLiteral, Token.Value: "9223372036854775808" })
            return Bound.Constant(long.MinValue);
        var a = Bind(expr.Args[0], fields, aggregates);
        Bound Unary(Type type, Func<object?, object?> eval) =>
            new(type, ctx => eval(a.Eval(ctx)), a.References, a.Aggregate);
        switch (expr.Op)
        {
            case "IS NULL": return Unary(Boolean, x => x == null);
            case "IS NOT NULL": return Unary(Boolean, x => x != null);
            case "NOT":
                Predicate(a, token);
                return Unary(Boolean, x => !(bool?)x);
            case "U+": case "U-":
                Require(a.Type == Number || a.Type == Fixed || a.Type == Unknown, token, "Expected signed number");
                if (expr.Op == "U+") return a;
                return Unary(a.Type, x => x == null ? null : x is decimal d ? (object)(-d) : checked(-(long)x));
        }

        var b = Bind(expr.Args[1], fields, aggregates);
        Bound Binary(Type type, Func<object?, object?, object?> eval) =>
            new(type, ctx => eval(a.Eval(ctx), b.Eval(ctx)), [.. a.References, .. b.References], a.Aggregate || b.Aggregate);
        if (expr.Op is "AND" or "OR")
        {
            Predicate(a, token);
            Predicate(b, token);
            return Binary(Boolean, (x, y) => expr.Op == "AND" ? (bool?)x & (bool?)y : (bool?)x | (bool?)y);
        }
        if (expr.Op is "=" or "<>" or "!=" or "<" or ">" or "<=" or ">=")
        {
            Require(a.Type == b.Type || a.Type == Unknown || b.Type == Unknown || Numeric(a.Type) && Numeric(b.Type),
                token, "Incompatible comparison types");
            return Binary(Boolean, (x, y) =>
            {
                if (x == null || y == null) return null;
                int n = Compare(x, y);
                return expr.Op switch { "=" => n == 0, "<" => n < 0, ">" => n > 0, "<=" => n <= 0, ">=" => n >= 0, _ => n != 0 };
            });
        }
        Require((a.Type == Unknown || a.Type == Number || a.Type == Fixed) &&
                (b.Type == Unknown || b.Type == Number || b.Type == Fixed), token, "Expected numeric operands");
        bool useDecimal = a.Type == Fixed || b.Type == Fixed;
        return Binary(useDecimal ? Fixed : Number, (x, y) =>
        {
            if (x == null || y == null) return null;
            if (useDecimal)
            {
                decimal l = Convert.ToDecimal(x, Invariant), r = Convert.ToDecimal(y, Invariant);
                return expr.Op switch { "+" => l + r, "-" => l - r, "*" => l * r, "/" => l / r, _ => l % r };
            }
            long m = (long)x, n = (long)y;
            return checked(expr.Op switch { "+" => m + n, "-" => m - n, "*" => m * n, "/" => m / n, _ => m % n });
        });
    }

    private Bound Aggregate(Expr expr, Field[] fields, string name)
    {
        var token = expr.Token;
        Require(name is "COUNT" or "SUM" or "MIN" or "MAX" or "AVG", token, $"Unknown function {name}");
        Require(expr.Args.Length == 1, token, "Expected one aggregate argument");
        var arg = expr.Args[0];
        bool all = name == "COUNT" && arg is { Op: "*ALL", Qualifier: null };
        Require(!all || expr.Qualifier == null, token, "DISTINCT requires an expression");
        var operand = all ? Bound.Constant(1L) : Bind(arg, fields, false);
        if (name is "SUM" or "AVG")
            Require(operand.Type == Number || operand.Type == Fixed || operand.Type == Unknown, token, "Expected numeric argument");
        var type = name switch { "COUNT" => Number, "AVG" => Fixed, _ => operand.Type };
        return new(type, ctx =>
        {
            HashSet<object>? seen = expr.Qualifier == "DISTINCT" ? [] : null;
            long count = 0, sum = 0;
            decimal total = 0;
            object? best = null;
            foreach (var row in ctx.Group!)
            {
                var value = operand.Eval(new(row));
                if (value == null || seen?.Add(value) == false) continue;
                count++;
                if (name is "MIN" or "MAX")
                {
                    if (best == null || (name == "MIN" ? Compare(value, best) < 0 : Compare(value, best) > 0)) best = value;
                }
                else if (name == "AVG" || name == "SUM" && type == Fixed) total += Convert.ToDecimal(value, Invariant);
                else if (name == "SUM") sum = checked(sum + (long)value);
            }
            if (name == "COUNT") return count;
            if (count == 0) return null;
            if (name == "AVG") return total / count;
            if (name == "SUM") return type == Fixed ? (object)total : sum;
            return best;
        }, [], true);
    }
}
