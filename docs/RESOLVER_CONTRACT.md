# Versioned temporal resolvers

A snapshot pins each column's stable ID, input kind, resolver name, exact version and options. Materialization is mandatory. The built-ins use version 1.0 and state contract 1. The two-field CreateTable overload defaults to LATEST.

| Resolver | Inputs | Gold |
| --- | --- | --- |
| LATEST | Int64 or text assignment | Last present value, including explicit NULL |
| SUM | Int64 contributions | Checked Int64 sum and non-null count |
| AVG | Int64 contributions | Checked Int64 sum divided by count using System.Decimal division |
| COUNT | Int64 contributions | Checked Int32 count projected as Int64, zero even for an omitted cell |
| MIN, MAX | Int64 contributions | Smallest or largest remaining value |
| FIRST | Int64 or text contributions | Earliest remaining non-null value |

Except for LATEST, built-ins ignore NULL. An all-NULL sequence produces NULL except for COUNT. With no present coordinates the engine preserves Absent for nullable built-ins, which projects as SQL NULL. A missing or deleted row always returns MissingRow. Retraction removes a coordinate from the fold and retains its audit record. Checked overflow at any prefix fails the write even if later inputs would offset it.

Use Input.Assign for LATEST and Input.Add for numeric contributions. For text FIRST use an Input with ContributionOperation.Contribute. Insert and batch reconciliation select operations from the bound definition.

## Schema changes and durable reads

Use a fresh directory for this example.

```csharp
using Zeraxis.Core;
using Zeraxis.Engine;

GoldSnapshotId original;
Gtri id;
using (var db = new PersistentDatabase("metrics.zrx"))
{
    db.CreateTable("T", ("Total", ValueKind.Int64, Resolution.Sum));
    id = db.Insert("T", "row", ("Total", 10L));
    db.Append(Input.Add(id, "Total", 15));
    original = db.Current.Id;
    db.AlterColumn("T", "Total", new("Mean", ValueKind.Int64, "AVG"));
}
using var reopened = InMemoryEngine.LoadFromDirectory("metrics.zrx");
var before = reopened.GetSnapshot(original);
Console.WriteLine(before.Read(id, "Total").Value);          // 25
Console.WriteLine(reopened.Current.Read(id, "Mean").Value); // 12.5
var z = new RevisionId(0);
Console.WriteLine(reopened.Current.ReadAt(id, "Mean", z).Value); // 10
```

GoldSnapshot.SchemaVersion identifies the publication that installed this catalog. AlterColumn preserves ColumnId and recomputes affected cells, including tombstoned histories, from their effective inputs. The publication consumes no new Z. Old names and types remain bound to old snapshots. The new definition applies to all logical cutoffs under the new snapshot. Approved audit records preserve their original names, values and operations. Inspect exposes those records. SQL history uses the selected catalog and resolves archived names by ColumnId.

Conversions between text and Int64 require canonical invariant decimal strings across all approved inputs, including superseded values. A retype resets text length or numeric width while preserving requiredness. Fixed-point retyping and switching fixed-point columns to AVG or COUNT are unsupported. Granted ETL targets retain their names and input types. A schema publication invalidates pending work based on an older snapshot.

## Trusted extensions

Implement ITemporalResolver<long, TState, long?> and register an instance with ResolverRegistry.RegisterCustom(name, instance, version, options). Pass that registry to InMemoryEngine or to PersistentDatabase via the registry argument, including on every reopen. CreateResolvedTable and AlterColumn accept ColumnDefinition(name, kind, resolverId, version). Use a distinct version for every behavior or configuration change. Resolver names use invariant uppercase and versions compare exactly. GetVersions lists registered versions in ordinal order. Unspecified versions mean 1.0.

The engine requires a typed Int64 input, nullable Int64 projection and NULL from the empty custom state. Each resolver must be deterministic, thread-safe and independent of external state, publication time and snapshot ID. Return fresh initial state. Implement IImmutableResolverState only for transitively immutable state safe to share across pins. Otherwise the engine always replays from initialization. Resolver options describe the registered implementation and must match exactly on open. They are persisted as plain text, so keep secrets out. Maximum lengths are 128 characters for names, 64 for versions and 4096 for options.

The host supplies trusted code for every retained version. Missing versions and mismatched options block open even in fallback mode. Recovery verifies replayed gold. The engine cannot prove arbitrary host code deterministic or impose CPU and memory isolation. Cancellation on AlterColumn and Replay is cooperative between inputs. No code is loaded from database files. See [the ordered resolver tests](../tests/Zeraxis.Integration.Tests/VersionedReplayTests.cs) for a two-version example.

## Replay and checkpoints

Within a cell, order by Z then ordinal. Use the pinned accepted W for each coordinate. Every eight coordinates, including retractions, an immutable prefix captures state and whether any input was present. The owning cell binds the definition, ordered keys, effective history and snapshot context. A correction retains only prefixes strictly before the earliest edited coordinate. A rebind discards all old prefixes. This preserves chronological overflow and order-sensitive behavior. The engine uses suffix replay for corrections and never relies on a resolver's optional TryCorrect shortcut.

Read uses stored gold. ReadAt resumes at the last safe prefix at or before the inclusive cutoff. Replay starts from scratch as a reference. Diagnostics exposes FoldCount, InputsApplied and CheckpointHits. RecoveryDiagnostics counts reopen work separately. By default checkpoints are memory caches reconstructed from durable inputs. With persistCheckpoints enabled, built-in prefixes and opted-in immutable custom prefixes are stored in [section 13](STORAGE_FORMAT.md). RecoveryDiagnostics.PersistedPrefixesLoaded counts loaded prefixes. A custom resolver may implement IResolverCheckpointCodec. Use an endian-stable, bounded format, reject malformed payloads and change the registered version for any incompatible encoding. Once a database contains custom checkpoints its readers require that codec. The engine never loads CLR object graphs from storage.
