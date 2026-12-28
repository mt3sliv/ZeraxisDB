# Embedded database architecture

The embedded C# API supports both the reference engine and the Phase 3 durable store. Core owns identifiers and resolver interfaces. Resolvers supplies deterministic folds. Engine owns table metadata, allocation, lifecycle, input validation, publication and reader views. The demo uses the same public API as the integration tests.

## Identity and schema

A table has a unique case-sensitive name, a string primary key per row, and fixed columns. Table names serve as immutable catalog identities for this phase. The key is separate from resolver inputs. Use Find, KeyOf, KeyAt and TableOf for identity lookup. Numeric and text inputs are Int64 and string. Columns have immutable IDs and pinned [resolver definitions](RESOLVER_CONTRACT.md). AlterColumn publishes a replacement catalog and recomputed gold together. SchemaVersion names the catalog publication. The embedded host supplies the trusted registry on creation and reopen.

One engine allocates increasing nonzero unsigned 64-bit GTRIs. Failed writes may leave gaps. Key changes retain identity. Deleting a row records a tombstone, removes the live key and preserves historical values. A correction to a pre-deletion input can change its historical fold without reviving the row. Reinsertion allocates a fresh identity. PersistentDatabase flushes separate high-water reservations before exposing an ID.

## Publication and history

Insert, ChangeKey, Delete and Append publish approved originals in increasing Z order starting at zero. Append groups multiple inputs, including across tables. One locked writer validates the group and constructs immutable replacement maps for affected rows, cell histories, keys and heads. Checked replay from a safe prefix computes a new state and value for each affected cell before publication. A failure leaves the prior snapshot visible.

StageAmendment targets existing non-batch input coordinates at a single Z with an explicit accepted W parent. The engine assigns the next W, including gaps from rejection. A correction replaces only the listed inputs. Unchanged ordinals and other rows inherit the accepted view. Approve requires the original pending handle, an actor and an unchanged base snapshot. A stale candidate must be restaged. Reject records a decision without publishing gold. Inspect exposes exact original, pending, rejected and approved records to trusted embedded callers. Actor labels are supplied by the caller. There is no authentication layer.

Pin Current once per logical read. Its immutable tables, rows, keys and accepted revision map share unchanged structure with prior snapshots. Read uses the materialized value. ReadAt applies an inclusive Z cutoff under the pinned approvals. EffectiveHistory enumerates selected non-retracted inputs. Accepted returns the latest sparse revision record for that Z. Inspect follows explicit parent coordinates for audit. CreateSnapshot publishes an extra pin with unchanged data and a fresh publication ID. Commit order follows snapshot publication order independently of Z and W.

## Batch publication

BatchExecution.cs owns immutable attempt records, request identity and decisions. BatchReconciliation.cs maps stable source keys to explicitly granted contributions and prepares sparse revisions. Batch.cs defines their public metadata. These responsibilities stay within Engine so the same publication path handles single writes and multi-table replacements.

Prepare builds private row and key maps and folds all affected inputs once per cell. Install replaces accepted heads and batch lineage with those maps under one writer lock. Every batch change shares the published snapshot ID. Readers pin one view, including ownership and stale flags. See the [ETL contract](ETL_SEMANTICS.md) for the retry and dependency rules.

## Durable publication

PersistentDatabase attaches the Storage project’s DatabaseFiles store to the same engine. The storage layer handles physical extents, checksums, exclusive ownership and durable decisions. StorageCapture and StorageRecovery in Engine encode and reconstruct typed immutable snapshots. Storage has no ETL or SQL dependency. The [implemented binary format](STORAGE_FORMAT.md) specifies recovery order, bounds and codec choices.

The engine holds its publication lock while writing and verifying the candidate, then flushing its decision. Readers with a pin continue using the original immutable snapshot. New readers acquire the updated view only after the flush completes. An I/O exception disables the writer until reopen. A metadata decision may change a retry receipt, candidate or allocation frontier without advancing logical gold. Committed batch promotion binds execution, ownership, selectors and gold to one decision.

On open the engine validates retained roots and rebuilds indexes and verifies materialized state against checkpoint-assisted history. A pending validated batch reconstructs its private state only if promoted against its original base. Immutable pages can be relocated while all older snapshots retain their references.

## SQL execution

Zeraxis.Sql parses individual statements or an explicit script, binds columns and parameters against snapshot metadata and executes a reference plan. Current scans read materialized gold. Explicit temporal sources can select retained snapshots or inspect approved history. Joins use nested loops and result sets are materialized in memory. See the [dialect](SQL_DIALECT.md) for types and examples.

SQL writes check their base snapshot under the engine writer lock. The engine validates input and final row constraints for every writer, including C# and ETL. A key change preserves GTRI and publishes with the other assignments. A SQL session buffers batch contributions until COMMIT BATCH stages the attempt. Promotion uses the same durable decision as embedded ETL. The host grants scopes and supplies the audit actor.

BEGIN creates a private branch sharing immutable roots and reserving identities through the durable owner. SAVEPOINT retains a private root. COMMIT verifies the original base, prepares all logical row revisions against that base and publishes once. Private statement snapshot IDs never become durable receipts. Failed writes require rollback. Reopen removes all changed directory keys before installing their final mappings, preserving identity when key ranges shift. Multi-key updates reject cycles. UNIQUE checks scan live gold and compare non-null values. This implementation prioritizes correctness over write throughput.

## Constraints

The engine keeps the reconstructed state and retained snapshots in memory. Held snapshots remain readable after disposal. Reopen loads opted-in durable prefixes or reconstructs them from history. No automatic pruning or disk-space reclamation is implemented. Direct approved writes and scope grants model a trusted embedded host.

## Phase 6 publication

The engine owns [relationships and derivation](RELATIONSHIPS.md) within the snapshot boundary. RelationCatalog binds schema identities, key types and calculation order. RelationRoot holds forward links, reverse groups, retained coordinate bindings and materialized outputs. Each candidate validates keys and evaluates changed dependencies before publication. The durable decision covers these results with the base data. Recovery rebuilds indexes and verifies canonical results. The SQL layer binds declarations and navigation to these engine contracts.
