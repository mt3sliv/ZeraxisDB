# ZeraxisDB durable format v1

This section specifies the implemented format through Phase 6. The original design proposal is preserved below for comparison. The earlier PageStore, PageHeader and Manifest experiments are standalone APIs. Their 22-byte headers and simple manifests are not database files. There is no automatic conversion of the previous empty demo packs or JSON output.

## Open and operate

Use a new or empty directory on one local volume. PersistentDatabase opens an existing database or creates one. InMemoryEngine.LoadFromDirectory opens existing files only. SaveToDirectory exports an independent copy with a new database ID to a new or empty directory. It never replaces an existing database. The export must have a complete seal before it can open. Close the writer before reopening. Do not manually replace one file or copy the files separately while writes are occurring.

One process holds both files exclusively. Threads can pin immutable GoldSnapshot views. Normal open rejects corrupt committed data. After closing the writer, PersistentDatabase.OpenLastValid can inspect the verified prefix when a later physical record fails validation. This always opens read-only, even on a healthy store. Check RecoveryWarning. Never assume the most recent acknowledged state survived media damage. Header mismatches, unsupported schemas, malformed decoded structures and an incomplete export fail closed. Restore from a known good copy for continued operation. Saving a verified prefix to a fresh directory creates a separate database and cannot recover missing decisions.

## Wire conventions and limits

All integers are little-endian. Byte offsets are zero-based. All hashes below are seed-zero xxHash64 stored as little-endian unsigned 64-bit integers. Checksums detect accidental corruption and provide no authentication. GUIDs use the 16 bytes of Guid.ToByteArray with little-endian first 4, 2 and 2 byte fields and the remaining eight bytes in order. Timestamps are signed 64-bit UTC ticks since 0001-01-01, in 100 ns units. A flag is one byte, zero or one. Counts and byte lengths are signed 32-bit nonnegative integers unless stated otherwise. Strings use strict UTF-8 with byte length. Optional strings and GUIDs have a flag before their payload. Optional signed IDs and times use -1. GTRI zero denotes no target only in optional fields.

- Page size includes the header. Power-of-two values from 512 to 65,536 are accepted. Default 16,384.
- Group size ranges from 1 to 65,536 slots. Default 65,536. Both settings are pinned in the header.
- One pack is limited to 1 TiB. The changed data in a decision is limited to 256 MiB before the manifest. One logical block is limited to 64 MiB, a string to 8 MiB and a collection to 1,000,000 entries. Reference snapshots and indexes must fit memory. Oversized writes fail.
- DatabaseFiles.cs implements the physical layer. StateCodec.cs, StorageCapture.cs and StorageRecovery.cs define the field order of the logical records.

## File headers and decisions

Both database.zrx and pages.zpk begin with identical 64-byte headers.

| Offset | Field |
| --- | --- |
| 0 | ASCII ZRX1 |
| 4 | i32 format version 1 |
| 8 | database GUID |
| 24, 28 | i32 page and group sizes |
| 32 | export flag |
| 33–55 | zero |
| 56 | hash of bytes 0–55 |

The remainder of database.zrx is a sequence of fixed 64-byte decisions. Each record supplies the next root. No in-place root pointer is updated.

| Offset | Field |
| --- | --- |
| 0 | ASCII ZCM1 |
| 4 | i64 sequence starting at 1 |
| 12 | u64 previous decision hash, initially hash of all 64 header bytes |
| 20 | i64 exclusive committed pack end |
| 28 | i64 manifest offset |
| 36 | i32 manifest logical length |
| 40 | u64 manifest logical checksum |
| 48 | u64 GTRI high-water mark |
| 56 | hash of bytes 0–55 |

A zero locator reserves a strictly larger allocation frontier without changing the committed pack end. An offset of -1 with length and checksum zero seals a newly exported database. The sequence includes metadata decisions and reservations. It is distinct from the logical snapshot and publication ID. Reservations are flushed before an identity is released. Failed and abandoned work may leave gaps.

## Immutable pack and manifests

The pack contains contiguous blocks of variable-length page fragments. Each fragment has a 32-byte header followed by its payload. All but the last fragment use the maximum payload size. No padding is required.

| Offset | Field |
| --- | --- |
| 0 | ASCII ZPG1 |
| 4, 6 | u16 version 1 and u16 section |
| 8 | i64 absolute page offset, also the physical page ID |
| 16, 20 | i32 byte offset within block and fragment payload length |
| 24 | u64 checksum of header with this field zeroed plus payload |

A manifest payload holds i64 snapshot, u32 column high-water, u64 GTRI high-water, i32 count, then 38-byte entries. Each entry holds u16 section, two u64 logical keys, i64 absolute offset, i32 logical byte length and u64 hash of concatenated payload bytes. A decision covers only changed blocks. Unchanged entries inherit validated earlier roots. Entries must cover exactly the contiguous bytes from the preceding committed end to this manifest. Manifest fragments end exactly at the new committed end. A metadata-only decision retains the current snapshot ID. A publication increments it once.

| Section | Logical key and contents |
| --- | --- |
| 1 Gold | Slice start and column ID. Ordered slots, presence tags, materialized scalar and resolver count. |
| 2 Original, 3 Amendment | Z and W. Immutable actor, base, parent W, status, publication, optional execution and lifecycle, sparse inputs. Pending and rejected records do not enter an approved snapshot. |
| 4 Directory | Slice start and zero. Count then u16 local slot, table, primary key, i64 creation and optional deletion Z. Includes tombstones. Reconstructs GTRI and live primary-key maps. |
| 5 Catalog | Zero keys. Table count, names, column counts and definitions with u32 ID, name, byte kind, byte resolver and version string. |
| 6 History index | Z and W. Count then sorted u64 GTRI, u32 column, i32 ordinal, i32 position in the sparse inputs. Only approved entries update per-cell ordered history and revision heads. |
| 7 Batch | Execution GUID as two u64 words. Logical scope, supersession, output-key bindings, initial keys, fingerprints, dependencies and stale flags. |
| 8 Attempt | Execution GUID. Definition, retry identity, lineage, timestamps, digests, counts, decisions, diagnostics and result. Staged requests retain inputs. Validated attempts retain changes and proposed output map. |
| 9 Grants | Zero keys. Outstanding explicit reservations and immutable target sets. |
| 10 Manifest | Referenced by the decision record only. |
| 11 TableRules | Snapshot ID and zero. Optional Phase 4 catalog constraints, published with the catalog. |
| 12 SchemaChange | Snapshot ID and changed column ID. Payload is u8 version 1, i64 parent schema publication and table name text. |
| 13 Checkpoint | GTRI and column ID. Optional reusable immutable prefixes for this snapshot. |
| 14 RelationCatalog | Snapshot ID and zero. Full active relationship schema on schema publication. |
| 15 RelationData | Snapshot ID and zero. Canonical links and derived materializations. |

Section 11 starts with u8 version 1 or 2 and an i32 table count. Entries in ordinal table-name order encode the table and key names as text, a u8 key kind (0 Int64, 1 Text) and i32 key length. Each non-key column in ascending column ID order has a required flag followed by i32 maximum length, precision and scale. Section 5 supplies the column count. Zero length means unbounded and zero precision disables fixed point. BIGINT keys use canonical decimal strings in the directory. DECIMAL values use scaled i64 scalars, including for direct C# and ETL writes.

When any column uses UNIQUE or DEFAULT, section 11 version 2 appends a unique flag and a has-default flag to each column rule. A true has-default flag is followed by one scalar including its tag. Older readers that only implement version 1 reject this catalog.

Existing v1 databases open without conversion. Once SQL creates a table, the database requires a reader that understands section 11. Earlier binaries reject the unknown section. Existing v1 sections retain their encodings.

Slice starts are zero-based within the database GTRI space. Divide GTRI minus one into fixed groups. Split each group into slices of page size divided by 32 slots, clipping the last slice at the group boundary. A GTRI is slice start plus local slot plus one. No row position changes when a key changes or a physical page is relocated.

A scalar has a byte tag, 0 for NULL, 1 for i64, 2 for text. Gold vectors start with byte version 1, u16 count up to 2048, positive base-128 unsigned slot deltas starting from -1, then four two-bit statuses per byte from least significant bits upward. Codes 1, 2 and 3 mean absent, explicit null result and value. Unused bits are zero. Each value combines a scalar and i32 count (-1 for LATEST, nonnegative for SUM). An empty sum has count zero, internal sum zero and no numeric result.

The next byte selects raw (0), runs (1) or dictionary (2). Raw stores every value. Runs store a positive u16 length then a value until the vector is full. Dictionary stores u16 cardinality, first-occurrence values, then one u16 dictionary index per slot. The encoder compares exact encoded lengths and prefers raw on ties. Readers reject invalid tags, lengths, padding, order, offsets and dictionary indexes.

## Versioned catalog and replay

Section 5 resolver tags are 0 LATEST, 1 SUM, 2 AVG, 3 COUNT, 4 MIN, 5 MAX, 6 FIRST and 7 custom. Built-ins require the existing version text 1.0. The custom tag adds resolver ID text, i32 state contract version 1 and exact options text after the version string. The input kind and resolver tag determine projection type and NULL handling under the [resolver contract](RESOLVER_CONTRACT.md). The snapshot installing a catalog supplies its schema version. Only a Phase 5 reader understands tags 2 through 7. Legacy tags and original SQL rules retain their encodings. An AddColumn or AlterColumn decision also carries section 12, including for a rename using only legacy types. The reader validates the parent and changed column. This forces older readers to reject migrations that would otherwise misinterpret historical coordinates.

In section 1, non-null AVG gold uses the text scalar with an invariant decimal representation. COUNT uses i64. Only SUM uses the auxiliary count field. Every other resolver writes -1. The catalog and recomputed pages share one decision. Reopen reconstructs checkpoints from accepted inputs in decision order, including edits where the gold page bytes did not change. It verifies the resulting projection and SUM count before publishing each root. Custom implementations and CLR state are never read from the pack. Supply all retained versions and matching options on every open.

## Optional checkpoint records and preflight

Enable writes with `new PersistentDatabase(path, persistCheckpoints: true)`. This setting applies to the current writer. Readers always honor existing records. Section 13 is protected by the same block checksums and commit decision as its history. Its header contains byte version 1, i64 snapshot ID, resolver ID and version as text, then i32 stride (8), i32 retained prefix count and i32 new prefix count. Each new prefix stores the inclusive i64 Z, i32 ordinal, presence flag and resolver state. SUM and AVG write i64 sum and i32 count. COUNT writes i32 count. LATEST, FIRST, MIN and MAX use a tagged scalar. Custom immutable states with an explicit codec use a bounded i32 length and portable payload up to 1,000,000 bytes.

Reopen validates the snapshot, column binding, version, retained count, frontier and bounds before using prefixes. It replays the tail and compares the projection with stored gold. Missing optional records use deterministic replay. Corrupt referenced records fail normal open. The existing read-only fallback applies to physical damage. A custom resolver without a codec can still use ordinary replay when no corresponding checkpoint is stored.

Use `DatabaseRequirements.Inspect(path)` or the demo's `--inspect DIRECTORY` with the database closed. Inspection walks checked manifests read-only, reports the minimum catalog phase, extension flags and custom versions, and executes no resolver code. Phase number alone does not imply support for extended rules, added columns or checkpoints. Use this release or newer for these features. Preserve the original database for old binaries. Do not strip metadata or skip unavailable resolver versions.

## Relationship extension

Both sections start with byte version 1 and require a Phase 6 reader. Older stores need no rewrite. Section 14 contains counted unique keys (name, table, column IDs), foreign keys (name, source and target tables, source and target ID lists, policy byte and three IDs for business time), then ordered calculations (table, output ID, operation byte, i32 version, optional constraint name, input ID, right ID). Column IDs are u32. Zero denotes the primary key or an absent right operand. Policy codes 0–3 are Snapshot, Gold, Pinned, BusinessTime. Operation codes 0–7 are Sum, Count, Min, Max, Lookup, Add, Subtract, Multiply.

Section 15 stores i64 schema snapshot, counted links sorted by ordinal constraint name and source (name, u64 source and target, i64 binding snapshot), then counted results sorted by GTRI and ordinal column name (u64 record, u32 column ID, i32 definition version, i64 input snapshot, tagged scalar). Unchanged roots can be inherited. Recovery binds the catalog, reconstructs both adjacency directions and retained coordinate bindings in decision order and compares the complete canonical materialization with committed bytes. A mismatch fails recovery. Derived cells have no separate Z/W stream.

## Commit, reopen and failures

1. Under the single writer lock, prepare a complete immutable candidate. No new reader can acquire it before durable completion.
2. Append changed fragments and the manifest after the committed extent. Flush the pack to disk and reread newly written bytes to verify checksums.
3. Append the linked decision and flush the log to disk. Release the writer gate and acknowledge only after that succeeds. Disposal is not a commit boundary.
4. A storage error invalidates the writer. Previously pinned snapshots remain usable. Dispose and reopen to determine the outcome. A complete decision may have reached disk even if the caller never received a response. Retry ETL with the same idempotency key.
5. Recovery walks decisions in order, validates each referenced extent, installs materialized columns and restores historical selectors and secondary maps. No contributions are applied a second time. Current reads need no history traversal. Pending validated ETL work reconstructs its private candidate on later promotion.
6. Ignore a final short log record and pack bytes beyond the committed end. The next append starts at those boundaries. A full-length invalid record is treated as potential media corruption. Normal open does not silently discard it. Safe fallback does not modify either file.
7. RelocateGoldPages writes new directory and column positions in one publication. Every retained historical root remains reachable. No automatic pruning, pack rotation or space-reclaiming compaction is implemented.

Tested on a local Windows filesystem with write-through file handles and FileStream.Flush(true). Both initial headers are flushed. Commits on an established database create no new file names and require no rename. Initial creation interrupted before both headers are valid can leave a directory that fails closed. No physical power-cut testing, device-cache certification, network share support or portable parent-directory synchronization guarantee is claimed.

---

## Historical proposal — not the implemented wire format
**Proposed format (ADR-002).** The remainder of this document is a design target. This document defines the long-term on-disk format. It is endian-stable, versioned, language-independent, and validates all lengths, offsets, counts, types, and checksums before any allocation or decoding. Unknown versions or malformed data fail closed. The format supports the 4D logical model (GTRI/X/Y/Z/W), materialized gold (XY), sparse immutable history (Z/W), immutable snapshots, and atomic promotion.

**Rationale (ADR-002):**
- **Why columnar row groups + small pages?** Efficient current scans (project only needed columns), small replaceable units for amendments (no rewriting entire groups), good compression (RLE, dictionary, delta for coordinates). Benchmark candidate: 65,536-slot row groups (16-bit local offset), 16KiB I/O pages (configurable, persisted).
- **Why sparse Z/W?** Unchanged cells consume no storage. Amendments are overlays on specific Z (W>0 replaces previous W for that cell/revision). No dense 4D arrays.
- **Why separate gold, revisions, amendments, indexes, manifests?** Independent replacement, snapshot retention (old pages kept until no pinned readers or retained snapshots reference them), copy-on-write for manifests.
- **Why custom binary instead of JSON/parquet?** Performance, precise control over layout for SIMD/vectorized scans, fixed endian, no external dependencies, exact checksums/torn-write detection, versioned evolution without breaking old snapshots.
- **Alternatives considered:** Pure Parquet (good but not native for our temporal/resolver state or atomic multi-root commit), SQLite (loses control over 4D model and ETL semantics), custom page-based like DuckDB/Apache Arrow (inspired but tailored to GTRI + resolver state + immutable snapshots).
- **Consequences:** Format is the source of truth. All codecs must have scalar fallback and fuzz-tested malformed input rejection. Recovery must never produce half-visible gold. Compaction must preserve historical GTRI identity via mapping or retained layout IDs. Future versions can add fields but must support reading V1 snapshots.

**High-level layout (directory-backed database)**
```
MyDatabase.zrx/
  database.zrx          # Magic, format version (1), DB ID (GUID), current manifest pointer, commit log head, high-water GTRI
  catalog/              # Immutable schema, table defs, resolver registry (packs)
  gold/                 # XY row group packs (.zxy) — columnar, materialized gold + resolver state
  revisions/            # Z contribution packs (.zz) — sparse per cell/revision
  amendments/           # W correction packs (.zw) — sparse overlays on specific Z
  indexes/              # GTRI locator, PK/unique, temporal, FK/adjacency, dependency reverse indexes
  resolvers/            # Resolver state/checkpoint packs
  snapshots/            # Immutable manifest roots (JSON or binary, pointing to page IDs + checksums)
  batches/              # Batch metadata, lineage, attempt outcomes
  transactions/         # Append-only commit log (atomic decisions referencing verified roots)
  staging/              # Temporary area for candidate pages (cleaned after successful commit or on recovery)
```

**Core invariants enforced by format**
- Every page/pack has magic, version, length, checksum (xxHash64 or CRC64), type ID.
- Offsets are relative to pack start; all lengths validated before allocation.
- GTRI high-water mark persisted and incremented only after durable commit.
- Snapshot manifest is a single atomic root (or linked list) referencing gold page roots, catalog version, approved (Z,W) selectors, index roots, resolver state roots. Old manifests kept until unreachable.
- Gold pages are immutable once published; amendments create new pages that replace references in new manifest.
- Z/W segments are append-only; rejected amendments never leak into approved history.
- Checksum covers entire page; torn writes detected on recovery (partial page < expected length or bad checksum).
- Recovery replays commit log from last valid record, ignoring uncommitted tails, validating all referenced roots.

**Detailed structures (Version 1)**

**1. Database root (`database.zrx`) — 256-byte header + variable**
- Magic: "ZRX1" (4 bytes)
- FormatVersion: u32 = 1
- DatabaseId: GUID (16 bytes)
- HighWaterGtri: u64
- CurrentManifestOffset: u64 (in snapshots/ or inline)
- CommitLogHeadOffset: u64
- CatalogVersion: u32
- Reserved: 200 bytes (for future flags, checksum of header)
- HeaderChecksum: u64 (xxHash of header bytes 0-248)

**2. Page/Pack common header (all files)**
- Magic: "ZPG1" or "ZPK1" (4 bytes)
- Version: u32
- TypeId: u16 (GoldPage=1, ZSegment=2, WSegment=3, Index=4, Manifest=5, Catalog=6, ...)
- PageId: u64 (stable within pack or global)
- Length: u32 (including header)
- Checksum: u64 (of bytes after this field)
- Data follows (aligned to 8 bytes).

**3. Gold Row Group (in gold/ packs)**
- RowGroupId: u32
- RowCount: u32 (≤ 65536)
- GtriArrayOffset: u32 (u64 array, one per row)
- ExistenceBitmapOffset: u32 (bitpacked)
- ColumnSegments: array of {
    ColumnId: u32
    TypeId: u16 (Int64=1, StringDict=2, ...)
    DataOffset: u32
    NullBitmapOffset: u32 (if applicable)
    Stats (min, max, nullCount, zone map)
  }
- ResolverStateOffset: u32 (per-column resolver state blobs with version)
- Index references (PK, FK adjacency if present).

**4. Z/W Segment (sparse)**
- RevisionRange or single Z
- CellCount: u32
- Offsets: sorted u16 or u32 local row offsets (or bitmap for dense)
- Payloads: variable length with operation kind (Assign, Contribute, Retract, InsertRow, DeleteRow), value (typed), provenance (batch/attempt ID, commit ID, parent W).

**5. Snapshot Manifest**
- SnapshotId: i64
- ParentSnapshotId: i64
- CommitId: i64
- ApprovedZMax: i64
- ApprovedWPerZ: map or bitmap
- GoldRootPageIds: array
- CatalogRoot: u64
- IndexRoots: array
- ResolverStateRoots: array
- Lineage digests
- ManifestChecksum.

**Codecs — Versioned and Backward Compatible**

**Version 1 (Minimal viable — implement first)**
- Fixed-width primitives (Int64, UInt64 for GTRI, Decimal as scaled i128, DateTime as u64 ticks).
- Dictionary encoding for strings and low-cardinality enums.
- Run-Length Encoding (RLE) for runs of identical values or nulls.
- Delta + varint for monotonic sequences (GTRI, Revision, offsets).
- Bitmaps for null bits, existence, changed cells (very efficient for sparse).
- Raw (no compression) fallback — always available if a codec would expand data.
- All codecs are deterministic, have scalar fallbacks, strict bounds checking, and explicit length prefixes. Unknown codec ID or malformed payload fails closed with clear error.

**Version 2+ (Non-conflicting extensions — add later)**
- SIMD-accelerated kernels for decode (using portable Vector<T> or intrinsics with scalar fallback).
- General-purpose compression per segment (LZ4, Zstd, or Brotli — chosen by measured speed/size tradeoff; stored as codec ID).
- Resolver summary trees / checkpoints for fast correction replay (MIN/MAX, moving averages).
- Tiered storage hints (hot/cold/archive placement metadata in manifests).
- Bloom filters and advanced zone maps for secondary indexes.

**No conflict between v1 and v2.** Every structure begins with a format version field. A v2 reader must be able to read v1 pages/snapshots without data loss (old snapshots remain immutable forever). New codec IDs can be registered; v1 files simply never use the new IDs. This satisfies the plan's requirement that "historical queries pin the old resolver definition" and "old gold snapshot is immutable even if its historical inputs are corrected later."

Codec choice is benchmark-driven (decode speed, compression ratio, random access cost). Thresholds (e.g., bitmap vs sparse offset crossover at ~6% density) will be measured and can be adjusted per table/profile without format change (stored in catalog).

See follow-on ADR for exact default codec set and SIMD introduction timing (after semantic correctness is proven).

**Recovery Protocol**
1. Find last valid commit record in transactions/ (checksum + roots match).
2. Load manifest, validate all referenced page checksums and lengths.
3. Ignore or quarantine any uncommitted packs in staging/.
4. Rebuild in-memory directory from gold + GTRI mapping.
5. If any root invalid, fall back to previous manifest.
6. Never expose partial gold or rejected W branches.

**Configurable parameters (persisted per database/table)**
- RowGroupSize (default 65536)
- PageSize (default 16384)
- CompressionProfile (HYBRID, ANALYTICAL, etc.)
- These are part of the catalog; changing requires controlled rewrite (new manifest).

**Future extensions (Version 2+)**
- SIMD-optimized page layouts.
- Columnar compression (LZ4, Zstd per segment).
- Tiered storage (hot gold on NVMe, cold history on archive).
- Bloom filters for secondary indexes.

**Implementation notes**
- All reads validate magic/version/length/checksum before returning data.
- No CLR object deserialization from disk.
- GTRI -> locator mapping is paged and snapshot-aware.
- Compaction produces new gold pages and updated manifests; old pages kept until safe to reclaim (no pinned readers, no retained snapshots reference them).
- Batch lineage and attempt outcomes stored immutably even if data pages are compacted.

This format satisfies all invariants in the plan and AGENTS.md. It enables efficient current reads, sparse history, auditable amendments, reproducible ETL, and crash-safe atomic promotion.

**Open decisions recorded in DECISIONS.md (ADR-002):**
- Exact checksum algorithm (xxHash64 recommended for speed).
- Page size default (16KiB balanced; benchmark vs 4KiB/64KiB).
- Manifest format (binary vs small JSON for readability during debugging).
- Initial codec set and thresholds (bitmap vs sparse crossover at ~6% density).
- Recovery behavior on unreadable archive tier (fail or return partial with warning).

Next: Implement `Zeraxis.Storage` with `IPageWriter`, `IPageReader`, `Manifest`, binary codecs, and fault-injection tests. Update engine to use `StorageBackend` contract (in-memory vs disk). Add roundtrip + recovery tests before declaring Phase 3 complete.

Approved for implementation.
