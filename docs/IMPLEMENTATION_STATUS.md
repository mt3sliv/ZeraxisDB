# Implementation status

**Phases 1–6 complete for the embedded single-writer engine.** The [recovery plan](../RECOVERY_PLAN.md) is the running verification log. All seven projects rebuilt with zero warnings or errors in Debug and Release on .NET SDK 10.0.100. Both configurations passed 198 tests with zero skips and the headless demo checks.

Start with the [C# API](api/README.md), [SQL walkthrough](sql/README.md) or [integration examples](etl/README.md).

- [Architecture](ARCHITECTURE.md) describes the catalog, lifecycle, approval, historical reads and atomic publication.
- [Resolver contract](RESOLVER_CONTRACT.md) covers all seven built-ins, trusted custom versions, schema changes and checkpoint replay. New resolver tags and schema alterations require a Phase 5 reader.
- [ETL contract](ETL_SEMANTICS.md) covers scoped replacement, retry conflicts, attempt decisions, lineage, stale dependencies and the embedded API.
- [Storage and recovery](STORAGE_FORMAT.md) documents the binary store, retention, restart, safe fallback and operational limits. The former JSON prototype is unsupported.
- [Embedded SQL](SQL_DIALECT.md) covers composable queries, windows, expressions, session views, schema changes, DML transactions, savepoints, scripts and ETL batches. Extended table rules and opt-in checkpoints require readers supporting these extensions.
- [Relationships](RELATIONSHIPS.md) describes typed keys, endpoint policies, versioned calculations, lineage and staleness. Relationship metadata and materializations require a Phase 6 reader.
- [Benchmark results](BENCHMARKS.md) compare persisted and reconstructed prefixes at two history depths and record sparse and dense relationship publication costs.
- [Decisions](DECISIONS.md) records reference implementation choices.

Recovery tests killed a separate Windows writer at nine original boundaries, five SQL promotion boundaries, eight direct transaction boundaries, seven schema migration boundaries and seven relationship move boundaries and exercised injected I/O failures, short decisions, checksum errors, damaged manifests, reuse of committed ETL receipts and retained snapshots. The recovery plan records results and limitations. There was no physical power cut or device-cache validation. All retained state is currently reconstructed in memory. No production throughput or automatic reclamation claim is made.

Phase 7 is next. Prioritize the cost of sparse edits, candidate index reconstruction and measured scan and join performance.
