using System.Collections.Immutable;
using System.Data;
using Zeraxis.Core;
using Zeraxis.Engine;

namespace Zeraxis.Sql;

internal sealed partial class SqlParser
{
    private SqlToken[] KeyList()
    {
        Expect("(");
        var fields = ListOf(Name);
        Expect(")");
        return fields;
    }

    private void TableConstraint(Constraints rules)
    {
        string? constraint = Eat("CONSTRAINT") ? Name().Value : null;
        if (Eat("UNIQUE")) rules.Keys.Add((constraint, KeyList()));
        else
        {
            Expect("FOREIGN"); Expect("KEY");
            rules.Links.Add(Reference(constraint, KeyList()));
        }
    }

    private ReferenceSpec Reference(string? name, SqlToken[] columns)
    {
        Expect("REFERENCES");
        var target = Name();
        var references = KeyList();
        string policy = "SNAPSHOT";
        SqlToken? date = null, from = null, until = null;
        if (Eat("RELATION"))
        {
            Expect("RESOLVE");
            policy = Name().Value.ToUpperInvariant();
            if (policy == "BUSINESS_TIME")
            {
                Expect("("); date = Name(); Expect(","); from = Name(); Expect(","); until = Name(); Expect(")");
            }
        }
        while (Eat("ON"))
        {
            if (!Eat("UPDATE")) Expect("DELETE");
            Expect("RESTRICT");
        }
        return new(name, columns, target, references, policy, date, from, until);
    }

    private FormulaSpec Formula(SqlToken output)
    {
        Expect("FROM");
        var body = Expression();
        string? via = Eat("VIA") ? Name().Value : null;
        int? version = Eat("VERSION") ? Size() : null;
        return new(output, body, via, version);
    }
}

internal sealed partial class Plan
{
    internal DataTable ApplyRules(ChangeRules command)
    {
        var table = TableAt(pin, command.Table);
        var graph = Rules(command.Rules, command.Table with { Value = table.Name });
        return db.OnBase(pin, () =>
        {
            db.ConfigureRelations(graph.Keys, graph.Foreign, graph.Formulas);
            return Receipt("ALTERED");
        });
    }

    private RelationCatalog Rules(Constraints rules, SqlToken owner, Definition[]? creating = null)
    {
        string table = owner.Value;
        string Field(string source, SqlToken token)
        {
            if (source == table && creating != null)
                return creating.SingleOrDefault(c => Names.Equals(c.Name.Value, token.Value))?.Name.Value
                    ?? throw new SqlException("Unknown column", token);
            var relation = pin.Tables[source];
            return Names.Equals(KeyName(relation), token.Value) ? KeyName(relation) :
                FindColumn(relation, token.Value, token).Name;
        }
        string CanonicalName(string? name, string prefix, IEnumerable<string> fields) =>
            name ?? $"{prefix}_{table}_{string.Join("_", fields)}";
        var keys = rules.Keys.Select(k =>
        {
            var columns = k.Columns.Select(c => Field(table, c)).ToImmutableArray();
            return new UniqueKey(CanonicalName(k.Name, "UQ", columns), table, columns);
        }).ToImmutableArray();
        var links = rules.Links.Select(f =>
        {
            var target = Names.Equals(f.Target.Value, table) ? table : TableAt(pin, f.Target).Name;
            var columns = f.Columns.Select(c => Field(table, c)).ToImmutableArray();
            var policy = f.Policy switch
            {
                "SNAPSHOT" => RelationPolicy.Snapshot, "PINNED" => RelationPolicy.Pinned,
                "BUSINESS_TIME" => RelationPolicy.BusinessTime, "GOLD" => RelationPolicy.Gold,
                _ => throw new SqlException("Unknown relationship policy", f.Target)
            };
            return new ForeignKey(CanonicalName(f.Name, "FK", columns), table, columns, target,
                [.. f.References.Select(t => Field(target, t))], policy,
                f.AsOf == null ? null : Field(table, f.AsOf), f.From == null ? null : Field(target, f.From),
                f.Until == null ? null : Field(target, f.Until));
        }).ToImmutableArray();
        var formulas = rules.Formulas.Select(spec =>
        {
            var body = spec.Body;
            var output = Field(table, spec.Output);
            int version = spec.Version ?? checked((pin.Derivations.SingleOrDefault(
                d => d.Table == table && d.Column == output)?.Version ?? 0) + 1);
            if (body.Op is "+" or "-" or "*")
            {
                Require(spec.Via == null && body.Args.All(e => e.Op == "COLUMN" &&
                    (e.Qualifier == null || Names.Equals(e.Qualifier, table))), body.Token, "Expected local operands");
                return new Derivation(table, output, body.Op switch
                {
                    "+" => Calculation.Add, "-" => Calculation.Subtract, _ => Calculation.Multiply
                }, Field(table, body.Args[0].Token), Right: Field(table, body.Args[1].Token), Version: version);
            }
            Require(body.Op == "CALL" && body.Window == null && body.Qualifier == null &&
                body.Args.Length == 1 && body.Args[0].Op == "COLUMN", body.Token, "Expected aggregate or LOOKUP");
            var op = body.Token.Value.ToUpperInvariant() switch
            {
                "SUM" => Calculation.Sum, "COUNT" => Calculation.Count,
                "MIN" => Calculation.Min, "MAX" => Calculation.Max, "LOOKUP" => Calculation.Lookup,
                _ => throw new SqlException("Unsupported derivation", body.Token)
            };
            bool lookup = op == Calculation.Lookup;
            var arg = body.Args[0];
            var paths = pin.ForeignKeys.Concat(links).Where(f => (lookup ? f.Source : f.Target) == table &&
                (arg.Qualifier == null || Names.Equals(arg.Qualifier, lookup ? f.Target : f.Source)) &&
                (spec.Via == null || Names.Equals(spec.Via, f.Name))).ToArray();
            Require(paths.Length == 1, body.Token, "Expected one declared relationship. Disambiguate with VIA");
            var path = paths[0];
            return new Derivation(table, output, op, Field(lookup ? path.Target : path.Source, arg.Token),
                path.Name, Version: version);
        }).ToImmutableArray();
        return new(keys, links, formulas);
    }

    private Bound RelatedValue(Expr expr, Field[] fields)
    {
        Require(expr.Args.Length is 2 or 3 && expr.Args[0].Op == "COLUMN", expr.Token,
            "Expected RELATED_VALUE(foreign_key_column, 'target_column' [, 'constraint'])");
        var field = fields[Lookup(fields, expr.Args[0])];
        var origin = field.Origin ?? throw new SqlException("Expected a stored column", expr.Token);
        var name = expr.Args.Length == 3 ? Constant<string>(expr.Args[2]) : null;
        var paths = origin.View.ForeignKeys.Where(f => f.Source == origin.Table.Name &&
            f.Columns.Contains(origin.Column.Name) && (name == null || Names.Equals(f.Name, name))).ToArray();
        Require(paths.Length == 1, expr.Token, "Missing or ambiguous relationship");
        var link = paths[0];
        var gold = db.TransactionBase ?? pin;
        var table = (link.Policy == RelationPolicy.Gold ? gold : origin.View).Tables[link.Target];
        var output = FindColumn(table, Constant<string>(expr.Args[1]), expr.Token);
        int identity = Array.FindIndex(fields, f => f.Alias == field.Alias && f.Hidden && f.Name == "SYSTEM_GTRI");
        return new(ColumnType(table, output), ctx =>
        {
            if (ctx.Row[identity] is not ulong raw) return null;
            var endpoint = origin.View.Related(new Gtri(raw), link.Name, origin.Cutoff,
                origin.View == pin ? pin : gold);
            if (endpoint == null) return null;
            var target = endpoint.Snapshot.Tables[link.Target];
            var definition = target.Columns.Values.SingleOrDefault(c => c.Id == output.Id);
            if (definition == null) return null;
            Require(ColumnType(target, definition) == ColumnType(table, output), expr.Token, "Pinned endpoint type changed");
            return Project(target, definition, endpoint.Read(definition.Name).Value);
        }, [identity]);
    }
}
