# ZeraxisDB — Architecture and Implementation Plan

> **A database built on the dimensions of change.**
>
> ZeraxisDB is an embedded relational database for .NET applications and integrations. It combines current values, historical snapshots and auditable corrections.
>
> Status: revised architecture and Codex handoff, not an implemented or validated engine. Revision 3 — .NET 10, GTRI, temporal relationships, relational derivation, and physical storage/indexing design. Name availability has not been checked.

## 1. Mission and implementation instructions

Build an original relational database in which current authoritative values are directly readable, historical changes are sparse, corrections to history remain auditable, and each column can define its own temporal resolution behavior. Applications must be able to reproduce earlier results and reconcile repeated deliveries from other systems.

Codex: inspect the local repository and its AGENTS.md before scaffolding. The companion AGENTS.md defines standing agent behavior; this plan defines architecture and milestone acceptance. This document does not assume that a solution or class stubs already exist. Reuse compatible projects if they exist; avoid destructive restructuring. Use C# 14 and target .NET 10 (net10.0) throughout the solution. Keep core engine managed and portable, with minimal dependencies and a language-independent on-disk format. Design for efficient memory layout from the beginning; benchmark before introducing unnecessary unsafe code, native components or optimizations. Prefer correctness and an executable vertical slice. Track architectural decisions, implementation progress and tests in docs. The syntax here is a proposed Zeraxis SQL dialect, not another database's supported syntax.

### Design priorities

1. The XY plane is the materialized, approved current database, not a replay of the event log.
2. Z stores sparse logical revisions and their changes. Unchanged cells consume no new value storage.
3. W stores immutable amendments to particular Z revisions. W does **not** mean batch ID, run ID or branch ID.
4. Column schema determines how effective historical inputs become authoritative values. LATEST is the default; users may register custom resolvers.
5. ETL reruns replace the logical effects of earlier executions rather than duplicating records or erasing unrelated work.
6. Promotion is atomic, independently controlled, validated and reproducible.
7. Standard relational reads and writes remain straightforward. History access is explicit.
8. No historical facts disappear through ordinary writes, corrections, rollback or compaction.
9. Every record has an immutable database-wide GTRI; foreign keys and relationship edges resolve to these identities.
10. Relationships, derived outputs and dependency definitions are snapshot-aware and versioned; performance-critical current state is materialized.

## 2. Terminology and logical model

| Concept | Meaning |
|---|---|
| X | GTRI — Global Table Record Identifier; immutable and unique within the database |
| Y | Stable column identity; not a mutable column ordinal |
| XY | Approved materialized value plane, including record existence and schema state |
| Z | Stable logical revision identity and ordering; an original mutation or group of mutations |
| W | Amendment number within a Z revision; W0 is the original, W1+ are corrections |
| Commit | Globally ordered publication of durable metadata/data; separate from Z and W |
| Batch | Logical pipeline execution scope (definition + business window + generation when required) |
| Attempt | One execution of a batch; immutable provenance and outcomes |
| Gold snapshot | Immutable manifest of approved originals, amendments, schema and materialized pages |
| Business time | Effective business period of an input; independent of commit and Z ordering |
| Resolver | Deterministic state machine that transforms effective contributions into gold |

The global logical coordinate space is D(gtri, y, z, w). GTRI identifies the record and its owning table via the catalog; Y identifies a column belonging to that table (GCI or a local column ID scoped by the record's table). Tables are schema and storage partitions, not another temporal axis. The engine may include table IDs in physical page keys for locality, but the logical cell address does not require them.

```mermaid
flowchart TD
    SQL[SQL and ETL clients] --> TX[Transactions and batch manager]
    TX --> ST[Staged original or amended contributions]
    ST --> VR[Approved-history resolver]
    VR --> RES[Column temporal resolver]
    RES --> GS[Materialized XY gold pages]
    ST --> HIST[Immutable sparse Z / W history]
    HIST --> VR
    GS --> MF[Atomic gold snapshot manifest]
    MF --> SQL
```

**Invariant:** the publicly visible XY plane always corresponds to one committed gold snapshot. A writer may construct a candidate XY plane privately; readers never observe a partial promotion. LATEST means latest *effective approved contribution*, not the newest attempt.

Z is a logical history order, while CommitId is wall-clock-independent publication order. Amending Z10 today creates W1 at Z10 with a new CommitId. It does not accidentally create a new contributing Z revision. Explicit new business events create new Z revisions. For backdated new events, choose and persist an explicit logical order; MVP supports append-at-tail plus amendments only.

### Coordinate types (illustrative)

```csharp
public readonly record struct Gtri(ulong Value);

public readonly record struct CellAddress(
    Gtri Record, uint ColumnId);

public readonly record struct HistoryAddress(
    CellAddress Cell, long RevisionId, int Amendment);

public readonly record struct CommitId(long Value);
public readonly record struct GoldSnapshotId(long Value);
```

Use typed IDs and persistent non-reused IDs in the catalog. Adopt GTRI as the universal logical record identity. Reserve zero as invalid; allocate positive ulong values with a durable high-water mark or reserved blocks. GTRIs are never reused, including after failed writes or crashes; gaps are acceptable. The allocation namespace is one database, not multiple independent installations. Preserve identity across primary-key changes, column updates, amendments, physical relocation, and matching ETL rerun records. Explicit restoration may reuse the same identity; a newly created record with a reused business key receives a new GTRI. Maintain a snapshot-aware GTRI -> (table ID, record generation/lifecycle, physical address) mapping. SQL primary keys and unique constraints are independent of GTRI. Do not store a GTRI alongside every cell; use compact segment row offsets and mapping arrays. Use unsigned 64-bit serialization without truncating into signed bigint values; expose SYSTEM_GTRI as a read-only system column with an unsigned or dedicated system type. A revision may affect multiple records, columns, partitions and tables. W is revision-level and can contain sparse cell amendments; unchanged cells inherit the preceding approved amendment state for that revision. Amendment selection must be consistent for an atomic revision group. Rejected intermediate amendments must not leak into subsequently approved ones; every candidate records its explicit parent effective amendment.

## 3. Authoritative values, inputs and reverse history

Distinguish three things:

- **Contribution:** an operation supplied by a writer, such as assigning a value or adding an input to a SUM resolver.
- **Derived output:** the resolved value after folding approved contributions through a specified logical revision.
- **Physical materialization:** the current output cached/stored in XY, along with necessary resolver state.

For LATEST, store sparse before-images or reversible deltas for cheap historical reads; keep original operation payloads or enough durable information to reconstruct them. For aggregating resolvers, retain the input contributions: an old gold value alone is insufficient to correct a historical input. Avoid feeding materialized values back as contributions (double counting). Use forward contribution replay as the reference algorithm; reverse deltas and checkpoints are acceleration.

Example, for a SUM column:

| Z | Original contribution (W0) | Approved correction | Original cumulative gold | Corrected cumulative gold |
|---:|---:|---:|---:|---:|
| 0 | 100 | — | 100 | 100 |
| 1 | 20 | 25 (W1) | 120 | 125 |
| 2 | 30 | — | 150 | 155 |
| 3 | 25 | — | 175 | 180 |

The same input sequence for LATEST yields gold 25, unaffected by correction to Z1. A conventional sequence of absolute assignments [100,120,150,175] also remains 175 after a correction to assignment 1. Never infer whether a numeric payload is a delta from its value; use schema and explicit operation kinds.

### Mutation semantics

Represent operations with explicit tags:
- Assign (default LATEST write).
- Contribute (explicit input to SUM, AVERAGE or other compatible resolver).
- RetractContribution (amend a prior input to absent).
- InsertRow, DeleteRow, RestoreRow (row lifecycle metadata).
- ResetResolver (explicit boundary, if supported; define and test semantics before enabling).
- SchemaChange (versioned metadata operation).

Distinguish absent contribution, explicit SQL NULL, zero, and row tombstone. A deleted row is absent from the corresponding snapshot and does not silently reappear due to older cell values. Preserve its history. Reinserting a primary key creates a new GTRI unless explicit restore is selected. Column drops preserve historical schema/data; never reuse ColumnId.

For MVP, normal UPDATE and INSERT are assignments/initial values for LATEST columns. For non-LATEST columns, require explicit contribution-writing syntax/API after initialization; reject ordinary assignment UPDATE until unambiguous reset semantics are designed. Do not interpret SQL UPDATE SET Balance = Balance + 10 as an input of 10 automatically. Expose the choice explicitly.

## 4. Temporal resolver subsystem

Every column stores a resolver ID, immutable resolver version, options, input type, state encoding version, result type, null policy and materialization mode. Standard SQL column type denotes the projected output type; custom input types can be separately declared. Initially implement MATERIALIZED only. VIRTUAL is a later opt-in.

| Resolver | State | Correction behavior |
|---|---|---|
| LATEST (default) | Latest effective input + logical order | Recompute latest if affected; older correction may do nothing |
| SUM | Typed sum, non-null count | Subtract old and add new if valid |
| COUNT | Count of qualifying non-null inputs | Adjust presence/null status |
| AVERAGE | Sum + count | Correct both; define rounding |
| MIN/MAX | Ordered multiset or replay | Remove/insert; recompute if required |
| FIRST | Earliest effective input/order | Recompute if affected |
| CUSTOM | Versioned user-defined state | Incremental correction if supported; otherwise replay |
| Moving average / compound growth | Ordered state | Replay affected suffix or use valid summaries/checkpoints |

For ordinary aggregate-style resolvers, ignore NULL contributions by default except LATEST, which preserves explicit NULL; define empty SUM/AVG/MIN/MAX/FIRST as NULL and COUNT as zero (NOT NULL constraints may restrict results). Use checked arithmetic or explicit configured overflow policies. MONEY-like values should use decimal or fixed-scale integer, not binary float. Avoid nondeterministic float reductions unless explicitly documented. Stable order for non-commutative resolvers: logical Z ordering plus intra-revision input ordinal.

```csharp
public readonly record struct Contribution<T>(
    long RevisionId, int Ordinal, bool Present, bool IsNull, T Value);

public interface ITemporalResolver<TInput, TState, TResult>
{
    TState Initialize();
    TState Apply(TState state, Contribution<TInput> input);
    TResult GetGold(TState state);
    bool TryCorrect(
        TState state,
        Contribution<TInput> before,
        Contribution<TInput> after,
        out TState correctedState);
}
```

This sketch is a design contract, not final compilable engine code. Add a typed value/null representation, cancellation, immutable state or safe cloning, serialization hooks, capability declarations and context as needed. Supply a reference Fold implementation. TryCorrect may return false for unsupported situations; discard any candidate state and replay from the appropriate checkpoint. A false result or exception must not mutate published state. Ordered resolvers must never use a sum-like correction unless equivalence to replay is established. Periodic checkpoints must record resolver version and input frontier; an earlier amendment invalidates affected later checkpoints.

Custom resolvers:
- Begin with explicitly registered, trusted C# implementations via a registry; no arbitrary uploaded executable code or SQL eval.
- Define deterministic behavior: no network, wall clock, random input or hidden mutable external state in resolver evaluation. Pass explicit recorded parameters if needed.
- Persist immutable resolver IDs/versions and schema references. Changing implementation creates a new version and a controlled recomputation; historical queries pin the old resolver definition. If unavailable, fail clearly rather than substituting silently.
- Provide registration validation, type checks, serialization versioning, resource limits and differential tests against replay.
- Later implement a restricted expression language (typed, bounded, deterministic) for SQL CREATE RESOLVER. Do not expose arbitrary managed plugins to untrusted remote clients. Separate sandbox/process policy if required.
- Cross-row and cross-column dependencies belong to the relational derivation subsystem in section 6A. MVP temporal resolvers are per stable GTRI/column and consume that cell's ordered input history.

## 5. ETL, attempts and corrections

Batch metadata is orthogonal to the four axes. Logical batch identity identifies intended scope, execution attempt identifies each run, and a mapping associates output with Z and W coordinates.

### Batch and lineage model

- BatchDefinitionId, logical batch key (business interval, parameters, partition), pipeline version/content hash.
- ExecutionId, attempt number, idempotency key, observed source snapshot/watermark or immutable input artifact hash.
- Input snapshot IDs and dependency IDs; output scopes, stable source keys, source record fingerprints.
- Base gold snapshot, candidate revision/amendment IDs, status, row counts, input/output digests, diagnostics.
- Validation result, author/actor, approval/rejection, timestamp and commit metadata.

State machine: Created -> Running -> Staged -> Validated -> Approved/Promoted, or Failed/Rejected/Abandoned. Supersession relates a newly promoted attempt to an older effective attempt; old history is not deleted. Failed attempts must not become visible in XY. Keep diagnostics and provenance even if a failed staging payload is garbage-collected under an explicit policy.

### Rerun semantics

1. Initial batch writes one or more logical Z revision groups, staged privately. Persist stable contribution keys, matched GTRIs, scope and business time. Reconcile records against stable source identity (not mutable row position or an unverified recycled key); preserve GTRIs for matched records and allocate new ones for genuinely new records.
2. Validate and promote atomically; materialize outputs and publish a new gold snapshot.
3. Rerun same logical scope with a distinct ExecutionId. Compare rerun output with that batch's previous effective contribution set, not simply today's XY values.
4. Unchanged contributions require no new value storage; changed contributions amend matching Z revisions along W. Missing old keys become tombstone/retraction for that batch's contributions, not unconditional deletes of rows owned by others. New keys may be appended as a new Z group associated with the batch (or placed in the existing group's amendment with an explicit stable input order); define one deterministic mapping in MVP. Recommended: initial revision owns the batch input group; new keys in rerun are added under the same group's next sparse amendment.
5. Build amendment against a pinned parent accepted amendment. Never derive the new approved history implicitly from rejected attempts.
6. Recalculate affected cells according to their resolver, or replay/recompute affected dependent outputs. Unrelated batch contributions remain intact.
7. Validate, compare candidate base and scope ownership against latest gold, then atomically promote or reject/rebase explicitly.
8. Repeating the same idempotency key with identical content returns the previous committed result; a mismatched payload is a conflict, not a second contribution.

For MVP use snapshot replacement by declared exclusive table partition or explicit contribution ownership. Reject ambiguous ownership for replacement and conflicting writes. Different batches may contribute to the same SUM cell when inputs are independently keyed and explicitly authorized; retract only the owned contribution. For LATEST, deterministic order governs authorized overlaps; ownership still prevents reruns deleting others' data. Do not blindly restore a whole old database state. Business date is not a revision coordinate.

### Dependency awareness

Retain lineage: which exact input snapshots/partitions/watermarks did each derived batch consume? On historical correction, invalidate dependent outputs if their declared inputs changed. MVP records stale dependencies and blocks promotion of a composite dataset if consistency policy requires it. A later scheduler can rerun them in DAG order; use explicit cycle rejection and retry/idempotency rules. Do not claim the database can infer arbitrary external pipeline semantics. External side effects cannot be rolled back by a DB transaction; use a transactional outbox/deduplication if integrating delivery.

Distinguish raw/cleaned/business data layers (bronze/silver/gold warehouse convention) from authoritative snapshot pointer GOLD; each data layer can have its own approved dataset or channel. MVP uses one database-wide GOLD pointer.

## 6. Snapshots, consistency and history access

Gold snapshot is an immutable manifest: SnapshotId, CommitId, parent snapshot, schema version, resolver versions, approved revision/amendment selectors, root pages/segment references, resolver-state roots, validation/provenance and publication timestamp. Use copy-on-write persistent maps or indexed manifests so publication doesn't copy all data or all revision selectors. The current catalog holds a single atomic pointer to the manifest.

A query pins the snapshot at statement start; a transaction can pin it longer. Table references with explicit snapshots/revisions may intentionally differ but each is independently pinned for the entire statement. Resolve GOLD or LATEST once per statement, not for each row. Current scans read XY, without traversing Z/W.

Two independent historical coordinates matter:
- Logical cutoff Z, plus selected amendment view, answers "what is the effective state up through this business revision?"
- Knowledge cutoff (GoldSnapshotId/CommitId) answers "what did we actually know/approve then?"

Approval events, not bare commit ordering of staging writes, determine gold. A historical query with a knowledge cutoff cannot see an amendment approved afterwards. A later correction never mutates an old gold snapshot. Retain old pages and definitions needed for that snapshot. A rejected attempt may be inspected explicitly in an authorized staging view but never through normal GOLD reads.

If rollback is requested, publish a new approved snapshot or retraction/amendment with provenance. Do not rewind globally increasing CommitId or destroy history. Retention and legal erasure policy are explicit later features; never silently prune protected history.

## 6A. GTRI relations, temporal joins and relational derivation

### Relationship model

Keep ordinary SQL PK/unique/FK constraints and junction tables as the baseline. Bind declared foreign-key references to stable GTRIs in the selected snapshot, maintaining their user-visible key projection. Updating a primary or unique key must obey ON UPDATE rules; no silent retargeting when a business key is reused. Arbitrary SQL equality joins still compare their specified values; do not silently convert all equal-key joins into identity joins. Composite keys, nullable keys and cardinality have explicit constraint semantics.

A relationship is a versioned record with a GTRI, source/target GTRIs, relationship type ID, and optional property columns. Store one-to-many links as typed FK columns plus indexes; many-to-many links use specialized junction tables with GTRI endpoints and their own Z/W history. Declarative relationships are a later ergonomic layer on these tables, not another storage axis or an independent source of truth. Use forward and reverse indexes on endpoints, pinned to the same snapshot. Validate endpoint existence, allowed table/type, uniqueness and cardinality on promotion. Default referential deletion policy is RESTRICT; CASCADE/SET NULL, where supported, create explicit audited mutations in the same transaction. Changes to history must never rewrite a published older snapshot.

### Relationship resolution policies

| Policy | Endpoint state |
|---|---|
| SNAPSHOT (default) | Use the query's pinned consistent snapshot and logical cutoff, if any |
| GOLD | Use current approved snapshot pinned at statement start; deliberate cross-view reference |
| PINNED | Capture exact target GTRI and immutable snapshot at link creation |
| BUSINESS_TIME | Resolve the target effective interval for an explicitly provided date under the pinned knowledge snapshot |
| CUSTOM | Future trusted, deterministic, versioned relationship selector |

Relationship identity and endpoint version resolution are distinct from the temporal column resolver. Use explicit syntax such as RELATION RESOLVE rather than overloading a column's RESOLVE SUM. BUSINESS_TIME requires explicit effective intervals and a defined overlap/gap policy (default reject overlapping intervals; missing target is NULL only for nullable relationships, otherwise a validation error). Pin and retain exact snapshots for PINNED links. Referencing a current product price is not the same as changing a historical invoice's agreed price; authoritative transaction facts belong on the order record.

Initially enforce referential integrity on the candidate gold snapshot atomically across all affected tables; later add historical interval integrity checks for declared temporal FK constraints. Historical reads must distinguish a genuinely absent endpoint from a deleted or corrected record; never bind a deleted record's former key to an unrelated GTRI.

Proposed syntax (later phases):
```sql
CREATE TABLE Orders (
    OrderId BIGINT PRIMARY KEY,
    CustomerId BIGINT REFERENCES Customers(CustomerId)
        RELATION RESOLVE SNAPSHOT,
    ProductId BIGINT REFERENCES Products(ProductId)
        RELATION RESOLVE PINNED,
    OrderDate DATETIME,
    Quantity INT,
    UnitPrice DECIMAL(18,2)
);

SELECT SYSTEM_GTRI, CustomerId FROM Customers;
SELECT * FROM RECORD(10025) AT REVISION 42;
SELECT * FROM RELATED(10025);

CREATE RELATIONSHIP EmployeeProjects
    FROM Employees(EmployeeId)
    TO Projects(ProjectId)
    CARDINALITY MANY_TO_MANY (
        Role VARCHAR(100) RESOLVE LATEST,
        HoursWorked DECIMAL(18,2) RESOLVE SUM
    );
```

RECORD and RELATED are proposed table functions; their binder must define a known schema or require a table/type filter for statically typed SQL results. They enforce visibility and snapshot/authorization rules. The basic FK/junction table model comes first.

### Derived columns and dependency graph

Distinguish stored LATEST columns, temporal-fold columns (SUM etc. over their own contributions), and relationally derived columns (expressions over other columns or related records). Derived columns are read-only by default, materialized in XY, and version their definition. Their materialized outputs are derived from a consistent snapshot; they are not new source contributions accidentally folded back into the resolver.

Example proposed syntax:
```sql
CREATE TABLE Customers (
    CustomerId BIGINT PRIMARY KEY,
    Name VARCHAR(200),
    LifetimeSales DECIMAL(18,2)
        DERIVED FROM SUM(Orders.Total)
        WHERE Orders.CustomerId = CustomerId
        MATERIALIZED
);
```

The binder must disambiguate outer/inner references; prefer a structured expression AST or materialized view definition for implementation. Consider Orders.Total as an explicitly declared stored or derived fact, not implicitly linked to the current product price. For a customer's order amounts $250 and $150, LifetimeSales = $400. If a historical rerun corrects the first order to $275, recompute the affected total to $425.

Persist definition-versioned dependency edges with input table/column/relationship identities, target outputs, input snapshot, and invalidation policy. Build a DAG and reject calculation cycles initially (ordinary cyclic FKs are a separate concern). Compute affected GTRIs through reverse indexes, aggregate or replay only necessary inputs where valid, and topologically evaluate candidate outputs before atomic publication. If a source-to-target relationship changes, invalidate both old and new target groups. Add/retract/delete and schema changes also invalidate dependencies. Use full recomputation as the correctness oracle and fallback; complex expressions may require broader work. Failed derived computation aborts promotion rather than exposing inconsistent gold. External ETL dependencies remain explicit lineage, not inferred automatically.

Do not let materialized derivations create user-contributed Z events or recursively feed themselves. Persist derived changes/provenance as a distinct system-generated history/cache with the input snapshot and definition version so historical results are reproducible. All declared derivations and indexes for a promoted snapshot must match its effective inputs.

## 7. Zeraxis SQL dialect (proposal)

Implement a documented subset with deterministic semantics. Prefer ordinary SQL where possible. All extensions below are proposals, and unsupported forms must produce actionable errors rather than misleading results.

```sql
CREATE TABLE Customers (
    CustomerId BIGINT PRIMARY KEY,
    Name VARCHAR(200) RESOLVE LATEST,
    Balance DECIMAL(18,2) RESOLVE SUM MATERIALIZED,
    HighestReading DECIMAL(18,2) RESOLVE MAX,
    CurrentStatus VARCHAR(40)
);

-- Current gold, default:
SELECT * FROM Customers;
SELECT * FROM Customers AT SNAPSHOT GOLD;

-- Exact previously approved knowledge state:
SELECT * FROM Customers AT SNAPSHOT 50;

-- Effective history through logical Z=10 under pinned current gold:
SELECT * FROM Customers AT REVISION 10;

-- Same cutoff under earlier knowledge:
SELECT * FROM Customers AT REVISION 10 AS KNOWN AT SNAPSHOT 50;

-- Explicit contributions/corrections (not aggregate output):
SELECT *
FROM HISTORY(Customers, 'Balance')
WHERE SYSTEM_REVISION = 10 AND SYSTEM_CORRECTION = 0;

-- Compare approved snapshots using ordinary relational semantics:
SELECT a.CustomerId, a.Balance AS CurrentBalance,
       b.Balance AS PreviousBalance,
       a.Balance - b.Balance AS Difference
FROM Customers AT SNAPSHOT GOLD AS a
JOIN Customers AT SNAPSHOT 50 AS b
  ON a.CustomerId = b.CustomerId;

-- Later ergonomic expression-level lookup:
SELECT CustomerId, Balance AS GoldBalance,
       VALUE_AT(Balance, REVISION => 10) AS HistoricalBalance,
       CONTRIBUTION_AT(Balance, REVISION => 10, CORRECTION => 0)
           AS OriginalInput
FROM Customers;
```

VALUE_AT projects a resolved output along Z; CONTRIBUTION_AT reads an actual input at a specified Z/W; a cell can have multiple contributions per revision, so define keyed/ordinal input lookup or return rows via HISTORY, rejecting ambiguous scalar calls. Expression-level lookup uses the driving row's stable identity; absent historical rows produce NULL or a documented absent marker for a history API. This must not silently invent matches by mutable key. Standard joins handle selected row populations explicitly.

System relations/views expose commits, revisions, amendments, snapshots, batch runs, resolver versions, row lifecycle and lineage. HISTORY emits actual changes (not every dense coordinate), with input operation, value, present/null flags, commit and approval identifiers. CHANGES(table, snapshotA, snapshotB) returns net record differences and tombstones; a distinct history mode returns intermediate events. Do not conflate a net diff with event stream.

Illustrative write/promotion extensions (start with C# API; SQL parser support later):
```sql
BEGIN BATCH 'DailySales' FOR BUSINESS_DATE '2026-12-24'
    MODE REPLACE;
-- Scoped source staging and explicit contribution operation:
CONTRIBUTE INTO Sales (SaleId, Amount) VALUES (1, 250.00);
COMMIT BATCH; -- durable candidate, NOT gold publication

VALIDATE ATTEMPT 104;
PROMOTE ATTEMPT 104 TO GOLD;

-- Trusted resolver plugin / restricted expression language (later):
CREATE RESOLVER RangeOfValues
AS MAX(HISTORY.VALUE) - MIN(HISTORY.VALUE);
```

Start SQL with tokenization, AST, binding, typed expressions, logical/physical plan and execution. Parameter binding, three-valued NULL logic, constraints on candidate output, stable order only with ORDER BY, grouping, joins, pagination and meaningful errors. Implement ordinary writes against LATEST by default; unsupported transactional SQL surfaces must fail. Prioritize ADO.NET embedding later (DbConnection/DbCommand/DbDataReader/DbTransaction and parameters), then optional wire protocol or integration adapters. No claim of PostgreSQL/T-SQL compatibility.

## 8. Physical storage, durability and performance

Logical axes do not require a dense array or per-cell managed object graphs. Organize by table/partition/column pages. Use an in-memory reference backend first, sharing contracts with a persistent backend.

Suggested data structures:
- Gold column segments (typed arrays, null and tombstone bitmaps), primary key index, GTRI -> physical slot indirection and compact local row offsets.
- Snapshot-aware FK, relationship adjacency and reverse dependency indexes over compact numeric identities; keep endpoint and reference indexes consistent with gold pages.
- Sparse Z event segments ordered/indexed by cell and logical revision plus global CommitId.
- Sparse W amendment segments keyed by (revision, amendment, cell, input ordinal); parent pointers and retractions.
- Resolver state pages (e.g. sum + count); per-cell and segment checkpoints.
- Append-only commit/candidate log, immutable manifests, transactional catalog/schema metadata.
- Batch scope index and contribution key -> revision mapping; reverse lineage index.
- Optional separate before-image segments for fast historical LATEST queries. They are derived caches valid against a specific snapshot/approval frontier, not competing truth.

File format: documented magic/version, fixed endian, codec/version IDs, page/segment lengths, checksums, schema/ID encoding, bounds checks; unknown versions fail closed. Never deserialize arbitrary CLR objects from untrusted files. Use safe typed serialization. Persist checksums and test partial writes. Consider 4–64 KiB pages in prototype, benchmark rather than locking a size prematurely. Compression follows measurement: delta/varint for monotonic coordinates, dictionary encoding for strings, bitmaps for null/changed/deleted, RLE and optionally general codecs. Keep typed random access where needed.

### XY layout: columnar row groups and pages

Use table/partition row groups with aligned logical row slots across all columns. Initial benchmark candidate: 65,536 slots per group, allowing a 16-bit local slot index (0–65,535). Group size is configurable and persisted; smaller groups may suit sparse/random writes. A group contains a GTRI array, row-existence bitmap, typed column segments, validity bitmaps, variable-length offset/data pages, statistics and resolver-state segments. Keep a distinction between logical row groups and physical I/O pages (initial benchmark candidates 4, 16, 64 KiB); changing a cell must not require copying a whole row group. Fixed-width typed buffers, dictionary IDs and compact offsets keep hot scans contiguous; decode only projected columns. No per-cell object or duplicated GTRI in each value array.

A snapshot manifest maps logical group/column/page keys to immutable physical page references. Batch writes build replacement/delta pages privately, share unchanged pages and publish a new root atomically. Benchmark the copy-on-write amplification tradeoff versus a compact bounded delta buffer; if overlays are introduced, they are materialized XY storage, not replay of the historical log. Cap overlay depth and compact predictably. Define page pinning, buffer ownership, eviction, read-ahead and concurrent reader safety. A full-column scan with a growing Z/W history must perform no reads from the history store.

### Global record directory

GTRI is the stable logical identity. A snapshot-aware directory resolves GTRI to table ID, row group ID, local offset and lifecycle state. Consider a paged direct-address radix/directory for monotonic densely allocated IDs, sparse mapping for reserved holes, and an in-memory hash index as reference. Do not allocate a dense array sized by the maximum GTRI. Physical fields are implementation-specific and not public identities. Example locator: uint TableId, uint RowGroupId (or wider if required), ushort LocalOffset, ushort Flags; serialize field by field rather than dumping a CLR struct. Measure directory memory and page residency.

Never reinterpret historical slot numbers using a current group layout. History segments using local offsets reference an immutable group-layout ID with a retained GTRI mapping, or encode GTRIs directly. Compaction can relocate current records but must preserve historical identity. Store monotonic allocation state durably before issuing reserved IDs and validate it on recovery. Directory, row lifecycle, PK/FK indexes and XY pages must be published from the same snapshot.

### Z and W segment encoding

Z segments store original input operations/contributions, revision IDs, stable ordinal/input identity, and typed value payloads; W segments store sparse correction overlays on a particular revision and accepted parent amendment. Separate payloads from secondary index references. Preserve original values, nulls, retractions, missing values and correction provenance. Effective-history selection respects both logical cutoff and knowledge snapshot; rejected W branches never leak. A rerun diffs stable contribution keys, retains unchanged payloads, writes changed/add/retract operations, and materializes affected gold. The W overlay must not duplicate a whole Z revision.

Partition historical segment encoding by table, row group, column and revision/amendment batch. Offer codecs for raw fixed-width, sorted sparse offsets, delta/varint offsets, fixed bitmaps, run-length and bit packing; dictionary encoding for recurring values. Require deterministic decode with explicit counts/lengths and bounds validation. For 65,536 positions a fixed bitmap costs 8,192 bytes; sparse 16-bit offsets cost 2 bytes per changed slot, crossing at 4,096 positions (6.25%) before headers/values. Choose codecs using measured serialized total bytes, decode speed and random-access needs; this threshold is illustrative, not universal. Multiple contributions per cell may require additional ordinal indexing; a bitmap alone cannot encode multiplicity. Keep raw fallback when compression expands data, and use independent block compression only where appropriate. Test all codecs against the reference engine and fuzz malformed input.

### Mandatory and optional indexes

| Logical key/orientation | Purpose | Initial structure or candidate |
|---|---|---|
| GTRI -> locator | Direct record and lifecycle lookup | Paged directory or reference map |
| Table / primary or unique key | Key constraints and equality/range lookup | B+ tree or sorted immutable runs |
| GTRI / column / Z / ordinal | Per-cell ordered contribution history | Sorted sparse index; binary search |
| Z / table / group / column | Changes from a revision | Segment directory |
| Z / W / input key | Audit and amendment lookup | Immutable overlay directory |
| Batch / contribution key | Idempotent replacement and scope | Persistent keyed map |
| GTRI endpoints (both directions) | FK navigation, joins, graph traversal | Adjacency or sorted edge indexes |
| Dependency / input identity | Invalidation and affected outputs | Reverse dependency index |
| Table / column / value | Secondary predicates | Optional B+ tree, hash or bitmap |
| Segment min/max, null count, value stats | Predicate pruning | Zone maps; optional Bloom filter |

Index entries reference shared immutable payloads, not duplicated full values. Current indexes are root-pinned to the same gold snapshot as the underlying values; history indexes must filter by approval/knowledge snapshot, not merely revision number. For Bloom filters and zone maps, conservatively skip only if a match is impossible; unsupported collations, floating NaNs and null semantics must not cause false negatives. Rebuild derived indexes from the durable source; primary constraints and catalog consistency must be maintained during promotion. Start with simple ordered indexes and only add optional secondary indexes when workloads justify their cost. Support equality, range and historical access paths without pretending arbitrary dimensional slices are constant time.

### Resolver acceleration and checkpoints

Cache resolver state in XY pages; SUM/COUNT and AVG (sum/count) may correct in constant time for compatible operations. For mergeable associative resolver states, consider revision-range summary trees (preserve chronological order for noncommutative merges); invalidate/replace only affected nodes on amendment, preserving snapshot versions. For MIN/MAX, maintain suitable multiset or replay. For an ordered nonmergeable resolver, replay from the nearest valid checkpoint before the amended input. Checkpoints are keyed by resolver version, effective history frontier and knowledge snapshot; earlier corrections invalidate affected successors.

Expose capability flags (incremental update, correction, retraction, associative merge, range query, ordering required) only with tested semantic contracts. A claimed optimization must be equivalent to the deterministic full-fold oracle, including overflow, nulls, retractions and ordering. Test randomized corrections and fallback when a capability declines. Never use a range-summary strategy for arbitrary user code just because it is labeled custom.

### File organization and tiering

Start with a directory-backed database, one logical database identity and atomic commit root. Example names are illustrative, not a frozen wire format:

```text
MyDatabase.zrx/
  database.zrx             # metadata, format/version, database ID
  catalog/                 # immutable schema/catalog packs
  gold/                    # immutable XY column/page packs (.zxy)
  revisions/               # Z contribution segment packs (.zz)
  amendments/              # W correction segment packs (.zw)
  indexes/                 # GTRI, PK, FK, temporal and other index roots
  resolvers/               # state/checkpoint packs
  snapshots/               # immutable root manifests
  batches/                 # batch metadata and lineage
  transactions/            # append-only durable commit decisions
```

Use bounded-size segment pack files holding many pages/revisions, not millions of single-record files. Reference packs by stable IDs, checked offsets, lengths and checksums. Keep staging in a database-owned area; clean unreferenced candidate files only after recovery and reachability/pin checks. Define naming, file creation and metadata flush semantics for supported OS/filesystems before durable acknowledgment. Do not rely on a directory rename or file replacement alone for multi-file commit durability. An initial deployment keeps all required data on one local volume. Hot/cold placement (NVMe, SSD, HDD, remote archive) is later work; migration must maintain manifests and reader pins, verify bytes, and retain originals until the new mapping is durable. Archive unavailability must produce a clear error, not silently incomplete historical results.

### Configurable storage profiles

Initially implement one HYBRID profile optimized for ordinary current reads, scans and ETL. Later expose TRANSACTIONAL, ANALYTICAL, ETL and ARCHIVAL profiles as policy presets over the same logical format and correctness contract. Proposed SQL only:
```sql
CREATE TABLE Customers (
    CustomerId BIGINT PRIMARY KEY,
    Balance DECIMAL(18,2) RESOLVE SUM
) WITH (STORAGE = HYBRID, ROW_GROUP_SIZE = 65536, COMPRESSION = ADAPTIVE);
```
Persist effective configuration per table/group; configuration changes may require a controlled rewrite, never reinterpret existing bytes. Treat page/group sizes, codecs, index choices, write-buffer limits and cache budgets as benchmark-driven defaults, not universal requirements.

### Atomic durability protocol (persistent milestone)

Single writer initially, pinned concurrent readers. Write immutable candidate segments and manifests, flush durably; append and flush one commit decision that references verified roots with checksums; only then publish in-memory gold pointer/acknowledge. Define an OS-appropriate durable root or replayable commit log and test torn writes and metadata persistence. On open, find last valid complete committed record, validate referenced roots, ignore or quarantine uncommitted tails and recover without reapplying committed changes. Never report durable success before persistence. Separate candidate durability from promotion durability. Compaction cannot remove data required by pinned readers, retained snapshots or audit obligations. Add multiple-writer optimistic concurrency, lock/index strategy and isolation tests only after the single-writer protocol is solid.

Performance: column scans on XY should not access history. Use vectorized batches/SIMD when supported and benchmarked, scalar fallback, pooling, predicate pushdown and segment stats. Record baseline throughput and memory before optimization. Historical cell lookup target O(log n) for indexed revision lookup, where n is relevant history count; replay cost depends on resolver. Do not promise constant-time arbitrary historical queries or compression ratios. Benchmark full scans, random reads, append, sparse amendments, large batch reruns, snapshot creation, cold reopen, and history retrieval.

### .NET 10 performance engineering

Target net10.0 / C# 14, Release builds and portable x64/Arm64 execution. Use checked safe APIs by default; permit unsafe code in narrowly scoped, reviewed hot-path components where measured benefit warrants it. Use explicit bounds/alignment/lifetime rules, checked lengths for disk parsing, and scalar fallbacks for intrinsics. Avoid per-cell object graphs, boxing, LINQ/iterator allocations and virtual dispatch in scan loops. Favor typed column buffers, Span<T>/ReadOnlySpan<T>, Memory<T>, ArrayPool<T>, UTF-8 parsing, and generic/specialized vector kernels. Separate public ergonomic APIs from tight storage/compute paths. Use unmanaged buffers only where measurable, with SafeHandle or explicit disposal. Do not assume NativeAOT is faster than tiered JIT/PGO for long-lived queries; benchmark both and preserve plugin compatibility. Keep persistent encodings independent of CLR struct layout.

Join operators: direct GTRI lookups for declared FK navigation and suitable indexed joins, hash join for general equality, sort-merge for sorted inputs, index nested-loop for selective lookup, bitmap filters and adjacency traversal for graph-like queries. Preserve SQL NULL, duplicate and outer-join semantics; the planner must not replace a general value join with an identity join unless equivalence is proven. Add cardinality stats, cost-based choices later, and bounded memory/spill behavior for large joins.

Benchmark using BenchmarkDotNet or documented equivalent. Compare against reference engine and established relational/analytical databases on like-for-like workloads and durability settings; record hardware, runtime version, data distribution, throughput, p50/p95/p99 latency, allocations, peak resident memory, and bytes on disk. Include gold scans with growing history, FK/adjacency traversal, varied join selectivity, corrections, batch reruns and derived refresh versus full recomputation. Set numerical targets after establishing reproducible baselines rather than making unsupported speed claims.

## 9. Proposed .NET solution and dependencies

```text
ZeraxisDB.sln
  src/
    Zeraxis.Core/           Typed values, identifiers, catalog, schema contracts
    Zeraxis.Resolvers/      Built-in resolvers, registry, replay and state codecs
    Zeraxis.Storage/        In-memory and disk backends, pages, indexes, log
    Zeraxis.Engine/         Transactions, snapshot manager, gold publication
    Zeraxis.Sql/            Lexer, parser, AST, binder, plans, execution
    Zeraxis.Etl/            Batch lifecycle, idempotency, validation, lineage
    Zeraxis.Relations/      FK metadata, relationship indexes and temporal navigation
    Zeraxis.Derivation/     Dependency DAG, derived computation and invalidation
    Zeraxis.Client/         Embedded public API, eventual ADO.NET provider
    Zeraxis.Cli/            Commands, SQL REPL, diagnostics
  tests/
    Zeraxis.Core.Tests/
    Zeraxis.Resolver.Tests/
    Zeraxis.Storage.Tests/
    Zeraxis.Engine.Tests/
    Zeraxis.Sql.Tests/
    Zeraxis.Etl.Tests/
    Zeraxis.Relations.Tests/
    Zeraxis.Derivation.Tests/
    Zeraxis.Integration.Tests/
  benchmarks/
    Zeraxis.Benchmarks/
  docs/
    ARCHITECTURE.md
    SQL_DIALECT.md
    STORAGE_FORMAT.md
    RESOLVER_CONTRACT.md
    ETL_SEMANTICS.md
    DECISIONS.md
    IMPLEMENTATION_STATUS.md
```

Keep dependencies acyclic: Core <- Resolvers, Storage, Relations and Derivation <- Engine <- SQL and ETL <- Client/CLI. Relations and Derivation expose implementation contracts and must not depend on Engine; Engine orchestrates their atomic publication. SQL/ETL are siblings and call Engine through contracts. Start with fewer physical projects if necessary, preserve boundaries, split when justified. Core must not depend on SQL or storage internals. No hidden database used as a substitute for implementing the engine; a reference dictionary backend is acceptable for tests and MVP. Prefer xUnit or equivalent existing test framework. Provide disposable engine/session objects, structured result/errors and cancellation on long operations.

## 10. Implementation phases and gates

| Phase | Deliverable | Completion gate |
|---|---|---|
| 0 | Repo inspection, ADRs, solution skeleton, typed contracts | Clean build, test command, confirmed terminology |
| 1 | Reference in-memory engine: tables, GTRI allocation/catalog, LATEST, SUM, Z/W, snapshot pinning | End-to-end demo and all oracle tests below; gold reads materialized |
| 2 | Batch staging, scoped replacement, idempotency, atomic approval and validation | Rerun demo including add/update/retract, failure isolation, unaffected later batch |
| 3 | Directory-backed immutable packs, column pages, GTRI directory, sparse Z/W indexes, commit log, reopen, snapshot retention | Crash/fault injection, checksum errors, round-trip, old snapshots unchanged; stable historical GTRI lookup after page relocation |
| 4 | SQL subset + explicit history/snapshot queries | SQL demo equivalent to C# demo; joins, nulls, invalid syntax and constraints tested |
| 5 | Resolver extension API, AVG/COUNT/MIN/MAX, replay/checkpoints, schema versions | Incremental-vs-replay differential tests, schema pinning |
| 6 | Snapshot-aware FKs, relationship indexes, derived column DAG, lineage and stale dependency surfacing | FK/key-reuse tests, atomic derived refresh, correction of old order totals, dependency cycle detection and full-fold parity |
| 7 | Adaptive codecs, index/zone-map pruning, resolver summaries, vectorized joins and SIMD benchmarks | Baseline comparison with no correctness regression; measured page/group/codec tradeoffs and history-independent gold scans |
| 8 | Optional ADO.NET, concurrent writers, restricted custom expressions, scheduler | Separate ADRs, security and isolation tests, compatibility documentation |

Avoid making all phases prerequisites to the first working deliverable. Implement one vertical slice at a time. Every milestone must build and run tests before moving on. Explicitly record limitations; don't stub an operation that returns success without doing the work. For the initial iteration implement in-memory phase 1, not the full SQL or disk engine.

### First executable vertical slice

1. Create a table with ID, Name (LATEST), Balance (SUM).
2. Insert a row, initial balance contribution 100, then contributions 20, 30, 25 in separate Z revisions; read materialized gold 175.
3. Capture snapshot S1. Stage a W1 amendment of Z1 from 20 to 25; assert gold is still 175 before promotion.
4. Approve and promote; assert S2 gold = 180; S1 = 175. Historical cutoff Z1 under S2 = 125 and under S1 = 120; original contribution remains 20; amended input 25.
5. Repeat with LATEST absolute values [100,120,150,175]; amend revision 1 from 120 to 125, current gold still 175.
6. Reject W2 and assert no gold change; approve a subsequent candidate against the correct accepted parent.
7. Add row lifecycle tests, missing/null/zero behavior and same-key reinsertion (new GTRI), primary-key change (same GTRI), and separate tables sharing the same business key (distinct GTRI). Extend with a real batch rerun and a SQL CLI example.

## 11. Test strategy and invariants

The reference oracle is an intentionally simple immutable list of effective contributions and a deterministic full fold. Compare optimized readers/materializers against the oracle after each approved mutation/correction. Generate randomized histories, including sequential and out-of-order amendments to older Z revisions (not out-of-order new Z inserts), retractions, nulls, rejects and restarts.

Minimum acceptance cases:
- GTRIs globally unique across tables; immutable on key change; durable allocation/reopen, no reuse on deletion, retry or failed transactions; old snapshots resolve historical identity; matching reruns preserve identity.
- FK enforcement in candidate gold; deleted/reused target key does not silently rebind an old reference; nullable/composite keys, update/delete policy, PINNED vs SNAPSHOT vs BUSINESS_TIME semantics; bidirectional edge-index consistency.
- Derived aggregate correction, changed relationship moves amount between old and new groups, retraction, invalid expression, cycle detection, full recomputation parity and atomic publication.
- Ordinary LATEST writes, reads, DELETE and historical row existence; no history traversal in current read (instrument storage accessor).
- SUM and LATEST example above; repeated W amendment, amendment parent/pinned approval; correction to non-latest LATEST state, correction of oldest and newest SUM contribution.
- Incremental vs replay for SUM, AVG, COUNT, MIN/MAX (remove the extremum), FIRST, ordered custom resolver and empty histories.
- Batch replacement with fewer, more and changed records; scope enforcement; same idempotency key repeated; same key with different payload rejected; W correction of one batch preserves other batches.
- Atomic multi-table promotion; validation failure; readers pin old snapshot; stale candidate conflict; rollback by new snapshot.
- Snapshot as-known vs logical Z semantics, exact W audit reads; rejected attempts excluded from normal history resolution.
- Schema rename, type/resolver version change, schema snapshot binding, old immutable catalog.
- Persist/reopen identical snapshot and resolver state; crash before/after commit marker; disk write failure, corrupt record, torn page; no half promotion or double count.
- SQL comparison against C# API; parameter binding, projection, joins, grouping, ORDER BY, NULL, overflow, unsupported syntax and bounds.
- Benchmarks comparing gold-only scan to history scan, sparse vs dense value storage with metadata included, both LATEST and aggregating resolver workloads.
- Storage round-trips for each supported encoding and malformed/truncated input rejection; sparse/bitmap crossover measurement including headers and actual decoding cost.
- Page copy-on-write reuse and write amplification; immutable group mapping survives compaction and snapshots; uncommitted or unreachable packs reclaimed only when safe.
- Index queries and zone-map pruning compared to full reference scans (including NULL and collations); both historical orientations return consistent data under pinned approval views.
- Historical range summaries and checkpoint invalidation compared with deterministic replay, including noncommutative ordering.
- Measure gold scan throughput and history-store reads with fixed current data and increasing history; benchmark memory/cache limits, row group sizes, disk pages, cold/warm reads and bulk versus sparse corrections.

Document reproducible commands (dotnet restore/build/test; CLI demo), seed property tests and keep fixtures small. Add structured metrics: revisions/corrections, number of materialized changes, replay/checkpoint hits, batch statuses, logical/physical bytes, reader pin counts and commit latency.

## 12. Non-goals and open decisions

Not a production-ready database at phase 1. Defer distributed consensus/sharding, network SQL server, arbitrary untrusted plugin execution, full ANSI SQL compatibility, automatic inference of external dependencies, background scheduling, branches/fifth dimension, virtual per-query gold, time travel after explicitly configured retention, and GPU execution. Use .NET built-ins initially; evaluate dependencies/licensing explicitly.

ADRs to make before corresponding implementation:
- GTRI global identity is decided; ADR covers durable allocation, primary-key update/reuse, catalog mapping, column scope, and contribution ordinal/batch input key encoding.
- Relationship resolution and integrity policy details, derived expression grammar, dependency invalidation and index layout; static typing of RECORD/RELATED functions.
- Data types, decimal precision/scale, NULL/empty semantics, constraints across resolved values.
- Logical revision order vs business/effective time for backdated *new* inputs; MVP append-only new Z.
- Whether non-LATEST assignments support reset boundaries and how retractions affect them.
- Manifest and directory pack file format, crash atomicity on supported OS/filesystems, reachability/retention policies.
- Physical page size, group size, GTRI directory layout, codec thresholds, immutable history slot mapping, index structure and cache/compaction budgets: select by benchmark; format-version all persisted choices.
- Resolver registry security and version migration; deterministic expression language.
- SQL exact grammar for snapshot/history syntax and batch writes; staging visibility/access policies.
- Authentication/authorization/audit actor identities before exposing any multi-user server.

## 13. Definition of success

A normal SQL user can query authoritative data without understanding Z or W. An ETL engineer can rerun an old batch, inspect originals/corrections, validate before publication, and reproduce a previously approved report. A schema designer can declare temporal semantics per column rather than rebuilding them in every job. A reader of GOLD sees an efficiently materialized consistent snapshot. Corrections are sparse, deterministic and auditable, with exact knowledge-time semantics.

Build the simplest correct engine demonstrating these properties first. ZeraxisDB's advantage is the combination of materialized gold, amendments to history, declarative column resolution and replacement-safe ETL, not a claim that arrays, audit history or aggregation individually are novel.

### Suggested prompt for Codex

> Read this plan and inspect the repository and local instructions. Implement phase 0 and phase 1 first. Use a simple deterministic in-memory reference implementation targeting .NET 10/C# 14, with GTRI, explicit contribution operations, immutable Z/W history, versioned resolver definitions, and atomic gold snapshots. Implement LATEST and SUM plus a C# API and automated tests for the exact examples in section 10. Do not start a full SQL parser or persistent file format until the vertical slice is correct. Update the implementation status and ADRs, run the build and tests, report any assumptions or unresolved issues, and propose the next smallest milestone.
