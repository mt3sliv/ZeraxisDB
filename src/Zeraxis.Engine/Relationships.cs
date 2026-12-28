using System.Collections;
using System.Collections.Immutable;
using System.Globalization;
using Zeraxis.Core;

namespace Zeraxis.Engine;

internal sealed record RelationRoot(
    ImmutableDictionary<(string Name, Gtri Source), Relationship> Forward,
    ImmutableDictionary<(string Name, Gtri Target), ImmutableArray<Gtri>> Reverse,
    ImmutableDictionary<(string Name, Gtri Source, string Stamp), Relationship> Bindings,
    ImmutableDictionary<(Gtri Record, string Column), DerivedValue> Values)
{
    internal static RelationRoot Empty = new(ImmutableDictionary<(string, Gtri), Relationship>.Empty,
        ImmutableDictionary<(string, Gtri), ImmutableArray<Gtri>>.Empty,
        ImmutableDictionary<(string, Gtri, string), Relationship>.Empty,
        ImmutableDictionary<(Gtri, string), DerivedValue>.Empty);

    internal ImmutableArray<Gtri> Sources(string name, Gtri target) =>
        Reverse.TryGetValue((name, target), out var result) ? result : [];
}

public sealed partial class GoldSnapshot
{
    internal RelationCatalog Catalog { get; }
    internal RelationRoot Root { get; private set; }
    public ImmutableArray<ForeignKey> ForeignKeys => Catalog.Foreign;
    public ImmutableArray<UniqueKey> UniqueKeys => Catalog.Keys;
    public ImmutableArray<Derivation> Derivations => Catalog.Formulas;
    public IEnumerable<Relationship> Relationships => Root.Forward.Values;
    public bool IsDerived(string table, string column) => Derivations.Any(d => d.Table == table && d.Column == column);
    public int RefreshedValues { get; private set; }

    internal void RefreshRelations()
    {
        if (!Catalog.Active) return;
        var links = Index(null);
        Root = Calculate(links, null, false, out int refreshed);
        RefreshedValues = refreshed;
    }

    internal GoldSnapshot Ancestor(GoldSnapshotId target)
    {
        var view = this;
        while (view.Id.Value > target.Value && view.Parent != null) view = view.Parent;
        return view.Id == target ? view : throw new ArgumentException("Snapshot is not an ancestor.");
    }

    public Endpoint? Related(Gtri source, string relation, RevisionId? cutoff = null, GoldSnapshot? gold = null)
    {
        var key = Catalog.Link(relation);
        if (TableOf(source) != key.Source) throw new ArgumentException("Incorrect source table.");
        var graph = cutoff == null ? Root : Index(cutoff);
        if (!graph.Forward.TryGetValue((relation, source), out var link)) return null;
        if (key.Policy == RelationPolicy.Pinned) return new(link.Target, Ancestor(link.BoundAt), null);
        if (key.Policy == RelationPolicy.Gold)
        {
            var current = gold ?? this;
            if (!ReferenceEquals(current.Ancestor(Id), this)) throw new ArgumentException("Unrelated gold snapshot.");
            return current.KeyOf(link.Target) == null ? null : new(link.Target, current, null);
        }
        return new(link.Target, this, cutoff);
    }

    public ImmutableArray<Gtri> Referencing(Gtri target, string relation, RevisionId? cutoff = null)
    {
        if (TableOf(target) != Catalog.Link(relation).Target) throw new ArgumentException("Incorrect target table.");
        return (cutoff == null ? Root : Index(cutoff)).Sources(relation, target);
    }

    private sealed class TupleComparer : IEqualityComparer<object[]>
    {
        public bool Equals(object[]? x, object[]? y) => StructuralComparisons.StructuralEqualityComparer.Equals(x, y);
        public int GetHashCode(object[] obj) => StructuralComparisons.StructuralEqualityComparer.GetHashCode(obj);
    }

    private IEnumerable<Gtri> Live(string table, RevisionId? cutoff)
    {
        long z = cutoff?.Value ?? long.MaxValue;
        foreach (var (id, row) in Rows)
            if (row.Table == table && row.Created <= z && !(row.Deleted <= z)) yield return id;
    }

    private object? Stored(Gtri id, string name, RevisionId? cutoff)
    {
        var table = Tables[Rows[id].Table];
        if (name == (table.Rules?.KeyName ?? "SYSTEM_KEY"))
        {
            var key = cutoff is { } z ? KeyAt(id, z) : KeyOf(id);
            return key != null && table.Rules?.KeyKind == ValueKind.Int64
                ? long.Parse(key, CultureInfo.InvariantCulture) : key;
        }
        return cutoff is { } at ? ReadAt(id, name, at).Value : Read(id, name).Value;
    }

    private object[]? Tuple(Gtri id, ImmutableArray<string> names, RevisionId? cutoff)
    {
        var parts = new object[names.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (Stored(id, names[i], cutoff) is not { } value) return null;
            parts[i] = value;
        }
        return parts;
    }

    // A business key is only used when binding a new input. A retraction
    // exposing an old coordinate must recover its original identity and pin.
    private string Stamp(Gtri id, ForeignKey key, RevisionId? cutoff)
    {
        var columns = Tables[key.Source].Columns;
        var fields = key.AsOf == null ? key.Columns : key.Columns.Add(key.AsOf);
        return string.Join("/", fields.Select(name =>
        {
            var history = Rows[id].Cells[columns[name].Id].History;
            var input = history.Reverse().First(x => x.Value.IsPresent &&
                (!cutoff.HasValue || x.Key.Z <= cutoff.Value.Value)).Value;
            return FormattableString.Invariant($"{input.Revision.Value}.{input.Amendment.Value}.{input.Ordinal}");
        }));
    }

    private RelationRoot Index(RevisionId? cutoff)
    {
        if (cutoff is { } z && !Heads.ContainsKey(z.Value)) throw new ArgumentOutOfRangeException(nameof(cutoff));
        var comparer = new TupleComparer();
        if (cutoff == null)
        foreach (var key in UniqueKeys)
        {
            var unique = new HashSet<object[]>(comparer);
            foreach (var id in Live(key.Table, null))
                if (Tuple(id, key.Columns, null) is { } values && !unique.Add(values))
                    throw new InvalidOperationException($"Duplicate key for {key.Name}.");
        }

        var forward = RelationRoot.Empty.Forward.ToBuilder();
        var reverse = new Dictionary<(string, Gtri), List<Gtri>>();
        var bindings = Root.Bindings.ToBuilder();
        foreach (var f in ForeignKeys)
        {
            var targets = new Dictionary<object[], List<(Gtri Id, long Start, long? End)>>(comparer);
            foreach (var id in Live(f.Target, cutoff))
            {
                var tuple = Tuple(id, f.References, cutoff);
                if (tuple == null) continue;
                if (!targets.TryGetValue(tuple, out var range)) targets.Add(tuple, range = []);
                long start = long.MinValue;
                long? end = null;
                if (f.Policy == RelationPolicy.BusinessTime)
                {
                    if (Stored(id, f.ValidFrom!, cutoff) is not long at)
                    {
                        if (cutoff != null) continue;
                        throw new InvalidOperationException($"Missing interval start for {f.Name}.");
                    }
                    start = at;
                    end = (long?)Stored(id, f.ValidTo!, cutoff);
                    if (end <= start) throw new InvalidOperationException($"Invalid interval for {f.Name}.");
                }
                range.Add((id, start, end));
            }
            foreach (var range in targets.Values)
            {
                range.Sort((a,b) => a.Start.CompareTo(b.Start));
                for (int i = 1; i < range.Count; i++)
                    if (range[i-1].End is not { } end || end > range[i].Start)
                        throw new InvalidOperationException($"Ambiguous target or overlapping interval for {f.Name}.");
            }
            foreach (var id in Live(f.Source, cutoff))
            {
                var tuple = Tuple(id, f.Columns, cutoff);
                if (tuple == null) continue; // MATCH SIMPLE
                long? date = f.AsOf == null ? 0L : (long?)Stored(id, f.AsOf, cutoff);
                var target = date.HasValue && targets.TryGetValue(tuple, out var matches) ?
                    matches.FirstOrDefault(t => t.Start <= date && !(date >= t.End)).Id : default;
                bool optional = f.Columns.Any(n => Tables[f.Source].Rules?.Columns[n].Required != true);
                if (!target.IsValid)
                {
                    if (cutoff != null) continue;
                    // An optional interval gap cannot detach an already bound source.
                    if (optional && f.Policy == RelationPolicy.BusinessTime &&
                        (!date.HasValue || !bindings.ContainsKey((f.Name, id, Stamp(id, f, cutoff))))) continue;
                    throw new InvalidOperationException($"Foreign key {f.Name} has no target for {id}.");
                }
                var coordinate = (f.Name, id, Stamp(id, f, cutoff));
                if (!bindings.TryGetValue(coordinate, out var link))
                {
                    if (cutoff.HasValue) continue;
                    link = Root.Forward.TryGetValue((f.Name, id), out var old) && old.Target == target
                        ? old : new(f.Name, id, target, Id);
                    bindings.Add(coordinate, link);
                }
                if (link.Target != target)
                {
                    if (cutoff != null) continue;
                    throw new InvalidOperationException($"Foreign key {f.Name} would rebind {id}.");
                }
                forward.Add((f.Name, id), link);
                if (!reverse.TryGetValue((f.Name, target), out var sources))
                    reverse.Add((f.Name, target), sources = []);
                sources.Add(id);
            }
        }
        return new(forward.ToImmutable(), reverse.ToImmutableDictionary(p => p.Key,
            p => p.Value.OrderBy(x => x.Value).ToImmutableArray()), bindings.ToImmutable(), RelationRoot.Empty.Values);
    }
}
