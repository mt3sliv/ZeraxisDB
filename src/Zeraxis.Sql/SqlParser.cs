using System.Globalization;

namespace Zeraxis.Sql;

internal sealed partial class SqlParser
{
    private readonly List<SqlToken> _tokens;
    private int _i;
    private SqlToken Current => _tokens[_i];
    private SqlToken Take() => _tokens[_i++];
    private SqlException Error(string message) => new(message, Current);
    private static bool Is(SqlToken token, string text) =>
        token.Type is not (SqlTokenType.StringLiteral or SqlTokenType.QuotedIdentifier or SqlTokenType.Parameter)
        && token.Value.Equals(text, StringComparison.OrdinalIgnoreCase);
    private bool At(string text) => Is(Current, text);
    private bool Eat(string text)
    {
        if (!At(text)) return false;
        Take();
        return true;
    }
    private void Expect(string text)
    {
        if (!Eat(text)) throw Error($"Expected {text}");
    }
    private static bool Identifier(SqlToken t) => t.Type is SqlTokenType.Identifier or SqlTokenType.QuotedIdentifier
        || t.Type is >= SqlTokenType.KeywordSelect and <= SqlTokenType.KeywordContributionAt;
    private SqlToken Name()
    {
        if (!Identifier(Current) || Current.Value.Length == 0) throw Error("Expected identifier");
        return Take();
    }

    internal SqlParser(string sql) => _tokens = new SqlLexer(sql).Tokenize();

    internal Statement Parse()
    {
        var statement = NextStatement();
        if (Current.Type != SqlTokenType.EOF) throw Error("Unexpected syntax or multiple statements");
        return statement;
    }

    internal Statement[] Script()
    {
        var statements = new List<Statement>();
        while (Current.Type != SqlTokenType.EOF) statements.Add(NextStatement());
        return statements.ToArray();
    }

    private Statement NextStatement()
    {
        var start = Current;
        Statement result;
        if (At("SELECT") || At("WITH")) result = ReadQuery();
        else if (Eat("SAVEPOINT")) result = new Savepoint(start, "SAVEPOINT", Name());
        else if (Eat("RELEASE")) { Eat("SAVEPOINT"); result = new Savepoint(start, "RELEASE", Name()); }
        else if (At("ROLLBACK") && Is(_tokens[_i+1], "TO"))
        {
            Take(); Take(); Eat("SAVEPOINT");
            result = new Savepoint(start, "RESTORE", Name());
        }
        else if (Eat("DROP"))
        {
            Expect("VIEW");
            result = new TemporaryView(start, Name(), null);
        }
        else if (At("CREATE") && (Is(_tokens[_i+1], "TEMP") || Is(_tokens[_i+1], "TEMPORARY")))
        {
            Take(); Take(); Expect("VIEW");
            var name = Name();
            Expect("AS");
            if (_tokens.Skip(_i).TakeWhile(t => t.Type != SqlTokenType.Semicolon).Any(t => t.Type == SqlTokenType.Parameter)) throw Error("View cannot capture parameters");
            result = new TemporaryView(start, name, ReadQuery());
        }
        else if (Eat("ALTER")) result = AlterTable(start);
        else if (Eat("CREATE")) result = Ddl(start);
        else if (At("INSERT") || At("CONTRIBUTE") || At("UPDATE") || At("DELETE")) result = Mutation();
        else result = BatchCommand();
        if (!Eat(";") && Current.Type != SqlTokenType.EOF) throw Error("Expected statement terminator");
        return result;
    }

    private T[] ListOf<T>(Func<T> parse)
    {
        var values = new List<T> { parse() };
        while (Eat(",")) values.Add(parse());
        return values.ToArray();
    }

    private int _nesting;

    private Select ReadQuery()
    {
        if (++_nesting > 16) throw Error("Query nesting exceeds 16 levels");
        Cte[] definitions = [];
        if (Eat("WITH"))
            definitions = ListOf(() =>
            {
                var name = Name();
                SqlToken[] names = [];
                if (Eat("(")) { names = ListOf(Name); Expect(")"); }
                Expect("AS"); Expect("(");
                var body = ReadQuery();
                Expect(")");
                return new Cte(name, body, names);
            });
        var first = Query();
        var terms = new List<SetTerm>();
        while (At("UNION") || At("EXCEPT") || At("INTERSECT"))
        {
            string op = Take().Value.ToUpperInvariant();
            if (op == "UNION" && Eat("ALL")) op += " ALL";
            else Eat("DISTINCT");
            terms.Add(new(op, Query()));
        }
        var sort = OrderBy();
        var limit = Eat("LIMIT") ? Expression() : null;
        var offset = Eat("OFFSET") ? Expression() : null;
        if (offset != null && !Eat("ROWS")) Eat("ROW");
        if (limit == null && Eat("FETCH"))
        {
            if (!Eat("FIRST")) Expect("NEXT");
            limit = Expression();
            if (!Eat("ROWS")) Expect("ROW");
            Expect("ONLY");
        }
        _nesting--;
        return first with { Ctes = definitions, Terms = terms.ToArray(), Order = sort, Limit = limit, Offset = offset };
    }

    private Sort[] OrderBy(int depth = 0)
    {
        if (!Eat("ORDER")) return [];
        Expect("BY");
        return ListOf(() =>
        {
            var expression = Expression(0, depth);
            bool desc = Eat("DESC");
            if (!desc) Eat("ASC");
            return new Sort(expression, desc);
        });
    }

    private Select Query()
    {
        var start = Current;
        Expect("SELECT");
        bool distinct = Eat("DISTINCT");
        if (!distinct) Eat("ALL");
        var columns = ListOf(() =>
        {
            var expr = Expression();
            bool alias = Eat("AS") || Identifier(Current) && !new[] { "FROM", "WHERE", "GROUP", "HAVING",
                "ORDER", "LIMIT", "OFFSET", "FETCH", "UNION", "EXCEPT", "INTERSECT", "JOIN", "INTO" }.Any(At);
            return new Projection(expr, alias ? Name().Value : null);
        });
        var from = Eat("FROM") ? Relation() : new Source(start, "", "UNIT", [], null, null);
        var joins = new List<Join>();
        while (At("LEFT") || At("INNER") || At("JOIN") || At("RIGHT") || At("FULL") || At("CROSS") || At(","))
        {
            if (joins.Count == 16) throw Error("Too many joins");
            bool comma = Eat(",");
            string kind = comma ? "CROSS" : At("JOIN") ? "INNER" : Take().Value.ToUpperInvariant();
            if (kind is "LEFT" or "RIGHT" or "FULL") Eat("OUTER");
            if (!comma) Expect("JOIN");
            var right = Relation();
            if (kind != "CROSS") Expect("ON");
            joins.Add(new(right, kind == "CROSS" ? null : Expression(), kind));
        }
        var filter = Eat("WHERE") ? Expression() : null;
        Expr[] groups = [];
        if (Eat("GROUP")) { Expect("BY"); groups = ListOf(() => Expression()); }
        var having = Eat("HAVING") ? Expression() : null;
        return new(start, distinct, columns, from, joins.ToArray(), filter, groups, having, [], null, null);
    }

    private Source Relation()
    {
        if (Eat("("))
        {
            var derived = ReadQuery();
            Expect(")");
            Eat("AS");
            var name = Name();
            return new(name, name.Value, "DERIVED", [], null, null, derived);
        }
        var table = Name();
        string mode = "TABLE";
        Expr[] args = [];
        if (Eat("("))
        {
            mode = table.Value.ToUpperInvariant();
            if (mode is not ("HISTORY" or "CHANGES")) throw new SqlException("Unknown table function", table);
            table = Name();
            Expect(",");
            args = ListOf(() => Expression());
            Expect(")");
            if (args.Length != (mode == "HISTORY" ? 1 : 2)) throw Error($"Wrong argument count for {mode}");
        }
        Expr? snapshot = null, revision = null;
        bool explicitGold = false;
        if (Eat("AT"))
        {
            if (mode == "CHANGES") throw Error("CHANGES already specifies both snapshots");
            if (Eat("REVISION"))
            {
                revision = Expression();
                if (At("AS") && Is(_tokens[_i + 1], "KNOWN"))
                {
                    Take(); Take(); Expect("AT"); Expect("SNAPSHOT");
                    if (Eat("GOLD")) explicitGold = true; else snapshot = Expression();
                }
            }
            else
            {
                Expect("SNAPSHOT");
                if (Eat("GOLD")) explicitGold = true; else snapshot = Expression();
            }
        }
        string alias = table.Value;
        if (Eat("AS")) alias = Name().Value;
        else if (Identifier(Current) && !new[] { "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "CROSS", "ON",
                     "WHERE", "GROUP", "HAVING", "ORDER", "LIMIT", "OFFSET", "UNION", "INTERSECT", "EXCEPT", "FETCH", "AT", "OUTER" }.Any(At))
            alias = Name().Value;
        return new(table, alias, mode, args, snapshot, revision, ExplicitGold: explicitGold);
    }

    private Statement AlterTable(SqlToken start)
    {
        Expect("TABLE");
        var table = Name();
        if (Eat("ADD"))
        {
            if (At("CONSTRAINT") || At("FOREIGN") || At("UNIQUE"))
            {
                var constraint = new Constraints();
                TableConstraint(constraint);
                return new ChangeRules(start, table, constraint);
            }
            Eat("COLUMN");
            var newName = Name();
            var type = Name();
            var resolution = Eat("RESOLVE") ? Name().Value : "LATEST";
            return new Alter(start, table, newName, "ADD", type, resolution);
        }
        bool rename = Eat("RENAME");
        if (!rename) Expect("ALTER");
        Eat("COLUMN");
        var column = Name();
        if (rename) { Expect("TO"); return new Alter(start, table, column, "RENAME", Name()); }
        if (Eat("TYPE")) return new Alter(start, table, column, "TYPE", Name());
        Eat("SET");
        if (Eat("DERIVED"))
        {
            var constraints = new Constraints();
            constraints.Formulas.Add(Formula(column));
            Eat("MATERIALIZED");
            return new ChangeRules(start, table, constraints);
        }
        Expect("RESOLVE");
        var resolver = Name();
        string? version = null;
        if (Eat("VERSION"))
        {
            if (Current.Type != SqlTokenType.StringLiteral) throw Error("Expected quoted resolver version");
            version = Take().Value;
        }
        return new Alter(start, table, column, "RESOLVE", resolver, version);
    }

    private int Size()
    {
        if (Current.Type != SqlTokenType.IntegerLiteral ||
            !int.TryParse(Current.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            throw Error("Expected size");
        Take();
        return n;
    }

    private Create Ddl(SqlToken start)
    {
        Expect("TABLE");
        bool ifMissing = Eat("IF");
        if (ifMissing) { Expect("NOT"); Expect("EXISTS"); }
        var table = Name();
        Expect("(");
        var constraints = new Constraints();
        var definitions = new List<Definition>();
        do
        {
            if (At("CONSTRAINT") || At("FOREIGN") || At("UNIQUE"))
            {
                TableConstraint(constraints);
                continue;
            }
            var name = Name();
            var type = Name().Value.ToUpperInvariant();
            if (type is "INTEGER" or "INT") type = "BIGINT";
            int width = 0, scale = 0;
            if (type is "VARCHAR" or "DECIMAL")
            {
                Expect("("); width = Size();
                if (type == "DECIMAL") { Expect(","); scale = Size(); }
                Expect(")");
            }
            bool primary = false, required = false, materialized = false, unique = false;
            Expr? defaultValue = null;
            string? resolver = null;
            while (true)
            {
                if (!primary && Eat("PRIMARY")) { Expect("KEY"); primary = true; }
                else if (!required && Eat("NOT")) { Expect("NULL"); required = true; }
                else if (resolver == null && Eat("RESOLVE")) resolver = Name().Value.ToUpperInvariant();
                else if (!unique && Eat("UNIQUE")) unique = true;
                else if (defaultValue == null && Eat("DEFAULT"))
                {
                    defaultValue = Expression(4);
                    if (defaultValue.Op is not ("LITERAL" or "U-" or "U+")) throw Error("Expected literal default");
                }
                else if (At("CONSTRAINT") || At("REFERENCES"))
                {
                    string? constraint = Eat("CONSTRAINT") ? Name().Value : null;
                    constraints.Links.Add(Reference(constraint, [name]));
                }
                else if (Eat("DERIVED")) constraints.Formulas.Add(Formula(name));
                else if (!materialized && Eat("MATERIALIZED")) materialized = true;
                else break;
            }
            definitions.Add(new(name, type, width, scale, resolver ?? "LATEST", primary, required, unique, defaultValue));
        } while (Eat(","));
        Expect(")");
        return new(start, table, definitions.ToArray(), ifMissing, constraints);
    }

    private Write Mutation()
    {
        var start = Take();
        var kind = start.Value.ToUpperInvariant();
        if (kind is "INSERT" or "CONTRIBUTE")
        {
            Expect("INTO");
            var target = Name();
            SqlToken[] columns = [];
            if (Eat("(")) { columns = ListOf(Name); Expect(")"); }
            if (kind == "INSERT" && (At("SELECT") || At("WITH")))
                return new(start, kind, target, columns, [], null, Rows: ReadQuery());
            Expect("VALUES");
            var tuples = ListOf(() =>
            {
                Expect("("); var row = ListOf(() => Expression()); Expect(")");
                return row;
            });
            if (kind == "CONTRIBUTE" && tuples.Length != 1) throw Error("Expected one contribution tuple");
            var values = tuples[0];
            Expr? sourceKey = null;
            if (kind == "CONTRIBUTE" && Eat("SOURCE")) { Expect("KEY"); sourceKey = Expression(); }
            return new(start, kind, target, columns, values, null, sourceKey, tuples);
        }
        if (kind == "DELETE") Expect("FROM");
        var table = Name();
        var names = new List<SqlToken>();
        var expressions = new List<Expr>();
        if (kind == "UPDATE")
        {
            Expect("SET");
            do { names.Add(Name()); Expect("="); expressions.Add(Expression()); } while (Eat(","));
        }
        return new(start, kind, table, names.ToArray(), expressions.ToArray(), Eat("WHERE") ? Expression() : null);
    }

    private Control BatchCommand()
    {
        var start = Current;
        if ((At("BEGIN") || At("COMMIT") || At("ROLLBACK")) && !Is(_tokens[_i + 1], "BATCH"))
        {
            Take();
            Eat("TRANSACTION");
            return new(start, "TX_" + start.Value.ToUpperInvariant(), []);
        }
        if (Eat("BEGIN"))
        {
            Expect("BATCH");
            var name = Expression();
            Expect("FOR"); Expect("BUSINESS_DATE");
            var key = Expression();
            Expect("MODE"); Expect("REPLACE");
            var args = new List<Expr> { name, key };
            if (Eat("IDEMPOTENCY")) { Expect("KEY"); args.Add(Expression()); }
            return new(start, "BEGIN", args.ToArray());
        }
        if (Eat("COMMIT") || Eat("ROLLBACK"))
        {
            Expect("BATCH");
            return new(start, start.Value.ToUpperInvariant(), []);
        }
        if (Eat("VALIDATE") || Eat("PROMOTE") || Eat("REJECT"))
        {
            Expect("ATTEMPT");
            var id = Expression();
            if (Is(start, "PROMOTE")) { Expect("TO"); Expect("GOLD"); }
            if (Is(start, "REJECT")) { Expect("REASON"); return new(start, "REJECT", [id, Expression()]); }
            return new(start, start.Value.ToUpperInvariant(), [id]);
        }
        throw Error("Expected a supported SQL statement");
    }

    private Expr Expression(int min = 0, int depth = 0)
    {
        if (depth > 64) throw Error("Expression is too deep");
        var token = Current;
        Expr left;
        if (Eat("("))
        {
            left = At("SELECT") || At("WITH") ? new(token, "SCALAR", []) { Subquery = ReadQuery() } :
                Expression(0, depth + 1);
            Expect(")");
        }
        else if (Eat("EXISTS"))
        {
            Expect("(");
            left = new(token, "EXISTS", []) { Subquery = ReadQuery() };
            Expect(")");
        }
        else if (Eat("CASE"))
        {
            var basis = At("WHEN") ? null : Expression(0, depth + 1);
            var branches = new List<Expr>();
            do
            {
                Expect("WHEN");
                var condition = Expression(0, depth + 1);
                branches.Add(basis == null ? condition : new(token, "=", [basis, condition]));
                Expect("THEN");
                branches.Add(Expression(0, depth + 1));
            } while (At("WHEN"));
            if (Eat("ELSE")) branches.Add(Expression(0, depth + 1));
            Expect("END");
            left = new(token, "CASE", branches.ToArray());
        }
        else if (Eat("NOT")) left = new(token, "NOT", [Expression(3, depth + 1)]);
        else if (Eat("-") || Eat("+")) left = new(token, "U" + token.Value, [Expression(6, depth + 1)]);
        else if (Eat("*")) left = new(token, "*ALL", []);
        else if (Eat("NULL") || Eat("TRUE") || Eat("FALSE") || token.Type is SqlTokenType.StringLiteral
                 or SqlTokenType.IntegerLiteral or SqlTokenType.DecimalLiteral or SqlTokenType.Parameter)
        {
            if (Current == token) Take();
            left = new(token, "LITERAL", []);
        }
        else
        {
            var first = Name();
            if (Eat("("))
            {
                var function = first.Value.ToUpperInvariant();
                bool distinct = Eat("DISTINCT");
                var args = new List<Expr>();
                if (!At(")")) args.Add(Expression(0, depth + 1));
                if (function == "CAST")
                {
                    Expect("AS");
                    function = "CAST_" + Name().Value.ToUpperInvariant();
                    first = first with { Value = function };
                }
                while (Eat(","))
                {
                    if (function is "VALUE_AT" or "CONTRIBUTION_AT")
                    {
                        if (args.Count == 1) Expect("REVISION");
                        else if (args.Count == 2) { if (!Eat("CORRECTION")) Expect("AMENDMENT"); }
                        else Expect("ORDINAL");
                        Expect("=>");
                    }
                    args.Add(Expression(0, depth + 1));
                }
                Expect(")");
                left = new(first, "CALL", args.ToArray(), distinct ? "DISTINCT" : null);
                if (Eat("OVER"))
                {
                    Expect("(");
                    Expr[] partition = [];
                    if (Eat("PARTITION")) { Expect("BY"); partition = ListOf(() => Expression(0, depth + 1)); }
                    var order = OrderBy(depth + 1);
                    int? preceding = null;
                    if (Eat("ROWS"))
                    {
                        bool between = Eat("BETWEEN");
                        preceding = Eat("UNBOUNDED") ? int.MaxValue : Size();
                        Expect("PRECEDING");
                        if (between) { Expect("AND"); Expect("CURRENT"); Expect("ROW"); }
                    }
                    Expect(")");
                    left = left with { Window = new(partition, order, preceding) };
                }
            }
            else if (Eat("."))
            {
                var second = Current;
                left = Eat("*") ? new(second, "*ALL", [], first.Value) : new(Name(), "COLUMN", [], first.Value);
            }
            else left = new(first, "COLUMN", []);
        }

        while (true)
        {
            var op = Current;
            var text = op.Value.ToUpperInvariant();
            int power = text switch
            {
                "OR" => 1, "AND" => 2, "=" or "<>" or "!=" or "<" or ">" or "<=" or ">=" or "IS" or "IN" or "BETWEEN" or "LIKE" or "NOT" => 3,
                "+" or "-" or "||" => 4, "*" or "/" or "%" => 5, _ => -1
            };
            if (power < min || !At(text)) break;
            Take();
            bool negate = text == "NOT";
            if (negate)
            {
                if (!(At("LIKE") || At("IN") || At("BETWEEN"))) throw Error("Expected LIKE, IN or BETWEEN");
                text = Take().Value.ToUpperInvariant();
            }
            if (text == "IN")
            {
                Expect("(");
                if (At("SELECT") || At("WITH")) left = new(op, text, [left]) { Subquery = ReadQuery() };
                else left = new(op, text, [left, .. ListOf(() => Expression(0, depth + 1))]);
                Expect(")");
            }
            else if (text == "BETWEEN")
            {
                var lower = Expression(4, depth + 1);
                Expect("AND");
                left = new(op, text, [left, lower, Expression(4, depth + 1)]);
            }
            else if (text == "IS")
            {
                bool negated = Eat("NOT");
                Expect("NULL");
                left = new(op, negated ? "IS NOT NULL" : "IS NULL", [left]);
            }
            else left = new(op, text, [left, Expression(power + 1, depth + 1)]);
            if (negate) left = new(op, "NOT", [left]);
            if (left.Depth > 96) throw Error("Expression is too deep");
        }
        return left;
    }
}
