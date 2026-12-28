using System.Buffers.Binary;
using Zeraxis.Core;
using Zeraxis.Resolvers;
using Zeraxis.Storage;
using static Zeraxis.Engine.StateWriter;

namespace Zeraxis.Engine;

public partial class InMemoryEngine
{
    private readonly record struct StoredValue(object? Value, int Count)
    {
        internal int Size => 5 + (Value switch
        {
            null => 0,
            long => 8,
            string s => 4 + StateReader.Utf8.GetByteCount(s),
            _ => throw new InvalidDataException("Invalid scalar.")
        });
    }

    private static BlockKey AttemptKey(Guid id)
    {
        byte[] bytes = id.ToByteArray();
        return new(Section.Attempt, BinaryPrimitives.ReadUInt64LittleEndian(bytes),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(8)));
    }

    private static ulong Slice(Gtri id, StorageOptions layout)
    {
        ulong size = (ulong)layout.RowGroupSize;
        ulong index = id.Value - 1;
        ulong start = index / size * size;
        ulong width = (ulong)(layout.PageSize / 32);
        return start + (index - start) % size / width * width;
    }

    private IEnumerable<Block> Capture(GoldSnapshot view, GoldSnapshot? previous, StorageOptions layout,
        bool relocate, bool export)
    {
        if (view.Tables != previous?.Tables)
        {
            yield return Encode(new(Section.Catalog), w =>
            {
                w.Count(view.Tables.Count);
                foreach (var table in view.Tables.Values.OrderBy(t => t.Name, StringComparer.Ordinal))
                {
                    w.Text(table.Name);
                    w.Count(table.Columns.Count);
                    foreach (var column in table.Columns.Values.OrderBy(c => c.Id.Value))
                    {
                        w.Write(column.Id.Value);
                        w.Text(column.Name);
                        w.Write((byte)column.Kind);
                        w.Write((byte)column.Resolver);
                        w.Text(column.Version);
                        if (column.Resolver == Resolution.Custom)
                        {
                            w.Text(column.ResolverId);
                            w.Write(column.StateEncodingVersion);
                            w.Text(column.Options);
                        }
                    }
                }
            });
            // Older engines must fail closed even when both resolver tags predate
            // schema migration. They cannot map historical names and types by ID.
            if (previous != null && view.Tables.Count == previous.Tables.Count)
            {
                var (table, changed) = (from t in view.Tables.Values
                                        from c in t.Columns.Values
                                        where previous.Tables[t.Name].Columns.GetValueOrDefault(c.Name) != c
                                        select (t, c)).Single();
                yield return Encode(new(Section.SchemaChange, (ulong)view.Id.Value, changed.Id.Value), w =>
                {
                    w.Write((byte)1);
                    w.Write(previous.SchemaVersion.Value);
                    w.Text(table.Name);
                });
            }
            var constrained = view.Tables.Values.Where(t => t.Rules != null).ToArray();
            if (constrained.Length != 0)
                yield return Encode(new(Section.TableRules, (ulong)view.Id.Value), w =>
                {
                    bool extended = constrained.Any(t => t.Rules!.Columns.Values.Any(r => r.Unique || r.HasDefault));
                    w.Write(extended ? (byte)2 : (byte)1);
                    w.Count(constrained.Length);
                    foreach (var table in constrained.OrderBy(t => t.Name, StringComparer.Ordinal))
                    {
                        var rules = table.Rules!;
                        w.Text(table.Name);
                        w.Text(rules.KeyName);
                        w.Write((byte)rules.KeyKind);
                        w.Write(rules.KeyLength);
                        foreach (var column in table.Columns.Values.OrderBy(c => c.Id.Value))
                        {
                            var rule = rules.Columns[column.Name];
                            w.Write(rule.Required);
                            w.Write(rule.MaxLength);
                            w.Write(rule.Precision);
                            w.Write(rule.Scale);
                            if (extended)
                            {
                                w.Write(rule.Unique);
                                w.Write(rule.HasDefault);
                                if (rule.HasDefault) w.Scalar(rule.Default);
                            }
                        }
                    }
                });
        }

        if (view.Catalog.Active && view.SchemaVersion == view.Id && view != previous)
            yield return WriteRelations(view);
        if (view.Catalog.Active && view != previous && (view.Root != previous?.Root || relocate ||
            view.SchemaVersion == view.Id || view.Heads != previous?.Heads))
            yield return WriteMaterializations(view);

        if (relocate || view.Rows != previous?.Rows)
        {
            foreach (var slice in view.Rows.GroupBy(x => Slice(x.Key, layout)).OrderBy(x => x.Key))
            {
                var rows = slice.OrderBy(x => x.Key.Value).ToArray();
                if (!relocate && previous != null && rows.All(p =>
                    ReferenceEquals(previous.Rows.GetValueOrDefault(p.Key), p.Value))) continue;
                yield return Encode(new(Section.Directory, slice.Key), w =>
                {
                    w.Count(rows.Length);
                    foreach (var (id, row) in rows)
                    {
                        w.Write(checked((ushort)(id.Value - 1 - slice.Key)));
                        w.Text(row.Table);
                        w.Text(row.Key);
                        w.Write(row.Created);
                        w.Write(row.Deleted ?? -1);
                    }
                });
                var cells = rows.SelectMany(p => p.Value.Cells.Select(c => (p.Key, Column: c.Key, Cell: c.Value)));
                foreach (var column in cells.GroupBy(c => c.Column).OrderBy(g => g.Key.Value))
                {
                    yield return Encode(new(Section.Gold, slice.Key, column.Key.Value), w =>
                    {
                        var slots = column.Select(item => checked((ushort)(item.Key.Value - 1 - slice.Key))).ToArray();
                        var statuses = column.Select(item => (byte)item.Cell.Gold.Status).ToArray();
                        var table = view.Tables[view.Rows[column.First().Key].Table];
                        bool sumColumn = table.Columns.Values.Single(c => c.Id == column.Key).Resolver == Resolution.Sum;
                        var values = column.Select(item => new StoredValue(
                            item.Cell.Gold.Value is decimal average
                                ? average.ToString(System.Globalization.CultureInfo.InvariantCulture) : item.Cell.Gold.Value,
                            sumColumn ? ((SumState)item.Cell.State).Count : -1)).ToArray();
                        ColumnCodec.WriteSlots(w, slots, statuses);
                        ColumnCodec.Write(w, values, v => v.Size, v => { w.Scalar(v.Value); w.Write(v.Count); });
                    });
                }
            }
        }

        if (PersistCheckpoints && view.Rows != previous?.Rows)
        {
            foreach (var (id, row) in view.Rows)
            {
                var prior = previous?.Rows.GetValueOrDefault(id);
                if (ReferenceEquals(prior, row)) continue;
                foreach (var (columnId, cell) in row.Cells)
                {
                    var old = prior?.Cells.GetValueOrDefault(columnId);
                    if (!ReferenceEquals(old, cell) && cell.SavePrefixes(view.Id, id, columnId, old) is { } block)
                        yield return block;
                }
            }
        }

        if (view.Heads != previous?.Heads)
        {
            foreach (var (z, revision) in view.Heads)
            {
                if (ReferenceEquals(previous?.Heads.GetValueOrDefault(z), revision)) continue;
                yield return AuditBlock(revision);
                if (!export) _writtenAudit[(revision.Id, revision.Amendment)] = revision;
                yield return Encode(new(Section.HistoryIndex, (ulong)z, (ulong)revision.Amendment.Value), w =>
                {
                    var addresses = revision.Inputs.Select((input, i) => (input.Record,
                        Column: view.Tables[view.Rows[input.Record].Table].Columns[input.Column].Id,
                        input.Ordinal, Position: i));
                    w.Count(revision.Inputs.Length);
                    foreach (var a in addresses.OrderBy(x => x.Record).ThenBy(x => x.Column.Value).ThenBy(x => x.Ordinal))
                    {
                        w.Write(a.Record.Value);
                        w.Write(a.Column.Value);
                        w.Write(a.Ordinal);
                        w.Write(a.Position);
                    }
                });
            }
        }

        if (view.Batches != previous?.Batches)
        {
            // A superseding execution has its own physical key. A stale flag updates the same logical entry.
            foreach (var (scope, publication) in view.Batches)
            {
                if (ReferenceEquals(previous?.Batches.GetValueOrDefault(scope), publication)) continue;
                var key = AttemptKey(publication.ExecutionId) with { Type = Section.Batch };
                yield return Encode(key, w => { w.Scope(scope); w.Publication(publication); });
            }
        }

        if (export && view != Current) yield break;
        foreach (var (key, revision) in _audit)
        {
            if (revision.Status == Decision.Approved ||
                (!export && ReferenceEquals(_writtenAudit.GetValueOrDefault(key), revision))) continue;
            yield return AuditBlock(revision);
            if (!export) _writtenAudit[key] = revision;
        }

        yield return Encode(new(Section.Grants), w =>
        {
            w.Items(_reservations, id => w.Write(id.Value));
            w.Count(_grants.Count);
            foreach (var (scope, targets) in _grants)
            {
                w.Scope(scope);
                w.Items(targets, target =>
                {
                    w.Text(target.Table);
                    w.Text(target.Column);
                    w.Write(target.Record?.Value ?? 0);
                });
            }
        });

        foreach (var (id, run) in _executions)
        {
            if (!export && ReferenceEquals(_writtenRuns.GetValueOrDefault(id), run)) continue;
            yield return Encode(AttemptKey(id), w =>
            {
                w.Execution(run);
                w.Write(_requests.GetValueOrDefault(run.Batch.IdempotencyKey) == run.InputDigest);
                if (run.Status == AttemptStatus.Staged)
                    w.Items(_staged[id], input =>
                    {
                        w.Text(input.Table);
                        w.Text(input.SourceKey);
                        w.Text(input.Column);
                        w.Scalar(input.Value);
                        w.Write(input.Record?.Value ?? 0);
                        w.Optional(input.NewKey);
                        w.Text(input.ContributionKey);
                    });
                if (run.Status == AttemptStatus.Validated) w.Publication(_prepared[id].Publication);
            });
            if (!export) _writtenRuns[id] = run;
        }
    }

    private static Block AuditBlock(Revision revision) =>
        Encode(new(revision.Amendment.IsOriginal ? Section.Original : Section.Amendment,
            (ulong)revision.Id.Value, (ulong)revision.Amendment.Value), w => w.RevisionData(revision));

    public long? GoldPageOffset(Gtri id, string name)
    {
        lock (_gate)
        {
            var view = Current;
            if (_files == null || !view.Rows.TryGetValue(id, out var row)) return null;
            var column = view.Tables[row.Table].Columns[name];
            return row.Cells.ContainsKey(column.Id)
                ? _files.Offset(new(Section.Gold, Slice(id, _files.Options), column.Id.Value)) : null;
        }
    }
}
