using System.Collections.Immutable;
using Zeraxis.Core;

namespace Zeraxis.Engine;

public enum RelationPolicy { Snapshot, Gold, Pinned, BusinessTime }
public enum Calculation { Sum, Count, Min, Max, Lookup, Add, Subtract, Multiply }

public sealed record UniqueKey(string Name, string Table, ImmutableArray<string> Columns);
public sealed record ForeignKey(string Name, string Source, ImmutableArray<string> Columns,
    string Target, ImmutableArray<string> References, RelationPolicy Policy = RelationPolicy.Snapshot,
    string? AsOf = null, string? ValidFrom = null, string? ValidTo = null);
public sealed record Derivation(string Table, string Column, Calculation Operation, string Input,
    string? Relation = null, string? Right = null, int Version = 1);
public sealed record Relationship(string Name, Gtri Source, Gtri Target, GoldSnapshotId BoundAt);
public sealed record Endpoint(Gtri Record, GoldSnapshot Snapshot, RevisionId? Cutoff)
{
    public GoldValue Read(string column) => Cutoff is { } z
        ? Snapshot.ReadAt(Record, column, z) : Snapshot.Read(Record, column);
}
public sealed record DerivedValue(GoldValue Gold, int Version, GoldSnapshotId InputSnapshot);
public sealed record Dependency(Gtri Record, string Column, GoldSnapshotId Snapshot);

internal sealed record RelationCatalog(ImmutableArray<UniqueKey> Keys, ImmutableArray<ForeignKey> Foreign,
    ImmutableArray<Derivation> Formulas)
{
    internal static readonly RelationCatalog Empty = new([], [], []);
    internal bool Active => !Keys.IsEmpty || !Foreign.IsEmpty || !Formulas.IsEmpty;
    internal ForeignKey Link(string name) => Foreign.SingleOrDefault(f => f.Name == name)
        ?? throw new ArgumentException($"Unknown relationship {name}.");

    internal string InputTable(Derivation d)
    {
        if (d.Relation == null) return d.Table;
        var f = Link(d.Relation);
        return d.Operation == Calculation.Lookup ? f.Target : f.Source;
    }

    internal RelationCatalog Rename(string table, string old, string name)
    {
        if (old == name) return this;
        string Map(string owner, string field) => owner == table && field == old ? name : field;
        string? Maybe(string owner, string? field) => field == null ? null : Map(owner, field);
        return new(
            [.. Keys.Select(k => k with { Columns = [.. k.Columns.Select(c => Map(k.Table, c))] })],
            [.. Foreign.Select(f => f with
            {
                Columns = [.. f.Columns.Select(c => Map(f.Source, c))],
                References = [.. f.References.Select(c => Map(f.Target, c))],
                AsOf = Maybe(f.Source, f.AsOf), ValidFrom = Maybe(f.Target, f.ValidFrom), ValidTo = Maybe(f.Target, f.ValidTo)
            })],
            [.. Formulas.Select(d => d with
            {
                Column = Map(d.Table, d.Column), Input = Map(InputTable(d), d.Input), Right = Maybe(d.Table, d.Right)
            })]);
    }

    internal RelationCatalog Bind(GoldSnapshot view)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var outputs = new Dictionary<(string, string), Derivation>();
        foreach (var d in Formulas)
        {
            if (!outputs.TryAdd((d.Table, d.Column), d) || d.Version <= 0 || !Enum.IsDefined(d.Operation))
                throw new ArgumentException("Invalid or duplicate derivation.");
        }
        void Constraint(string name)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            if (!names.Add(name)) throw new ArgumentException($"Duplicate constraint {name}.");
        }
        (ValueKind Kind, int Scale) Field(string table, string name, bool primary = false)
        {
            var t = view.Tables[table];
            if (primary && name == (t.Rules?.KeyName ?? "SYSTEM_KEY"))
                return (t.Rules?.KeyKind ?? ValueKind.Text, 0);
            var c = t.Columns[name];
            if (outputs.ContainsKey((table, name)) || c.Resolver != Resolution.Latest)
                throw new ArgumentException($"Key field {table}.{name} must be a stored LATEST value.");
            return (c.Kind, t.Rules?.Columns[name].Scale ?? 0);
        }
        static void CheckList(ImmutableArray<string> fields)
        {
            if (fields.IsDefaultOrEmpty || fields.Length > 32 || fields.Distinct().Count() != fields.Length)
                throw new ArgumentException("Expected 1 to 32 distinct key columns.");
        }
        foreach (var k in Keys)
        {
            Constraint(k.Name);
            CheckList(k.Columns);
            foreach (var c in k.Columns) Field(k.Table, c);
        }
        foreach (var f in Foreign)
        {
            Constraint(f.Name);
            CheckList(f.Columns);
            CheckList(f.References);
            if (f.Columns.Length != f.References.Length || !Enum.IsDefined(f.Policy))
                throw new ArgumentException("Invalid foreign key width or policy.");
            for (int i = 0; i < f.Columns.Length; i++)
                if (Field(f.Source, f.Columns[i]) != Field(f.Target, f.References[i], true))
                    throw new ArgumentException($"Incompatible key types for {f.Name}.");
            var target = view.Tables[f.Target];
            if (f.Policy == RelationPolicy.BusinessTime)
            {
                if (f.AsOf == null || f.ValidFrom == null || f.ValidTo == null ||
                    Field(f.Source, f.AsOf) != (ValueKind.Int64, 0) ||
                    Field(f.Target, f.ValidFrom) != (ValueKind.Int64, 0) ||
                    Field(f.Target, f.ValidTo) != (ValueKind.Int64, 0))
                    throw new ArgumentException("BUSINESS_TIME requires integer date and interval columns.");
            }
            else
            {
                if (f.AsOf != null || f.ValidFrom != null || f.ValidTo != null)
                    throw new ArgumentException("Interval columns require BUSINESS_TIME.");
                var first = f.References[0];
                bool unique = f.References.Length == 1 && (first == (target.Rules?.KeyName ?? "SYSTEM_KEY")
                    || target.Rules?.Columns.GetValueOrDefault(first)?.Unique == true);
                if (!unique && !Keys.Any(k => k.Table == f.Target && k.Columns.SequenceEqual(f.References)))
                    throw new ArgumentException($"Foreign key {f.Name} requires a primary or unique target.");
            }
        }

        var sorted = ImmutableArray.CreateBuilder<Derivation>();
        var visiting = new HashSet<Derivation>();
        var done = new HashSet<Derivation>();
        void Visit(Derivation d)
        {
            if (done.Contains(d)) return;
            if (!visiting.Add(d) || visiting.Count > 128)
                throw new ArgumentException("Derived dependency cycle or excessive depth.");
            var table = view.Tables[d.Table];
            var output = table.Columns[d.Column];
            var rule = table.Rules?.Columns[d.Column];
            if (output.Resolver != Resolution.Latest || rule?.HasDefault == true ||
                view.Rows.Values.Any(row => row.Table == d.Table && row.Cells.ContainsKey(output.Id)))
                throw new ArgumentException("Derived output must be an unused LATEST column without a default.");
            var inputTable = InputTable(d);
            var input = view.Tables[inputTable].Columns[d.Input];
            var scale = view.Tables[inputTable].Rules?.Columns[d.Input].Scale ?? 0;
            var resultScale = rule?.Scale ?? 0;
            if (outputs.TryGetValue((inputTable, d.Input), out var dependency)) Visit(dependency);
            if (d.Operation is Calculation.Add or Calculation.Subtract or Calculation.Multiply)
            {
                if (d.Right == null || d.Relation != null) throw new ArgumentException("Expected two local operands.");
                var right = table.Columns[d.Right];
                if (outputs.TryGetValue((d.Table, d.Right), out var other)) Visit(other);
                int rightScale = table.Rules?.Columns[d.Right].Scale ?? 0;
                if (right.ResultType != typeof(long) || (d.Operation == Calculation.Multiply ?
                    scale + rightScale != resultScale : scale != resultScale || rightScale != scale))
                    throw new ArgumentException("Incompatible arithmetic scales.");
            }
            else
            {
                if (d.Relation == null || d.Right != null) throw new ArgumentException("Relationship required.");
                var link = Link(d.Relation);
                if ((d.Operation == Calculation.Lookup ? link.Source : link.Target) != d.Table)
                    throw new ArgumentException("Wrong relationship direction.");
                if ((d.Operation == Calculation.Count ? 0 : scale) != resultScale)
                    throw new ArgumentException("Incompatible result scale.");
            }
            if (d.Operation == Calculation.Lookup ? input.ResultType != output.ResultType :
                output.ResultType != typeof(long) || d.Operation != Calculation.Count && input.ResultType != typeof(long))
                throw new ArgumentException("Incompatible derived types.");
            visiting.Remove(d);
            done.Add(d);
            sorted.Add(d);
        }
        foreach (var d in Formulas) Visit(d);
        return this with { Formulas = sorted.ToImmutable() };
    }
}

public partial class InMemoryEngine
{
    public void AddForeignKey(ForeignKey key) => ConfigureRelations([], [key], []);
    public void DefineDerived(params Derivation[] definitions) => ConfigureRelations([], [], [.. definitions]);

    public void ConfigureRelations(ImmutableArray<UniqueKey> unique, ImmutableArray<ForeignKey> foreign,
        ImmutableArray<Derivation> derived)
    {
        lock (_gate)
        {
            CheckWriter();
            if (unique.IsEmpty && foreign.IsEmpty && derived.IsEmpty) throw new ArgumentException("Empty change.");
            var view = Current;
            var catalog = ExtendCatalog(view, unique, foreign, derived);
            var next = new GoldSnapshot(view, catalog: catalog);
            next.RefreshRelations();
            _snapshots.Add(next);
            Persist();
        }
    }

    private RelationCatalog ExtendCatalog(GoldSnapshot basis, ImmutableArray<UniqueKey> keys,
        ImmutableArray<ForeignKey> foreign, ImmutableArray<Derivation> derived)
    {
        var original = basis.Catalog;
        var formulas = original.Formulas.ToList();
        var updated = new HashSet<(string, string)>();
        foreach (var d in derived)
        {
            if (!updated.Add((d.Table, d.Column)) ||
                _grants.Values.Any(set => set.Any(t => t.Table == d.Table && t.Column == d.Column)))
                throw new ArgumentException("Duplicate output or granted ETL target.");
            int index = formulas.FindIndex(x => x.Table == d.Table && x.Column == d.Column);
            if (index < 0) formulas.Add(d);
            else
            {
                if (d.Version <= formulas[index].Version) throw new ArgumentException("Increment the definition version.");
                formulas[index] = d;
            }
        }
        return new RelationCatalog(original.Keys.AddRange(keys), original.Foreign.AddRange(foreign),
            [.. formulas]).Bind(basis);
    }
}
