using System.Collections.Immutable;
using Zeraxis.Core;

namespace Zeraxis.Engine;

public sealed partial class GoldSnapshot
{
    public DerivedValue? Provenance(Gtri id, string column) => Root.Values.GetValueOrDefault((id, column));

    public GoldValue Recompute(Gtri id, string column, RevisionId? cutoff = null)
    {
        if (!IsDerived(TableOf(id) ?? "", column)) throw new ArgumentException("Expected a derived column.");
        var graph = Calculate(Index(cutoff), cutoff, true, out _);
        return graph.Values.TryGetValue((id, column), out var result) ? result.Gold : new(CellStatus.MissingRow);
    }

    private IEnumerable<(GoldSnapshot View, Gtri Record, string Column)> Dependencies(
        RelationRoot graph, Derivation d, Gtri id)
    {
        if (d.Relation == null)
        {
            yield return (this, id, d.Input);
            yield return (this, id, d.Right!);
        }
        else if (d.Operation == Calculation.Lookup)
        {
            if (!graph.Forward.TryGetValue((d.Relation, id), out var link)) yield break;
            var endpoint = Catalog.Link(d.Relation).Policy == RelationPolicy.Pinned ? Ancestor(link.BoundAt) : this;
            var target = Catalog.Link(d.Relation).Target;
            var inputId = Tables[target].Columns[d.Input].Id;
            var field = endpoint.Tables[target].Columns.Values.SingleOrDefault(c => c.Id == inputId);
            if (field != null) yield return (endpoint, link.Target, field.Name);
        }
        else
            foreach (var child in graph.Sources(d.Relation, id)) yield return (this, child, d.Input);
    }

    public IEnumerable<Dependency> Lineage(Gtri id, string column)
    {
        var d = Derivations.Single(x => x.Table == TableOf(id) && x.Column == column);
        if (KeyOf(id) == null) yield break;
        foreach (var (view, record, field) in Dependencies(Root, d, id))
            yield return new(record, field, view.Id);
        if (d.Relation == null) yield break;
        var f = Catalog.Link(d.Relation);
        IEnumerable<Gtri> sources = d.Operation == Calculation.Lookup ? [id] : Root.Sources(f.Name, id);
        foreach (var source in sources)
        {
            foreach (var key in f.Columns) yield return new(source, key, Id);
            if (f.AsOf != null) yield return new(source, f.AsOf, Id);
            if (!Root.Forward.TryGetValue((f.Name, source), out var link)) continue;
            foreach (var field in f.References)
                if (Tables[f.Target].Columns.ContainsKey(field))
                    yield return new(link.Target, field, Id);
            if (f.ValidFrom != null) yield return new(link.Target, f.ValidFrom, Id);
            if (f.ValidTo != null) yield return new(link.Target, f.ValidTo, Id);
        }
    }

    public bool IsStale(Gtri id, string column)
    {
        var seen = new HashSet<(GoldSnapshotId, Gtri, string)>();
        bool Visit(GoldSnapshot view, Gtri record, string name)
        {
            if (!seen.Add((view.Id, record, name))) return false;
            if (view.Batches.Values.Any(b => b.Stale && b.Outputs.Any(p =>
                p.Value.Record == record && p.Key.Column == name && p.Value.Present))) return true;
            return view.Provenance(record, name) != null && view.Lineage(record, name)
                .Any(edge => Visit(view.Ancestor(edge.Snapshot), edge.Record, edge.Column));
        }
        return Visit(this, id, column);
    }

    private RelationRoot Calculate(RelationRoot graph, RevisionId? cutoff, bool full, out int refreshed)
    {
        refreshed = 0;
        var values = graph.Values.ToBuilder();
        var prior = Parent;
        var changed = new HashSet<(Gtri, string)>();
        bool Dirty(Gtri source, string name)
        {
            if (prior == null || !prior.Rows.TryGetValue(source, out var before) || before.Deleted.HasValue) return true;
            var after = Rows[source];
            var field = Tables[after.Table].Columns[name];
            return changed.Contains((source, name)) ||
                !ReferenceEquals(before.Cells.GetValueOrDefault(field.Id)?.History, after.Cells.GetValueOrDefault(field.Id)?.History);
        }
        foreach (var d in Derivations)
        {
            bool all = full || prior == null || SchemaVersion != prior.SchemaVersion;
            var output = Tables[d.Table].Columns[d.Column];
            var rule = Tables[d.Table].Rules?.Columns[d.Column];
            var seen = rule?.Unique == true ? new HashSet<object>() : null;
            foreach (var id in Live(d.Table, cutoff))
            {
                var key = (id, d.Column);
                var previous = prior?.Provenance(id, d.Column);
                bool dirty = all || previous == null;
                if (!dirty && d.Relation != null)
                {
                    if (d.Operation == Calculation.Lookup)
                        dirty = graph.Forward.GetValueOrDefault((d.Relation, id)) !=
                            prior!.Root.Forward.GetValueOrDefault((d.Relation, id));
                    else
                        dirty = !graph.Sources(d.Relation, id).SequenceEqual(prior!.Root.Sources(d.Relation, id));
                }
                if (!dirty)
                    dirty = Dependencies(graph, d, id).Any(p => p.View == this && Dirty(p.Record, p.Column));

                if (!dirty) values.Add(key, previous!);
                else
                {
                    object? ReadInput((GoldSnapshot View, Gtri Record, string Column) p)
                    {
                        if (p.View != this) return p.View.Read(p.Record, p.Column).Value;
                        if (cutoff.HasValue && d.Operation == Calculation.Lookup &&
                            Catalog.Link(d.Relation!).Policy == RelationPolicy.Gold)
                            return Read(p.Record, p.Column).Value;
                        if (values.TryGetValue((p.Record, p.Column), out var calculated)) return calculated.Gold.Value;
                        return Stored(p.Record, p.Column, cutoff);
                    }
                    var data = Dependencies(graph, d, id).Select(ReadInput);
                    var result = Evaluate(d.Operation, data);
                    if (result != null && result.GetType() != output.ResultType)
                        throw new InvalidOperationException("Derived output type mismatch.");
                    var gold = new GoldValue(result == null ? CellStatus.Null : CellStatus.Value, result);
                    values.Add(key, new(gold, d.Version, Id));
                    refreshed++;
                    changed.Add(key);
                }
                var value = values[key].Gold.Value;
                if (!cutoff.HasValue && rule != null)
                {
                    if (value == null && rule.Required)
                        throw new InvalidOperationException($"Derived column {d.Column} cannot be NULL.");
                    if (value != null && seen != null && !seen.Add(value))
                        throw new InvalidOperationException($"Duplicate value for derived column {d.Column}.");
                    rule.Check(value);
                }
            }
        }
        return graph with { Values = values.ToImmutable() };
    }

    private static object? Evaluate(Calculation op, IEnumerable<object?> data)
    {
        if (op == Calculation.Lookup) return data.SingleOrDefault();
        if (op is Calculation.Add or Calculation.Subtract or Calculation.Multiply)
        {
            var pair = data.ToArray();
            if (pair[0] is not long left || pair[1] is not long right) return null;
            return checked(op switch
            {
                Calculation.Add => left + right,
                Calculation.Subtract => left - right,
                _ => left * right
            });
        }
        long? value = op == Calculation.Count ? 0L : null;
        foreach (var input in data)
        {
            if (input == null) continue;
            if (op == Calculation.Count) value = checked(value + 1);
            else
            {
                var n = (long)input;
                value = op switch
                {
                    Calculation.Sum => checked((value ?? 0) + n),
                    Calculation.Min => Math.Min(value ?? n, n),
                    Calculation.Max => Math.Max(value ?? n, n),
                    _ => throw new ArgumentException("Invalid aggregate.")
                };
            }
        }
        return value;
    }
}
