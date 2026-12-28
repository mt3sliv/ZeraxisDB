using System.Collections.Immutable;
using Zeraxis.Core;
using Zeraxis.Resolvers;
using Zeraxis.Storage;
using static Zeraxis.Engine.StateReader;

namespace Zeraxis.Engine;

public partial class InMemoryEngine
{
    private void RestoreFrame(Frame frame)
    {
        try { Decode(frame); }
        catch (Exception e) when (e is ArgumentException or OverflowException or EndOfStreamException
            or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidDataException($"Invalid snapshot {frame.Snapshot}.", e);
        }
    }

    private void Decode(Frame frame)
    {
        var prior = Current;
        bool publish = frame.Snapshot == prior.Id.Value + 1;
        Require((publish || frame.Snapshot == prior.Id.Value) && frame.LastColumn >= _lastColumn &&
            frame.HighWater >= _highWater);
        var tables = prior.Tables;
        var rows = prior.Rows;
        var keys = prior.Keys;
        var directoryUpdates = new List<Gtri>();
        var heads = prior.Heads;
        var batches = prior.Batches;
        bool migrated = false;
        RelationCatalog? catalog = null;
        byte[]? relationData = null;
        var checkpoints = new Dictionary<(Gtri, ColumnId), byte[]>();
        var unindexed = new HashSet<long>();
        var restored = new Dictionary<(Gtri Id, ColumnId Column), List<(long, int)>>();
        foreach (var (key, bytes) in frame.Blocks)
        {
            if (key.Type == Section.RelationData)
            {
                Require(publish && key.A == (ulong)frame.Snapshot && key.B == 0 && relationData == null);
                relationData = bytes;
                continue;
            }
            if (key.Type == Section.Checkpoint)
            {
                Require(publish);
                checkpoints.Add((Gtri.From(key.A), ColumnId.From(checked((uint)key.B))), bytes);
                continue;
            }
            using var r = new StateReader(bytes);
            switch (key.Type)
            {
                case Section.RelationCatalog:
                    Require(publish && key.A == (ulong)frame.Snapshot && key.B == 0 && catalog == null);
                    catalog = ReadRelations(r, tables);
                    break;
                case Section.Catalog:
                    Require(publish || frame.Snapshot == 0);
                    tables = ReadTables(r, frame.LastColumn);
                    break;
                case Section.TableRules:
                    byte rulesVersion = r.ReadByte();
                    Require(publish && key.A == (ulong)frame.Snapshot && rulesVersion is 1 or 2);
                    for (int n = r.Count(); n > 0; n--)
                    {
                        var table = tables[r.Text()];
                        Require(table.Rules == null);
                        string keyName = r.Text();
                        var kind = r.Tag<ValueKind>();
                        int length = r.NonNegative();
                        var rules = ImmutableDictionary.CreateBuilder<string, ColumnRule>();
                        foreach (var definition in table.Columns.Values.OrderBy(c => c.Id.Value))
                        {
                            var rule = new ColumnRule(r.Flag(), r.NonNegative(), r.NonNegative(), r.NonNegative());
                            if (rulesVersion == 2)
                            {
                                bool unique = r.Flag(), hasDefault = r.Flag();
                                rule = rule with { Unique = unique, HasDefault = hasDefault, Default = hasDefault ? r.Scalar() : null };
                            }
                            rules.Add(definition.Name, rule);
                        }
                        var metadata = new TableRules(keyName, kind, length, rules.ToImmutable());
                        metadata.CheckSchema(table);
                        tables = tables.SetItem(table.Name, table with { Rules = metadata });
                    }
                    break;
                case Section.SchemaChange:
                    Require(!migrated && publish && key.A == (ulong)frame.Snapshot && r.ReadByte() == 1 &&
                        r.ReadInt64() == prior.SchemaVersion.Value);
                    var ownerTable = r.Text();
                    var oldColumns = prior.Tables[ownerTable].Columns.Values.ToDictionary(c => c.Id);
                    var definitions = tables[ownerTable].Columns.Values;
                    Require(oldColumns.Keys.All(id => definitions.Any(c => c.Id == id)) &&
                        definitions.Single(c => c != oldColumns.GetValueOrDefault(c.Id)).Id.Value == key.B);
                    migrated = true;
                    break;
                case Section.Directory:
                    Require(publish);
                    for (int n = r.Count(); n > 0; n--)
                    {
                        var id = ReadSlot(r, key, frame.HighWater);
                        var old = rows.GetValueOrDefault(id);
                        string table = r.Text(), primary = r.Text();
                        long created = r.ReadInt64(), deleted = r.ReadInt64();
                        Require(tables.ContainsKey(table) && created >= 0 && (deleted == -1 || deleted > created)
                            && (old == null || (old.Table == table && old.Created == created)));
                        if (old != null && old.Deleted == null) keys = keys.Remove((old.Table, old.Key));
                        if (deleted == -1) directoryUpdates.Add(id);
                        rows = rows.SetItem(id, new(table, primary, created, deleted == -1 ? null : deleted,
                            old?.Cells ?? ImmutableDictionary<ColumnId, Cell>.Empty));
                    }
                    break;
                case Section.Gold:
                    Require(publish);
                    var columnId = ColumnId.From(checked((uint)key.B));
                    var (slots, statuses) = ColumnCodec.ReadSlots(r);
                    var values = ColumnCodec.Read(r, slots.Length, () => new StoredValue(r.Scalar(), r.ReadInt32()));
                    for (int i = 0; i < slots.Length; i++)
                    {
                        var id = Gtri.From(checked(key.A + slots[i] + 1));
                        Require(id.Value <= frame.HighWater && Slice(id, Files.Options) == key.A);
                        var row = rows[id];
                        var column = tables[row.Table].Columns.Values.Single(c => c.Id == columnId);
                        var status = (CellStatus)statuses[i];
                        var (value, countValue) = values[i];
                        if (column.Resolver == Resolution.Avg && value is string encoded)
                        {
                            Require(decimal.TryParse(encoded, System.Globalization.NumberStyles.AllowLeadingSign |
                                System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture,
                                out var average));
                            value = average;
                        }
                        Require((status == CellStatus.Value) == (value != null)
                            && (value == null || value.GetType() == column.ResultType));
                        restored.Add((id, columnId), []);
                        IResolverState state;
                        if (column.Resolver == Resolution.Sum)
                        {
                            Require(countValue >= 0 && (countValue == 0) == (value == null));
                            state = new SumState((long?)value ?? 0L, countValue);
                        }
                        else
                        {
                            Require(countValue == -1);
                            state = new LatestState<object>(value, value == null);
                        }
                        var history = row.Cells.TryGetValue(columnId, out var previousCell)
                            ? ConvertHistory(previousCell,
                                prior.Tables[row.Table].Columns.Values.Single(c => c.Id == columnId).Kind, column.Kind)
                            : ImmutableSortedDictionary<(long, int), Contribution<object>>.Empty;
                        var cell = new Cell(history, state, new(status, value));
                        rows = rows.SetItem(id, row with { Cells = row.Cells.SetItem(columnId, cell) });
                    }
                    break;
                case Section.Original:
                case Section.Amendment:
                    var revision = r.RevisionData();
                    var z = revision.Id;
                    var w = revision.Amendment;
                    Require((ulong)z.Value == key.A && (ulong)w.Value == key.B &&
                        (key.Type == Section.Original) == w.IsOriginal && revision.Base.Value <= frame.Snapshot);
                    if (revision.Status == Decision.Approved)
                    {
                        Require(publish && revision.Published?.Value == frame.Snapshot && unindexed.Add(z.Value));
                        Require(w.IsOriginal ? z.Value == heads.Count :
                            heads.TryGetValue(z.Value, out var parent) && parent.Amendment == revision.Parent);
                        heads = heads.SetItem(z.Value, revision);
                    }
                    else Require(!w.IsOriginal && heads.ContainsKey(z.Value));
                    if (_audit.TryGetValue((z, w), out var earlier)) Require(earlier.Status == Decision.Pending);
                    _audit[(z, w)] = revision;
                    _lastW[z] = Math.Max(_lastW.GetValueOrDefault(z), w.Value);
                    break;
                case Section.HistoryIndex:
                    long number = checked((long)key.A);
                    var head = heads[number];
                    Require(unindexed.Remove(number) && head.Amendment.Value == checked((int)key.B));
                    int count = r.Count();
                    Require(count == head.Inputs.Length);
                    var positions = new HashSet<int>();
                    for (int n = 0; n < count; n++)
                    {
                        var id = Gtri.From(r.ReadUInt64());
                        var column = ColumnId.From(r.ReadUInt32());
                        int ordinal = r.NonNegative(), position = r.NonNegative();
                        Require(position < count && positions.Add(position));
                        var input = head.Inputs[position];
                        var row = rows[id];
                        Require(input.Record == id && input.Ordinal == ordinal &&
                            tables[row.Table].Columns[input.Column].Id == column);
                        var cell = row.Cells[column];
                        var address = (number, ordinal);
                        if (!restored.TryGetValue((id, column), out var edits))
                            restored.Add((id, column), edits = []);
                        edits.Add(address);
                        Require(head.Amendment.IsOriginal != cell.History.ContainsKey(address));
                        bool present = input.Operation != ContributionOperation.Retract;
                        var history = cell.History.SetItem(address, new(head.Id, head.Amendment, ordinal,
                            present, present && input.Value == null, input.Value!));
                        rows = rows.SetItem(id, row with
                        {
                            Cells = row.Cells.SetItem(column, cell with { History = history })
                        });
                    }
                    break;
                case Section.Batch:
                    var scope = r.Scope();
                    var publication = r.Publication();
                    Require(publish && publication.Snapshot.Value <= frame.Snapshot &&
                        key == (AttemptKey(publication.ExecutionId) with { Type = Section.Batch }));
                    batches = batches.SetItem(scope, publication);
                    break;
                case Section.Grants:
                    _reservations.Clear();
                    for (int n = r.Count(); n > 0; n--)
                    {
                        var id = Gtri.From(r.ReadUInt64());
                        Require(id.Value <= frame.HighWater && !rows.ContainsKey(id) && _reservations.Add(id));
                    }
                    _grants.Clear();
                    for (int n = r.Count(); n > 0; n--)
                    {
                        var owner = r.Scope();
                        var targets = r.Items(() =>
                        {
                            string table = r.Text(), name = r.Text();
                            ulong record = r.ReadUInt64();
                            Require(tables[table].Columns.ContainsKey(name) &&
                                (record == 0 || rows[Gtri.From(record)].Table == table));
                            return new BatchTarget(table, name, record == 0 ? null : Gtri.From(record));
                        });
                        _grants.Add(owner, targets.ToImmutableHashSet());
                    }
                    break;
                case Section.Attempt:
                    RestoreAttempt(r, key, frame.Snapshot);
                    break;
                default: throw new InvalidDataException("Unknown section.");
            }
            r.End();
        }
        Require(unindexed.Count == 0);
        // Apply all removals before installing final keys, including swaps across slices.
        foreach (var id in directoryUpdates)
            keys = keys.Add((rows[id].Table, rows[id].Key), id);
        Require(migrated == (publish && tables != prior.Tables && tables.Count == prior.Tables.Count));
        // Identical gold bytes may be deduplicated even across a resolver change.
        if (tables != prior.Tables)
        {
            foreach (var (id, row) in rows)
            foreach (var (columnId, cell) in row.Cells)
            {
                if (restored.ContainsKey((id, columnId))) continue;
                var old = prior.Tables[row.Table].Columns.Values.Single(c => c.Id == columnId);
                var current = tables[row.Table].Columns.Values.Single(c => c.Id == columnId);
                if (old == current) continue;
                var converted = cell with { History = ConvertHistory(cell, old.Kind, current.Kind) };
                rows = rows.SetItem(id, rows[id] with { Cells = rows[id].Cells.SetItem(columnId, converted) });
                restored.Add((id, columnId), []);
            }
        }
        // Checkpoints are derived. Restore only the changed suffix and verify its
        // projection before exposing the root. Never trust a serialized CLR state.
        foreach (var ((id, columnId), changes) in restored)
        {
            var row = rows[id];
            var definition = tables[row.Table].Columns.Values.Single(c => c.Id == columnId);
            var stored = row.Cells[columnId];
            var previous = prior.Rows.GetValueOrDefault(id)?.Cells.GetValueOrDefault(columnId);
            checkpoints.Remove((id, columnId), out var prefixes);
            var rebuilt = Cell.Fold(definition, stored.History, new(frame.Snapshot), _recoveryDiagnostics,
                previous, changes, checkpoints: prefixes);
            Require(stored.Gold == rebuilt.Gold);
            if (definition.Resolver == Resolution.Sum) Require(stored.State.Equals(rebuilt.State));
            rows = rows.SetItem(id, row with { Cells = row.Cells.SetItem(columnId, rebuilt) });
        }
        Require(checkpoints.Count == 0);
        if (publish)
        {
            var candidate = new GoldSnapshot(prior, tables, rows, keys, heads, batches, catalog);
            if (catalog != null)
            {
                Require(catalog.Active);
                catalog = catalog.Bind(candidate);
                candidate = new(prior, tables, rows, keys, heads, batches, catalog);
            }
            if (candidate.Catalog.Active && (tables != prior.Tables || heads != prior.Heads || catalog != null))
                Require(relationData != null);
            if (relationData != null)
            {
                Require(candidate.Catalog.Active);
                candidate.RefreshRelations();
                Require(WriteMaterializations(candidate).Data.AsSpan().SequenceEqual(relationData));
            }
            _snapshots.Add(candidate);
        }
        _highWater = frame.HighWater;
        _lastColumn = frame.LastColumn;
    }

    private Gtri ReadSlot(StateReader reader, BlockKey key, ulong high)
    {
        var id = Gtri.From(checked(key.A + reader.ReadUInt16() + 1));
        Require(id.Value <= high && Slice(id, Files.Options) == key.A);
        return id;
    }

    private readonly ReplayDiagnostics _recoveryDiagnostics = new();
    public ReplayDiagnostics RecoveryDiagnostics => _recoveryDiagnostics;

    private ImmutableDictionary<string, Table> ReadTables(StateReader reader, uint max)
    {
        var tables = ImmutableDictionary.CreateBuilder<string, Table>();
        var ids = new HashSet<ColumnId>();
        for (int n = reader.Count(); n > 0; n--)
        {
            var table = reader.Text();
            var columns = ImmutableDictionary.CreateBuilder<string, Column>();
            for (int c = reader.Count(); c > 0; c--)
            {
                var id = ColumnId.From(reader.ReadUInt32());
                string name = reader.Text();
                var kind = reader.Tag<ValueKind>();
                var resolution = reader.Tag<Resolution>();
                string version = reader.Text();
                bool custom = resolution == Resolution.Custom;
                string resolver = custom ? reader.Text() : resolution.ToString();
                Require(ids.Add(id) && id.Value <= max && (custom ? reader.ReadInt32() == 1 : version == "1.0"));
                Column column;
                try { column = BindColumn(id, new(name, kind, resolver, version)); }
                catch (Exception ex) when (custom && ex is InvalidOperationException or ArgumentException)
                {
                    throw new NotSupportedException($"Required resolver {resolver} version {version} unavailable.", ex);
                }
                Require(column.Resolver == resolution);
                if (custom && column.Options != reader.Text())
                    throw new NotSupportedException($"Options differ for {resolver} version {version}.");
                columns.Add(column.Name, column);
            }
            Require(columns.Count > 0);
            tables.Add(table, new(table, columns.ToImmutable()));
        }
        return tables.ToImmutable();
    }

    private void RestoreAttempt(StateReader reader, BlockKey key, long snapshot)
    {
        var run = reader.Execution();
        var batch = run.Batch;
        Require(AttemptKey(run.Id) == key && run.Base.Value <= snapshot);
        _executions[run.Id] = run;
        _numbers[batch.Scope] = Math.Max(run.Number, _numbers.GetValueOrDefault(batch.Scope));
        if (reader.Flag()) _requests[batch.IdempotencyKey] = run.InputDigest;
        if (run.Status == AttemptStatus.Promoted)
        {
            Require(run.Result!.ExecutionId == run.Id && run.Result.NewSnapshotId.Value <= snapshot);
            _committed.Add(batch.IdempotencyKey, run.Result);
        }
        _staged.Remove(run.Id);
        _prepared.Remove(run.Id);
        if (run.Status == AttemptStatus.Staged)
        {
            var items = reader.Items(() =>
            {
                string table = reader.Text(), source = reader.Text(), column = reader.Text();
                object? value = reader.Scalar();
                ulong target = reader.ReadUInt64();
                return new BatchInput(table, source, column, value,
                    target == 0 ? null : Gtri.From(target), reader.Optional(), reader.Text());
            });
            Require(items.Length == run.InputCount && Digest(items) == run.OutputDigest);
            _staged.Add(run.Id, items);
        }
        if (run.Status == AttemptStatus.Validated)
        {
            var publication = reader.Publication();
            Require(publication.ExecutionId == run.Id && publication.Snapshot.Value == run.Base.Value + 1);
            _prepared.Add(run.Id, new(null, publication));
            foreach (var revision in run.Changes)
                if (!revision.Amendment.IsOriginal)
                    _lastW[revision.Id] = Math.Max(_lastW.GetValueOrDefault(revision.Id), revision.Amendment.Value);
        }
    }
}
