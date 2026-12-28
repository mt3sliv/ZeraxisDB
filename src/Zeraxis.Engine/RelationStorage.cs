using System.Collections.Immutable;
using Zeraxis.Core;
using Zeraxis.Storage;
using static Zeraxis.Engine.StateReader;

namespace Zeraxis.Engine;

public partial class InMemoryEngine
{
    private static Block WriteRelations(GoldSnapshot view) =>
        StateWriter.Encode(new(Section.RelationCatalog, (ulong)view.Id.Value), w =>
        {
            w.Write((byte)1);
            uint Field(string table, string name)
            {
                var owner = view.Tables[table];
                return name == (owner.Rules?.KeyName ?? "SYSTEM_KEY") ? 0u : owner.Columns[name].Id.Value;
            }
            w.Items(view.UniqueKeys, k =>
            {
                w.Text(k.Name);
                w.Text(k.Table);
                w.Items(k.Columns, n => w.Write(Field(k.Table, n)));
            });
            w.Items(view.ForeignKeys, f =>
            {
                w.Text(f.Name);
                w.Text(f.Source);
                w.Text(f.Target);
                w.Items(f.Columns, n => w.Write(Field(f.Source, n)));
                w.Items(f.References, n => w.Write(Field(f.Target, n)));
                w.Write((byte)f.Policy);
                if (f.Policy == RelationPolicy.BusinessTime)
                {
                    w.Write(Field(f.Source, f.AsOf!));
                    w.Write(Field(f.Target, f.ValidFrom!));
                    w.Write(Field(f.Target, f.ValidTo!));
                }
            });
            w.Items(view.Derivations, d =>
            {
                w.Text(d.Table);
                w.Write(Field(d.Table, d.Column));
                w.Write((byte)d.Operation);
                w.Write(d.Version);
                w.Optional(d.Relation);
                w.Write(Field(view.Catalog.InputTable(d), d.Input));
                w.Write(d.Right == null ? 0u : Field(d.Table, d.Right));
            });
        });

    private static RelationCatalog ReadRelations(StateReader r, ImmutableDictionary<string, Table> tables)
    {
        Require(r.ReadByte() == 1);
        string Field(string table, uint id)
        {
            var owner = tables[table];
            return id == 0 ? owner.Rules?.KeyName ?? "SYSTEM_KEY" :
                owner.Columns.Values.Single(c => c.Id.Value == id).Name;
        }
        var keys = r.Items(() =>
        {
            string name = r.Text(), table = r.Text();
            return new UniqueKey(name, table, r.Items(() => Field(table, r.ReadUInt32())));
        });
        var links = r.Items(() =>
        {
            string name = r.Text(), source = r.Text(), target = r.Text();
            var columns = r.Items(() => Field(source, r.ReadUInt32()));
            var references = r.Items(() => Field(target, r.ReadUInt32()));
            var policy = r.Tag<RelationPolicy>();
            return policy == RelationPolicy.BusinessTime ?
                new ForeignKey(name, source, columns, target, references, policy, Field(source, r.ReadUInt32()),
                    Field(target, r.ReadUInt32()), Field(target, r.ReadUInt32())) :
                new ForeignKey(name, source, columns, target, references, policy);
        });
        var formulas = r.Items(() =>
        {
            string owner = r.Text(), output = Field(owner, r.ReadUInt32());
            var op = r.Tag<Calculation>();
            int version = r.NonNegative();
            var relation = r.Optional();
            string input = owner;
            if (relation != null)
            {
                var fk = links.Single(f => f.Name == relation);
                input = op == Calculation.Lookup ? fk.Target : fk.Source;
            }
            string left = Field(input, r.ReadUInt32());
            uint right = r.ReadUInt32();
            return new Derivation(owner, output, op, left, relation, right == 0 ? null : Field(owner, right), version);
        });
        return new(keys, links, formulas);
    }

    // Canonical order lets recovery compare the complete block without trusting
    // serialized counts, offsets or values to construct managed objects.
    private static Block WriteMaterializations(GoldSnapshot view) =>
        StateWriter.Encode(new(Section.RelationData, (ulong)view.Id.Value), w =>
        {
            w.Write((byte)1);
            w.Write(view.SchemaVersion.Value);
            w.Count(view.Root.Forward.Count);
            foreach (var link in view.Relationships.OrderBy(l => l.Name, StringComparer.Ordinal).ThenBy(l => l.Source))
            {
                w.Text(link.Name);
                w.Write(link.Source.Value);
                w.Write(link.Target.Value);
                w.Write(link.BoundAt.Value);
            }
            w.Count(view.Root.Values.Count);
            foreach (var (key, value) in view.Root.Values.OrderBy(p => p.Key.Record)
                         .ThenBy(p => p.Key.Column, StringComparer.Ordinal))
            {
                w.Write(key.Record.Value);
                w.Write(view.Tables[view.TableOf(key.Record)!].Columns[key.Column].Id.Value);
                w.Write(value.Version);
                w.Write(value.InputSnapshot.Value);
                w.Scalar(value.Gold.Value);
            }
        });
}
