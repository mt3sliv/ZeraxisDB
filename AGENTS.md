# AGENTS.md — ZeraxisDB repository instructions

## 1. What this repository is

ZeraxisDB is an embedded, version-native relational database for applications and integrations. It supports direct current reads, reproducible historical queries and auditable corrections. It uses a sparse four-dimensional logical data model and materialized authoritative data. The primary implementation target is C# 14 / .NET 10 (`net10.0`), with a portable binary storage format.

This file governs how coding agents work in this repository. Read `ZERAXISDB_IMPLEMENTATION_PLAN.md` for architectural specification, proposed SQL syntax, milestones and acceptance tests. Follow the actual repository's conventions and any more specific, compatible AGENTS.md in a subdirectory. Explicit maintainer decisions override this guidance. If requirements conflict, identify the conflict rather than silently choosing an incompatible architecture.

## 2. Who is responsible for what

- **Maintainer:** owns product goals, approves architectural changes, schema/SQL semantics, release scope and breaking changes.
- **Coding agent (Codex or equivalent):** implements the assigned milestone, writes tests, verifies results, documents decisions and limitations, and reports concrete progress. Do not claim work not performed.
- **Reviewer:** checks semantic correctness, security, concurrency, persistence, compatibility, performance evidence and maintainability; uses the reference implementation as a correctness oracle.
- **Engine:** enforces correctness independently of callers. Clients and ETL tools cannot bypass approval, snapshot visibility, identity, integrity or durability rules.

The agent is expected to be proactive within the assigned scope, not to redesign the project unilaterally. No external tasks, deployments or destructive repository operations without authorization.

## 3. Non-negotiable architecture

| Area | Invariant |
|---|---|
| X | GTRI, globally unique within one database, immutable, never reused; unsigned 64-bit, zero invalid |
| Y | Stable column identity; table ownership resolved through GTRI |
| XY | Current approved gold values and resolver state, materialized and directly queryable |
| Z | Immutable sparse original revisions/contributions |
| W | Immutable amendments to Z, with explicit accepted parent and approval provenance |
| Time | Logical Z order, global commit/approval order and business time are distinct |
| Schema | Data type and versioned temporal resolver are independent characteristics; LATEST default |
| ETL | Reruns reconcile stable source/contribution identity and amend history; do not duplicate or erase unrelated work |
| Relationships | GTRI-based, version-aware; normal SQL FK and join semantics still hold |
| Derived values | Dependency-aware, reproducible, read-only by default; not user contributions |
| Transactions | Snapshot-pinned readers, atomic gold promotion, no half-visible state |
| Performance | Current reads must not traverse Z/W. No dense 4D arrays or per-cell managed object graphs in production hot paths |

Corrections target prior contributions, not arbitrary present gold values. Preserve distinction between absent, SQL NULL, zero, retraction and deleted row. GTRIs survive primary-key changes, physical relocation and matching ETL reruns; a new record reusing a deleted business key receives a new GTRI. Rejected candidates remain excluded from gold. An old gold snapshot is immutable even if its historical inputs are corrected later. Any optimization must reproduce the deterministic reference fold.

## 4. Where work belongs

Prefer the plan's project boundaries; inspect actual solution and existing code before creating files. Never recreate a solution that already exists or move code unnecessarily.

| Project / area | Responsibility |
|---|---|
| Zeraxis.Core | IDs, typed values, schema, contracts, diagnostics |
| Zeraxis.Resolvers | LATEST, SUM and later resolvers; versioning; deterministic replay |
| Zeraxis.Storage | Reference backend, XY pages, sparse Z/W segments, directory, codecs, indexes, durable log |
| Zeraxis.Engine | Transactions, snapshot pinning, orchestration, promotion, integrity |
| Zeraxis.Relations | Constraints, FK metadata, GTRI links, adjacency/navigation |
| Zeraxis.Derivation | Dependency DAG, invalidation, materialized calculation |
| Zeraxis.Etl | Batch definitions, execution attempts, reconciliation, idempotency, validation, lineage |
| Zeraxis.Sql | Lexer, parser, AST, binder, planner and execution |
| Zeraxis.Client / Cli | Embedded API, REPL, diagnostics; later ADO.NET |
| tests/ | Unit, integration, randomized oracle and persistence fault tests |
| benchmarks/ | Reproducible BenchmarkDotNet or equivalent workloads |
| docs/ | Architecture, SQL dialect, storage format, decisions, status |

Keep dependencies acyclic. Core must not depend on SQL, Engine, Storage or UI. Storage must not depend on SQL or ETL. Relations/Derivation expose contracts; Engine owns atomic orchestration. If the project currently combines modules, preserve logical boundaries and split only when helpful.

Place behavior tests next to corresponding test projects, not in production runtime code. Keep test data deterministic and small; use temporary isolated database directories. Don't add generated binaries, private data, secrets, database artifacts, benchmark dumps or build output to Git.

## 5. How to work on each task

1. **Orient:** read AGENTS.md, implementation plan, relevant docs, active project/test files and current Git status. Capture the existing build/test baseline when feasible. Identify the currently authorized milestone and existing implementation.
2. **Plan:** for multi-step work, state objective, scope, dependencies, deliverables and acceptance tests. Pick a vertical slice. Do not try to implement all future phases simultaneously.
3. **Implement:** make the smallest coherent change that satisfies the intended behavior. Prefer explicit contracts, clear names, immutable publication state, checked arithmetic and predictable ownership. Keep compatibility with existing callers unless approved otherwise.
4. **Verify:** build and test the changed scope plus relevant integration tests. Run deterministic examples and oracle comparisons when changing history, resolvers, indexes or dependency logic. For durable storage, include reopen and faults. For SQL, bind and execute, not just parse.
5. **Document:** update changed contracts/SQL syntax/storage format, ADRs (architecture decision records), and implementation status. Record what is actually implemented vs proposed; include measurements and known limitations. Keep temporary artifacts out of source control.
6. **Report:** summarize files or subsystems changed, commands run and results, remaining risks/assumptions and next smallest milestone. Never claim a benchmark or successful build if it did not run. If execution is blocked, identify why and give reproducible commands.

Do not overwrite unrelated uncommitted user changes. Avoid force-push, history rewrite, hard reset, destructive database migration or deletion of data; ask for explicit authorization if needed. Never commit/push/deploy unless requested or repository-specific instructions explicitly authorize it. Do not add external dependencies merely for convenience; explain license, security and performance implications before introducing a substantial new dependency.

## 6. When to proceed, ask or stop

Proceed autonomously on routine implementation, tests, refactoring within scope and clearly specified decisions. For reversible implementation details, make a reasonable choice and document it. Ask or record a blocking ADR before:
- changing GTRI/coordinate semantics, resolver or SQL meaning, approval/transaction rules;
- changing persisted format incompatibly, discarding audit history or altering recovery guarantees;
- adding a new language/runtime, introducing a large native dependency, networking/distributed design, untrusted executable resolvers;
- making a destructive migration, accessing private credentials or external production data;
- materially expanding milestone scope or making an irreversible security/compatibility decision.

Do not fake a completed operation with empty stubs, placeholders that report success, silently swallowed exceptions or mocked production I/O. A deliberate unsupported API must fail clearly with a documented error. If a requirement is ambiguous, preserve the published invariant and ask for clarification if necessary.

## 7. Implementation sequence

Use the plan's gates; do not skip correctness gates for speed.

- Phase 0: inspect repo, solution, documented contracts, ADRs and build setup.
- Phase 1: in-memory reference engine, GTRI, LATEST/SUM, sparse Z/W, materialized gold, immutable snapshots.
- Phase 2: ETL attempts, idempotency, scope reconciliation, staging and atomic promotion.
- Phase 3: persistent directory-backed storage, pages/packs, GTRI and history indexes, durable recovery.
- Phase 4: SQL subset, snapshots/history and relational query execution.
- Phase 5: extensible temporal resolvers, checkpoint/replay acceleration and schema versions.
- Phase 6: relationship integrity, derived dependency DAG, lineage and staleness.
- Phase 7: adaptive codecs, index pruning, SIMD joins/scans, measured optimization.
- Phase 8: optional advanced clients, concurrency and extensibility.

The initial deliverable is an executable Phase 1 slice, not a comprehensive SQL server. Keep the reference implementation simple and correct rather than prematurely building high-performance structures. Introduce the optimized backend behind compatible contracts once the semantic oracle is reliable.

## 8. C# / .NET engineering standards

- Target `net10.0`, C# 14. Use nullable reference types; prefer warnings resolved over suppressed. Adopt repository formatting and analyzer rules. Use consistent typed IDs and error contracts.
- Public APIs should be ergonomic; hot paths should use typed contiguous buffers, value types, spans, explicit ownership, memory pools and batch processing. Avoid per-cell allocation, boxing, reflection or LINQ in tight loops. Avoid optimization that obscures or compromises correctness.
- Use SIMD via portable vector APIs/intrinsics where measured benefit exists; support scalar fallbacks and available CPU instruction checks. Unsafe code requires a narrow justification, explicit lifetime/bounds contracts and tests; avoid unnecessary unmanaged memory.
- Persist data in a documented endian-stable versioned format independently of CLR memory layout. Validate lengths, offsets, counts, types, checksums, codec/version IDs and malformed data before allocation or decoding.
- Treat cancellation, I/O failures, resource disposal and synchronization explicitly. Maintain bounded memory and backpressure where needed.
- Use deterministic resolver evaluation: no hidden clock, random, external side effects or implicit current state. Trusted registered C# implementations only initially; unknown versions or unsupported semantics fail clearly.
- Parameterize SQL and honor type binding, NULL logic, constraints and authorization. Do not concatenate untrusted SQL or support arbitrary untrusted execution.

## 9. Testing and performance gates

Run the actual solution commands according to repository configuration; examples:

```bash
dotnet restore
dotnet build -c Release
dotnet test -c Release
```

Required baseline scenarios:
- LATEST and SUM: contributions 100,20,30,25 produce SUM gold 175; correcting 20 -> 25 produces 180 after approval, not before. Original snapshot stays 175. LATEST on absolute assignments [100,120,150,175] remains 175 after older amendment.
- Verify original values, W amendments, rejected candidates, snapshot pinning, nulls/retractions, deletion/reinsert and key updates.
- Stable GTRI across tables, reruns, relocation and reopen; no reuse and no stale FK rebinding.
- Compare incremental state, queries, codec decode, index lookups and derived refreshes against deterministic full-fold/full-scan reference implementations. Seed property tests.
- For persistent commits, simulate interruption at every durable write boundary: recover old or complete new gold, never a partial result. Verify checksums, torn writes, invalid sizes and snapshot retention.
- On schema/SQL changes, test normal behavior, ambiguous/invalid input, constraints, parameter binding and historical consistency.

Benchmark with documented hardware/runtime, Release mode, dataset, warmup, durability settings and baseline. Record throughput, p50/p95/p99 latency, allocations, memory, write amplification and total storage including indexes. Verify gold scans do not consult historical storage even as history grows. Compare fixed current data with varying history. Compare sparse versus dense corrections and full versus incremental recomputation. Do not make unsupported speed/compression claims or add a benchmark assertion tied to an arbitrary machine-specific time threshold.

## 10. Storage and operational rules

Use columnar XY row groups with small independently replaceable pages, sparse Z/W and immutable snapshots. Start with configurable experimental row group sizes (65,536 is a candidate) and page sizes, not hardcoded format assumptions. Use GTRI mapping or immutable historical group-layout IDs to preserve identity through compaction. Gold page, index, catalog, resolver and relationship roots must be committed together. Never acknowledge durable success before the commit decision is durably persisted and recoverable.

A snapshot is a complete consistent view, not just a timestamp. Keep files reachable from retained snapshots/pinned readers; reclaim only safe unreachable data. Do not delete protected history as a side effect of cleanup. Include snapshot/commit IDs, relevant GTRIs, revision/amendment and batch IDs in structured diagnostics, without logging private values or credentials by default.

## 11. Documentation and session handoff

Maintain the following, adapting to existing repo structure:
- `docs/ARCHITECTURE.md`: implemented boundaries and invariants.
- `docs/SQL_DIALECT.md`: supported grammar, examples, unsupported features.
- `docs/STORAGE_FORMAT.md`: persistent encoding, version, checksums, recovery.
- `docs/RESOLVER_CONTRACT.md` and `docs/ETL_SEMANTICS.md`: behavioral contracts.
- `docs/DECISIONS.md`: decisions, alternatives, rationale, consequences and status.
- `docs/IMPLEMENTATION_STATUS.md`: current phase, completed/pending gates, commands and outcomes, known issues, next task.

Keep documentation synchronized as implementations evolve. A new session must be able to determine where the project stands without reconstructing chat history. Update the status file at the end of a substantive milestone, not after every trivial edit. Mark aspirational behavior explicitly.

**Definition of done:** the assigned behavior works through its public contract, tests cover correctness and failure paths, relevant build/test commands pass or their blockers are reported, documentation matches reality, and no architectural invariant or unrelated user work was silently compromised.
