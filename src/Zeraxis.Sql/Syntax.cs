namespace Zeraxis.Sql;

internal abstract record Statement(SqlToken Start);
internal sealed record Expr(SqlToken Token, string Op, Expr[] Args, string? Qualifier = null)
{
    internal Select? Subquery { get; init; }
    internal Window? Window { get; init; }
    internal int Depth { get; } = 1 + (Args.Length == 0 ? 0 : Args.Max(a => a.Depth));
}
internal record Source(SqlToken Table, string Alias, string Mode, Expr[] Arguments, Expr? Snapshot, Expr? Revision, Select? Derived = null, bool ExplicitGold = false);
internal record Projection(Expr Expression, string? Alias);
internal record Join(Source Source, Expr? Predicate, string Kind);
internal record Window(Expr[] Partition, Sort[] Order, int? Preceding);
internal record Cte(SqlToken Name, Select Query, SqlToken[] Names);
internal record SetTerm(string Operation, Select Query);
internal record Sort(Expr Expression, bool Descending);
internal record Select(SqlToken Start, bool Distinct, Projection[] Columns, Source Source, Join[] Joins,
    Expr? Where, Expr[] Group, Expr? Having, Sort[] Order, Expr? Limit, Expr? Offset) : Statement(Start)
{
    internal Cte[] Ctes { get; init; } = [];
    internal SetTerm[] Terms { get; init; } = [];
}
internal record Definition(SqlToken Name, string Type, int Width, int Scale, string Resolver, bool Primary, bool Required, bool Unique, Expr? Default);
internal record Create(SqlToken Start, SqlToken Table, Definition[] Columns, bool IfMissing, Constraints Rules) : Statement(Start);
internal record ChangeRules(SqlToken Start, SqlToken Table, Constraints Rules) : Statement(Start);
internal sealed class Constraints
{
    internal List<(string? Name, SqlToken[] Columns)> Keys { get; } = [];
    internal List<ReferenceSpec> Links { get; } = [];
    internal List<FormulaSpec> Formulas { get; } = [];
}
internal record ReferenceSpec(string? Name, SqlToken[] Columns, SqlToken Target, SqlToken[] References,
    string Policy, SqlToken? AsOf, SqlToken? From, SqlToken? Until);
internal record FormulaSpec(SqlToken Output, Expr Body, string? Via, int? Version);
internal record Write(SqlToken Start, string Kind, SqlToken Table, SqlToken[] Columns, Expr[] Values,
    Expr? Predicate, Expr? SourceKey = null, Expr[][]? Tuples = null, Select? Rows = null) : Statement(Start);
internal record Alter(SqlToken Start, SqlToken Table, SqlToken Column, string Action, SqlToken Argument,
    string? Version = null) : Statement(Start);
internal record Savepoint(SqlToken Start, string Action, SqlToken Name) : Statement(Start);
internal record TemporaryView(SqlToken Start, SqlToken Name, Select? Body) : Statement(Start);
internal record Control(SqlToken Start, string Kind, Expr[] Args) : Statement(Start);
