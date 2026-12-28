# ZeraxisDB Architecture Decision Records (ADRs)

This document records key decisions, alternatives considered, rationale, and status. Updated per AGENTS.md and the implementation plan. Maintainer approval required for changes to core invariants (GTRI semantics, resolver contracts, snapshot atomicity, ETL reconciliation, persisted format).

## ADR-001: EF Core Provider / ORM Compatibility (2026-12-27)

**Status:** Proposed / Deferred (Phase 8+)

**Context:**
- User request to add EF Core compatibility in an isolated project (`Zeraxis.EfCore` or similar) for demos/unit tests via seeding (`DbContext` + `HasData` or `Seed` methods).
- Current phase: Phase 1 in-memory reference engine (C# API only, no persistence, no full SQL yet).
- Plan explicitly prioritizes embedded C# API → ADO.NET provider (optional, Phase 8). Custom Zeraxis SQL dialect (RESOLVE, AT SNAPSHOT/REVISION, HISTORY(), BATCH/PROMOTE, temporal functions) does not map cleanly to EF Core's LINQ provider expectations.
- EF Core provider would require: custom `IRelationalDatabaseProvider`, query translation for 4D model/snapshots/resolvers/GTRI, value converters, change tracking that respects immutable history + atomic gold promotion, migration support for sparse Z/W + resolver state, etc.

**Decision:**
- **Defer EF Core integration until after Phase 4 (SQL subset) and a stable `Zeraxis.Client` API.** Isolate in a new `src/Zeraxis.EfCore` project depending only on Client + Engine contracts (no direct Storage/ETL dependency).
- For Phase 1 demos/tests: Use the pure C# API + in-memory engine with factory methods or builder patterns for "seeding" (deterministic, small fixtures per plan). EF seeding can be layered later once we have a `ZeraxisDbContext` or `IEntityFrameworkProvider`.
- Do **not** pull EF Core into Core/Resolvers/Engine (would violate acyclic dependencies and "Core must not depend on SQL/Storage" rule).

**Rationale:**
- Preserves plan gates and "smallest coherent change" rule. Early ORM integration risks compromising invariants (e.g., EF change tracker bypassing atomic promotion or snapshot pinning, or assuming mutable rows instead of GTRI + sparse history).
- EF Core is a **substantial dependency** (license OK — Apache 2.0 — but adds size, version conflicts, and performance overhead in hot paths). Per AGENTS.md: explain implications before introducing.
- Performance/correctness evidence must come first (oracle tests, gold scans independent of history). Seeding via EF could hide bugs in resolver/gold materialization.
- Alternatives considered:
  - Full EF Core provider now: High effort, risks scope creep, conflicts with Phase 1 focus.
  - Simple `DbContext` wrapper on top of C# API: Viable later; start with explicit `Engine`/`Session` objects.
  - Dapper or raw ADO.NET for tests: Simpler but plan prefers dedicated Client.
- Consequences: Tests remain pure and deterministic. EF users get nice seeding *after* the engine semantics are proven. If we implement early, document as experimental and pin to specific EF Core version.

**References:**
- ZERAXISDB_IMPLEMENTATION_PLAN.md sections 7 (SQL dialect), 9 (projects), 10 (Phase 1 slice).
- AGENTS.md sections 4 (project boundaries), 5 (how to work on tasks — ask before expanding scope), 8 (dependencies), 11 (documentation).

**Next:** Revisit after Phase 4 SQL binder/executor is stable. Create `Zeraxis.EfCore` with `ZeraxisDbContextOptions` and custom `IQueryTranslation` if approved.

---

(Additional ADRs will be added for GTRI allocation strategy, physical page/group sizes, manifest durability protocol, relationship resolution policies, etc.)

## ADR-002: Long-Term Storage Format (2026-12-27)

**Status:** Approved for implementation (see `docs/STORAGE_FORMAT.md` for full spec v1).

**Decision:**
- Adopt the columnar row-group + small independent page architecture with sparse Z/W segments, immutable manifests, versioned binary pages/packs, per-page checksums (xxHash64), GTRI directory with immutable layout IDs, and atomic commit log as detailed in `STORAGE_FORMAT.md`.
- Configurable defaults (row group 65536, page 16KiB, HYBRID profile) persisted in catalog.
- JSON prototype is temporary only. Production is the custom binary spec.
- Recovery must always produce a consistent prior gold snapshot or the last fully-committed one; never partial state.
- Follow-on ADRs will lock in exact page size, codec thresholds, manifest format (binary preferred), and compaction policy after initial benchmarks.

**Rationale, Consequences, and References:** See `docs/STORAGE_FORMAT.md` (it contains the full rationale, structures, codecs, recovery protocol, and open decisions). This directly implements the plan's storage rules and AGENTS.md invariants (materialized XY, sparse immutable history, atomic durability, validated parsing, no per-cell objects in hot paths).

**Next:** Create `src/Zeraxis.Storage` project with `IPageStore`, binary codecs, manifest serializer, commit log, and fault tests. Integrate via contract into Engine. Update status once roundtrip + recovery tests pass.

---

See `IMPLEMENTATION_STATUS.md` for current phase and verified commands.

## ADR-003 — Phase 1 reference publication

**Implemented within the reference engine.** The catalog uses immutable table names, unique string row keys, stable column IDs, Text and Int64. Data revisions start at zero. Direct original writes are trusted embedded approvals. Amendments name the accepted parent and require a separate decision. A candidate based on an older publication must be restaged. Commit IDs follow a monotonic publication counter instead of wall time.

Full checked replay of affected cells is the reference for future optimizations. One writer constructs immutable replacements and installs one snapshot. Retaining every snapshot and decision consumes memory but keeps old inputs and knowledge views available. Durable high-water allocation, pruning, schema editing and concurrent writer scheduling remain future decisions.

The prior demo returned simulated SQL results. The demo now calls the embedded engine. Unimplemented storage and SQL paths throw until their gates are met. The standalone page experiment preserves its existing 22-byte writer layout. No database files are migrated.

## ADR-004 — Phase 2 contribution ownership and replacement

**Implemented for the in-memory reference.** Use explicit output grants per logical scope. Shared cells retain independent inputs. A replacement never infers ownership by comparing output to current gold. Source keys map to GTRIs, and contribution keys map to Z and ordinal. Omission retracts only the owned contribution.

New inputs append one group in canonical order, an option in implementation-plan section 5. This keeps their logical position after existing inputs. Changed or returning inputs amend their original coordinate. Missing values and explicit NULL remain distinct. Newly allocated rows use separate insert revisions in the same publication. An alternative of extending a historical revision with new rows would require additional historical row existence rules.

The writer validates all changes against a single base and rejects a stale base. Explicit execution dependencies and exact non-batch revision inputs determine freshness. Superseding a declared execution invalidates consumers conservatively. Input snapshot IDs record historical provenance. Distinct unchanged attempts publish a new lineage record without duplicating values. Committed request retries return the same result.

Scope declarations are immutable within the engine instance. The compatibility builder can infer its initial Balance grants. The reference uses an in-memory request digest registry and retains attempt metadata. Phase 3 must persist identity, decisions, accepted roots and lineage together before any durable acknowledgement.

## ADR-005 — Phase 3 append-only database

**Implemented.** Two fixed file names on one local volume avoid a file creation or rename for each publication. The database header identifies its matching pack. Per-group and per-column page fragments, sparse Z/W records and indexes share an immutable pack. A linked decision log holds the high-water frontier and manifest locations. This finalizes the logical separation in ADR-002 without creating a directory or file per segment. The original 22-byte page experiment remains separate. Existing directories are never migrated or overwritten.

The writer verifies flushed candidate bytes before flushing one decision. An ID reservation has its own flush. This increases write cost but prevents reuse when a later transaction fails. New readers wait for the decision. A failed writer must reopen before resolving an uncertain result. Explicit read-only fallback protects earlier recoverable state from accidental changes after physical corruption.

Groups use stable GTRI ranges, row and key maps and small independently reusable column slices. Raw, runs and dictionary encoding are selected by exact byte count. The defaults are configurable experimental settings. Physical relocation retains old roots. Retaining every decision enables deterministic startup reconstruction at the cost of growing memory, storage and recovery time. Pack rotation, garbage collection, adaptive tuning and performance claims remain deferred. See STORAGE_FORMAT.md for the exact format and limits.

## ADR-006 — Embedded SQL and catalog rules

Accepted for Phase 4. Bind each SQL statement to engine snapshots and route writes through engine validation and publication. A second SQL-only store or constraint layer would allow C# writers and ETL promotions to bypass the schema. Table rules therefore belong to Engine. A separate optional catalog block keeps existing v1 records readable without migration. Older readers reject databases containing this block.

The reference executor uses materialized results and nested-loop joins. SQL primary-key updates can match one row, keeping key changes and value assignments in a single revision. Decimal values use scaled Int64 storage with up to 18 digits. The embedded host supplies the audit identity and ETL grants. See the [dialect](SQL_DIALECT.md) for supported statements and limits.

## ADR-007 — Resolver versions, schema publication and replay

Accepted for Phase 5. A trusted registry binds exact version and option metadata for each catalog. The engine rebuilds all affected cells before publishing AlterColumn. Old snapshots retain their own bindings. A parent-linked section 12 marks every alteration so older binaries cannot silently read renamed history with obsolete rules.

Prefix checkpoints live in immutable cells and are rebuilt during recovery. Persisting arbitrary CLR state would couple the format to local implementation details. Reconstructing deterministic prefixes from the existing input index costs extra reopen work and avoids that dependency. Recovery verifies gold, including changes that leave materialized bytes unchanged. Version and option equality are required, and the host is responsible for immutable code identity.

Use chronological suffix replay for all seven built-ins and opted-in immutable custom states. This preserves overflow behavior on every prefix and handles removal of an extremum. The eight-coordinate stride is an experimental implementation choice. No throughput claim follows from this choice.

## ADR-008 — Embedded SQL sessions and durable prefix extension

The limitation review expands embedded relational SQL and preserves Zeraxis temporal operators. A DML transaction uses a private snapshot branch. All successful statements become one durable publication at commit. This costs additional memory and validation work. Explicit temporal reads remain bound to approved data. Session views are query definitions with no persisted code. Scripts are opt-in to preserve single-statement validation for existing callers. Unique constraints compare all non-null materialized values on the affected table.

Persisting immutable prefixes is optional. Section 13 stores only newly generated prefixes. Unchanged prefixes remain reachable through previous decisions. Custom codecs require explicit trusted registration. Retain the baseline writer behavior for databases that value smaller files. The benchmark records the additional writes and reopen cost. Section 11 version 2 is emitted for extended rules. Older readers fail closed on unsupported versions. Preflight inspection reads only committed metadata without running custom implementations. There is no lossy downgrade.

## ADR-009 — Version-aware links and materialized dependencies

Phase 6 uses explicit typed FK declarations with RESTRICT and MATCH SIMPLE. A key locates a target at binding time. Retaining its GTRI and binding snapshot prevents accidental reassignment on key reuse. Ordinary joins retain value equality. Business time uses explicit half-open integer intervals. Junction tables carry their own GTRI.

The engine evaluates a closed set of typed formulas during candidate validation. Versioned definitions and canonical results share the durable decision with approved inputs. This preserves snapshot consistency and makes reopen independently checkable. Scanning candidate relationships and persisting full result blocks simplify validation at a measurable cost for sparse changes. See [measurements](BENCHMARKS.md).
