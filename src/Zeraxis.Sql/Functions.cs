using System.Text.RegularExpressions;

namespace Zeraxis.Sql;

internal sealed partial class Plan
{
    private static Type Common(IEnumerable<Type> types, SqlToken token)
    {
        var known = types.Where(t => t != Unknown).Distinct().ToArray();
        if (known.Length == 0) return Unknown;
        if (known.Length == 1) return known[0];
        Require(known.All(Numeric), token, "Incompatible value types");
        return Fixed;
    }

    private static object? Promote(object? value, Type type) =>
        type == Fixed && value != null ? Convert.ToDecimal(value, Invariant) : value;

    private Bound Extended(Expr expr, Field[] fields, bool aggregates)
    {
        var token = expr.Token;
        var name = expr.Op == "CALL" ? token.Value.ToUpperInvariant() : expr.Op;
        var args = expr.Args.Select(e => Bind(e, fields, aggregates)).ToArray();
        var types = args.Select(a => a.Type).ToArray();
        Bound Result(Type type, Func<Context, object?> eval) =>
            new(type, eval, args.SelectMany(a => a.References).ToArray(), args.Any(a => a.Aggregate));
        void Arity(int min, int? max = null) => Require(args.Length >= min && args.Length <= (max ?? min),
            token, $"Invalid number of arguments to {name}");
        void Expect(int index, Type type) => Require(types[index] == type || types[index] == Unknown,
            token, $"Invalid argument type for {name}");

        if (expr.Subquery != null) return Subquery(expr, fields, args);
        switch (name)
        {
            case "CASE":
                for (int i = 0; i + 1 < args.Length; i += 2) Predicate(args[i], token);
                var branchType = Common(types.Where((_, i) => i % 2 == 1 || i == types.Length - 1), token);
                return Result(branchType, c =>
                {
                    for (int i = 0; i + 1 < args.Length; i += 2)
                        if (args[i].Eval(c) is true) return Promote(args[i+1].Eval(c), branchType);
                    return args.Length % 2 == 1 ? Promote(args[^1].Eval(c), branchType) : null;
                });
            case "IN":
                Common(types, token);
                return Result(Boolean, c => Contains(args[0].Eval(c), args.Skip(1).Select(a => a.Eval(c))));
            case "BETWEEN":
                Common(types, token);
                return Result(Boolean, c =>
                {
                    var x = args[0].Eval(c);
                    var lo = args[1].Eval(c);
                    var hi = args[2].Eval(c);
                    bool? lower = x == null || lo == null ? null : Compare(x, lo) >= 0;
                    bool? upper = x == null || hi == null ? null : Compare(x, hi) <= 0;
                    return lower & upper;
                });
            case "COALESCE":
                Arity(2, int.MaxValue);
                var common = Common(types, token);
                return Result(common, c =>
                {
                    foreach (var arg in args)
                        if (arg.Eval(c) is { } value) return Promote(value, common);
                    return null;
                });
            case "NULLIF":
                Arity(2);
                Common(types, token);
                return Result(types[0], c =>
                {
                    var x = args[0].Eval(c);
                    return Compare(x, args[1].Eval(c)) == 0 ? null : x;
                });
        }

        Type result;
        switch (name)
        {
            case "CONCAT": case "||": case "UPPER": case "LOWER": case "TRIM":
            case "LTRIM": case "RTRIM": case "LENGTH": case "CHAR_LENGTH": case "LIKE": case "REPLACE":
                if (name == "CONCAT") Arity(2, int.MaxValue);
                else Arity(name is "LIKE" or "||" ? 2 : name == "REPLACE" ? 3 : 1);
                for (int i = 0; i < args.Length; i++) Expect(i, Text);
                result = name is "LENGTH" or "CHAR_LENGTH" ? Number : name == "LIKE" ? Boolean : Text;
                break;
            case "SUBSTR": case "SUBSTRING":
                Arity(2,3); Expect(0, Text); Expect(1, Number);
                if (args.Length == 3) Expect(2, Number);
                result = Text;
                break;
            case "CAST_TEXT": case "CAST_BIGINT": case "CAST_DECIMAL": case "CAST_BOOLEAN":
                Arity(1);
                result = name switch { "CAST_TEXT" => Text, "CAST_BIGINT" => Number, "CAST_BOOLEAN" => Boolean, _ => Fixed };
                break;
            case "ABS": case "ROUND": case "CEILING": case "FLOOR":
                Arity(1, name == "ROUND" ? 2 : 1);
                Require(types[0] == Fixed || types[0] == Number || types[0] == Unknown, token, "Signed number required");
                if (args.Length == 2) Expect(1, Number);
                result = types[0];
                break;
            default: throw new SqlException($"Unknown function {name}", token);
        }

        return Result(result, c =>
        {
            var values = args.Select(a => a.Eval(c)).ToArray();
            if (name == "CONCAT") return string.Concat(values);
            if (values.Contains(null)) return null;
            string Str(int i) => (string)values[i]!;
            int Int(int i) => checked((int)(long)values[i]!);
            object first = values[0]!;
            switch (name)
            {
                case "||": return Str(0) + Str(1);
                case "UPPER": return Str(0).ToUpperInvariant();
                case "LOWER": return Str(0).ToLowerInvariant();
                case "TRIM": return Str(0).Trim();
                case "LTRIM": return Str(0).TrimStart();
                case "RTRIM": return Str(0).TrimEnd();
                case "LENGTH": case "CHAR_LENGTH": return (long)Str(0).Length;
                case "REPLACE": return Str(0).Replace(Str(1), Str(2), StringComparison.Ordinal);
                case "LIKE":
                    string pattern = Regex.Escape(Str(1)).Replace("%", ".*").Replace("_", ".");
                    return Regex.IsMatch(Str(0), @"\A" + pattern + @"\z", RegexOptions.NonBacktracking | RegexOptions.Singleline);
                case "SUBSTR": case "SUBSTRING":
                    var s = Str(0);
                    Require(Int(1) >= 1, token, "Substring positions start at one");
                    int start = Math.Min(Int(1) - 1, s.Length);
                    return s.Substring(start, args.Length < 3 ? s.Length - start : Math.Min(Int(2), s.Length - start));
                case "CAST_TEXT": return Convert.ToString(first, Invariant);
                case "CAST_BIGINT": return first is decimal d ? checked((long)d) : Convert.ToInt64(first, Invariant);
                case "CAST_BOOLEAN": return Convert.ToBoolean(first, Invariant);
                case "CAST_DECIMAL": return Convert.ToDecimal(first, Invariant);
                case "ABS": return first is long n ? (object)Math.Abs(n) : Math.Abs((decimal)first);
                default:
                    if (first is long) return first;
                    decimal number = (decimal)first;
                    return name == "CEILING" ? Math.Ceiling(number) : name == "FLOOR" ? Math.Floor(number) :
                        Math.Round(number, args.Length == 1 ? 0 : Int(1), MidpointRounding.AwayFromZero);
            }
        });
    }

    private static bool? Contains(object? value, IEnumerable<object?> candidates)
    {
        bool unknown = false;
        foreach (var item in candidates)
            if (value == null || item == null) unknown = true;
            else if (Compare(value, item) == 0) return true;
        return unknown ? null : false;
    }
}
