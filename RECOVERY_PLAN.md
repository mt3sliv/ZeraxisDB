# ZeraxisDB recovery plan

This is the progress log. Check a gate only after running its acceptance tests. Record failures and command results here.

## Baseline

The original .NET 10.0.100 Release rebuild failed with 28 resolver errors and one warning. An isolated diagnostic build exposed additional test errors. A real Z1 correction produced 200 instead of 180. A failed batch partially changed gold. Both reopen paths returned empty state. SQL returned fixed rows.

## Gates

- [x] Restore solution compilation and repair invalid test fixtures. Stop reporting success for unsupported operations.
- [x] Phase 1 catalog, stable identity, lifecycle, materialized LATEST and SUM, immutable snapshots.
- [x] Phase 1 sparse originals, approval, rejected candidates, explicit parent selection, historical cutoffs and failure isolation.
- [x] Phase 1 deterministic differential tests, executable demo, Debug and Release rebuilds and tests.
- [x] Phase 2 stable batch identity, scoped reconciliation, retry and conflict tests.
- [x] Phase 3 portable format, durable publication, reopen, retention and fault injection.
- [x] Phase 4 bound SQL execution and parity with the C# API.
- [x] Phase 5 versioned resolvers, atomic schema publication, checkpoints and historical replay.
- [x] Phase 6 relationship integrity, version-aware navigation, derived DAG, lineage and staleness.
- [ ] Phases 7–8 remain pending.

## Verification log

First full Release rebuild passed with zero warnings and errors. All 21 initial tests passed. The demo verification process exited successfully. Independent oracle and reader checks followed.

### Phase 1 acceptance — complete

| Check | Observed |
| --- | --- |
| Builds | All seven projects rebuilt in Debug and Release with zero errors and warnings |
| Tests | 27 passed, 0 failed, 0 skipped in each configuration |
| Demo | Both headless runs exited 0. The interactive Windows Forms layout was not visually tested. |
| Z1 correction | 175 while staged, 180 approved, pinned 175. Original 20 and replacement 25 remain inspectable. |
| Knowledge and logical time | Z1 under the old and new snapshots returned 120 and 125. Current absolute LATEST remained 175. |
| Approval | Rejected W2 remained excluded. W3 inherited W1. Forged, duplicate and stale approvals failed. |
| Atomicity | Type errors, key conflicts and checked overflow published no partial changes. Readers held consistent cross-table pins. |
| Identity and lifecycle | Same key across tables, key change, deletion, historical correction after deletion and reinsertion verified. |
| Value semantics | Missing row, absence, explicit NULL, zero, retraction and multiple input ordinals verified. |
| Independent oracle | Seeds 17, 109 and 8421 ran 180 steps each. Compared both current folds and random cutoffs, then rechecked every saved pin. |
| Read path | Repeated current and pinned reads after 128 updates added zero folds. An explicit historical read added one. |

### Reproduce on Windows with .NET SDK 10.0.100

```powershell
dotnet restore ZeraxisDB.sln
foreach ($config in 'Debug', 'Release') {
    dotnet build ZeraxisDB.sln -c $config -t:Rebuild --no-restore
    if ($LASTEXITCODE) { throw "Rebuild failed" }
    dotnet test ZeraxisDB.sln -c $config --no-build
    if ($LASTEXITCODE) { throw "Tests failed" }
    dotnet "demo/bin/$config/net10.0-windows/Zeraxis.Demo.dll" --verify
    if ($LASTEXITCODE) { throw "Demo failed" }
}
```

### Compatibility and limits

Use [the embedded example](README.md) for new callers. The initial insert consumes Z0. The older GetOrCreateRecord helper requires a reserved ID and its initial Name also consumes a revision. ApplyContribution accepts only the next original. Use StageAmendment for W changes. Read replaces public mutable snapshot dictionaries. Empty numeric results are nullable. Registry lookup returns the non-generic resolver contract. SQL, JSON save/load and PersistentDatabase now fail explicitly. The demo uses real in-memory writes and has no SQL or CSV controls.

This gate covers the in-memory rows and columns described in [architecture](docs/ARCHITECTURE.md). No durable state, general SQL, trusted actor authentication, custom schema migration, throughput or recovery guarantee has been verified. Keep the existing demo_db files out of source control.

### Phase 1 handoff

The Phase 1 handoff called for Phase 2 to first stage one owned set of stable input identities and prove that a same-key retry returns the same result while a conflicting payload fails. Then add scoped reconciliation and verify add, replace and retract against the reference fold with an unrelated later batch. Record each check here as it passes.

## Phase 2 recovery — complete

The starting point is the Phase 1 single-revision Balance adapter. The previous section records the historical Phase 1 checkpoint. Progress below tracks implementation-plan sections 5, 10 and 11.

- [x] Pin a declared contribution scope and stage an immutable attempt with lineage. Validate privately, approve or reject, and retain diagnostics.
- [x] Reconcile stable source and input keys against the last accepted output. Preserve identity, append new keys, amend changes and retract omissions. Prove retry and conflict behavior.
- [x] Publish all affected tables and lineage together. Check stale bases, dependency freshness, cycle prevention, failure isolation and rejected parents.
- [x] Compare seeded replacements against an independent model. Run the real rerun demo and full Debug and Release verification. Update contracts and record remaining limitations.

Implementation checkpoint. The baseline Release suite passed 27/27. The first Phase 2 build of the test project passed with zero warnings and errors. Explicit output grants, frozen requests, candidate validation, shared publication and lineage are in place. Acceptance checks remain open pending tests.

First Phase 2 test checkpoint. Release passed 32/32 tests. New cases verified immutable staging, order-independent retries, conflicts, scope boundaries, add/change/retract, empty replacements, unchanged values, stable GTRIs, key reuse, rejection and stale approvals. The cross-table, dependency and seeded checks remain open.

Second Phase 2 test checkpoint. Release passed 39/39 tests. Eight concurrent validations of the same request produced one publication. Cross-table overflow preserved the entire base snapshot. Supersession invalidated a two-hop dependency chain and cycle checks rejected a back edge. Seeds 41, 521 and 903 covered 360 owned-set replacements with retries, rejections and pinned reads. Demo and solution rebuild checks are still pending.

### Phase 2 acceptance — complete

The Windows commands in the reproduction section above ran again with SDK 10.0.100. Restore succeeded. Each configuration rebuilt all seven projects with zero warnings and errors. Debug and Release each passed **41 tests, 0 failed, 0 skipped**. Both demo verification processes exited 0. The interactive Windows Forms layout was not visually tested.

| Check | Evidence |
| --- | --- |
| Rerun demo | Monday changed one input, added one and retracted one. Tuesday remained intact. Pinned balance 175, new balance 155. Reordered retry returned the original publication. |
| Atomicity | One cross-table snapshot including newly created rows. Overflow and stale approvals left prior gold unchanged. Eight competing retries committed once. |
| Identity | A primary-key change retained its source GTRI. Deleted and recycled keys could not rebind. Explicit grants to two records still prevented changing a bound source. |
| Reconciliation | Independent owned-set model matched 360 seeded steps across three scopes. Rejections and retries preserved old pins. No-op reruns wrote no new inputs. |
| Approval and lineage | Rejected W excluded, next parent accepted. Supersession and direct Z/W corrections marked downstream outputs stale. Stale inputs and cycles blocked promotion. |

The [ETL contract](docs/ETL_SEMANTICS.md) records caller responsibilities, compatibility and examples. Phase 2 uses contribution ownership and appends new input keys at a fresh Z. Only declared dependencies are tracked. The API trusts the embedded host. Request identity, decisions and snapshots are memory-only.

### Phase 2 handoff — Phase 3

Reconcile the experimental page header with the proposed format before implementation. Define the durable publication boundary and retention policy. Verify reopen preserves GTRI allocation, snapshots, ownership maps, effective revisions, audit decisions and committed retries. Inject interruption at each durable boundary and recover either the whole previous or whole new state. SQL remains deferred.

## Phase 3 recovery — complete

Starting point: the experimental 22-byte page codec has no database commit path. The previous gate verified 41 in-memory tests. Preserve those semantics and all existing data.

- [x] Freeze a versioned, checked page and decision format. Implement exclusive open, durable ID reservation, immutable pages, manifests and replay of complete decisions.
- [x] Persist catalog, column groups, resolver state, key and GTRI directory, sparse history and indexes. Verify snapshot retention, page reuse and relocation.
- [x] Persist ETL ownership, lineage, pending decisions and retries. Verify the embedded and durable APIs against the same outcomes.
- [x] Interrupt every durable boundary, terminate a writer process, exercise torn/corrupt files, reopen and write again. Confirm no partial gold or duplicate application.
- [x] Update format, architecture and operational limits. Run complete Debug and Release gates.

Implementation checkpoint. The 41-test Release baseline passed before storage changes. The new store uses a database header, immutable typed page fragments, delta manifests, linked commit decisions and separate allocation reservations. The engine now encodes catalog, groups, indexes, audit and ETL state. Reopen and corruption gates remain open until the new tests run.

First reopen checkpoint. Release passed 46/46 tests. The retained snapshot and every logical cutoff in a seeded 50-write history matched the in-memory engine after five reopen cycles. The tests also verified old pack bytes, column page reuse, relocation, GTRI high-water gaps, pending approval, multi-page Unicode text, validated batch restart, committed retry, and export into a separate directory. The test fixture initially used the wrong random-number overload for a 64-bit Z bound. It now uses NextInt64. Crash tests are pending.

Crash checkpoint. The first combined Release run passed 53 tests including injected write/flush failures and all short decision lengths. Nine killed-process tests hit Windows sharing violations while kernel handles drained. The harness now closes the process handle and waits at most five seconds for exclusive file access only on Windows sharing error 32. It never retries database decoding. The targeted rerun passed all nine child termination cases. Full verification is still pending.

The combined Release rerun passed 62/62 tests including process termination and injected failures. Column vectors now store ordered delta offsets, presence bitmaps and the smallest of raw, run-length or dictionary value encodings. Added more tests for malformed encodings, retained lineage and incomplete exports. Final counts will follow the clean builds.

### Phase 3 acceptance — complete

The full reproduction commands above ran on Windows with .NET SDK 10.0.100. Restore succeeded. Both Debug and Release rebuilt all seven projects with zero errors and warnings. **Each passed 68 tests, 0 failed, 0 skipped.** Both headless demos exited 0. The demo exported an in-memory history, reopened it, appended a new contribution, reopened again and verified pinned 175 and current 181 with zero resolver folds during load and current reads. Interactive layout was not visually checked.

| Gate | Result |
| --- | --- |
| Process crash | Killed a dedicated writer after a page write, manifest write, page flush, root verification, decision write, decision flush, API return, allocation write and allocation flush. Each reopen recovered a complete old or new state. |
| Failure isolation | Injected an I/O exception at every observed fragment and commit boundary of a multi-table transaction. Existing pins remained valid. The uncertain writer refused new access. Retry published exactly once and a new write survived another reopen. |
| Torn and corrupt data | Tested all 64 short decision lengths, damaged checksums, pages, manifests, truncated pack, mismatched files, bad layouts and unsealed exports. Normal open rejected committed damage. Explicit recovery read the prior verified prefix without changing either file. |
| Identity and history | Verified reservations, failed insert gaps, tombstones, retained pins, sparse retractions, accepted and rejected W, page relocation, unchanged column reuse, old pack byte preservation and seeded oracle parity. |
| ETL | Staged and validated attempts reopened independently. Rejected parents stayed excluded. Ownership, stale lineage, failed attempts and idempotent receipts survived restart and export. |
| Encoding | Seed 7219 compared 90 vectors to scalar values. Each codec was used. Invalid runs, dictionary references, status tags, varints and lengths were rejected. |

[Format and recovery guide](docs/STORAGE_FORMAT.md) and [ADR-005](docs/DECISIONS.md) record the two-file layout and safety decisions. No migration or cleanup was performed on the old demo files. The test evidence covers abrupt process loss and injected faults on the local filesystem. It does not establish survival of physical device failure, loss of the initial directory entry or a drive that ignores flushes. The reference loads retained state into memory and does not reclaim retained pages.

### Next gate — Phase 4

Implement a real SQL parser, binder and parameterized executor against the verified embedded API. Start with a read pinned to one snapshot and compare its rows with the C# result before enabling additional syntax.

## Phase 4 recovery — complete

The Phase 3 baseline passed 68 tests. At that point SqlExecutor threw for every statement. The implementation-plan gate is the embedded SQL subset with an executable SQL demo, relational queries and explicit temporal reads.

- [x] Tokenize and parse a single statement, bind typed expressions and parameters against a pinned catalog, execute a real read and compare to C# on disk.
- [x] Verify joins, grouping, ordering, pagination, three-valued logic, overflow and invalid or ambiguous input.
- [x] Verify snapshot and revision cutoffs, history and exact input lookups, including corrections, rejected work and deleted rows.
- [x] Execute DDL and writes through engine constraints and durable publication. Reopen, retry and compare with C#.
- [x] Run the persistent SQL demo plus full Debug and Release builds, regression and crash suites. Publish the tested grammar and limitations.

Read checkpoint. The unchanged Release baseline passed 68/68 tests. The new SQL read suite passed 19/19. A reopened database returned 180 for current gold and 175 for a pinned snapshot in one SQL join, with zero folds. Logical Z1 returned 120 under the old pin and 125 under current approvals. History excluded rejected W2. Other checks covered ordinal ambiguity, key reuse, three-valued logic, grouping, joins, bounds and unsupported syntax. Write verification is pending.

Write checkpoint. Release SQL tests passed 31/31. SQL-created keys, VARCHAR bounds, scaled decimal values and NOT NULL constraints survived repeated opens and a later native table creation. SQL and C# constraint failures left the prior snapshot intact. SQL COMMIT BATCH durably staged without publishing. A later session promoted and retried the request, and a replacement changed 175 to 180 without erasing the later inputs. Demo, additional differential checks and full suite are pending.

Durability checkpoint. Release passed 49/49 focused SQL and writer-termination tests. Five new process kills interrupted SQL PROMOTE at page write, page flush, decision write, decision flush and return. A reopened SQL join saw only the complete old or new pair. Two injected DDL failures kept schema and constraints together. Seeds 73 and 436 compared grouped SQL to an independent calculation at 64 cutoffs. The headless demo passed, and two separate CLI processes wrote and read Ada with GTRI 1 and balance 120. Final verification follows actor-provenance and key-update checks.

### Phase 4 acceptance — complete

Restore succeeded on Windows. Debug and Release rebuilds each reported zero warnings and zero errors. Each configuration passed 108/108 tests with no skips and passed the persistent demo checks after the final actor and primary-key changes. The suite includes 35 SQL cases and five additional SQL writer-termination scenarios beyond the 68-test baseline.

```powershell
dotnet restore ZeraxisDB.sln
foreach ($config in 'Debug','Release') {
    dotnet build ZeraxisDB.sln -t:Rebuild -c $config --no-restore
    dotnet test ZeraxisDB.sln -c $config --no-build
    dotnet "demo/bin/$config/net10.0-windows/Zeraxis.Demo.dll" --verify
}
```

See the [SQL subset](docs/SQL_DIALECT.md), [two-process example](README.md) and [format extension](docs/STORAGE_FORMAT.md). SQL-created tables require readers aware of section 11. Interactive WinForms layout was not visually checked. Writer termination tests exercise process crashes on Windows. Device power loss remains untested.

### Next gate — Phase 5

Verify versioned resolver registration and schema evolution against retained snapshots. Compare accelerated replay with the deterministic full fold before enabling it.

## Phase 5 recovery — complete

The Phase 4 baseline had 108 passing tests. The registry had standalone aggregate implementations, but engine columns always selected LATEST or SUM 1.0. Recovery rebuilt only those two states and every historical read folded from the beginning.

Initial regression run passed 107/108. The Phase 4 negative test treated MAX as unsupported. Replaced it with an unknown name for Phase 5 and scheduled a positive MAX round trip. The catalog now binds exact versions. Reopen checks replay against materialized gold, including updates whose identical gold pages are deduplicated.

- [x] Bind exact trusted resolver versions and add AVG, COUNT, MIN, MAX and FIRST to engine publication and SQL.
- [x] Publish versioned schemas, preserve column identity and recompute atomically. Reject unavailable definitions at reopen.
- [x] Compare checkpoint replay with independent full folds across corrections, ordinals, snapshots and reopen.

Focused Release run passed 21/21 after correcting the new CONTRIBUTION_AT test to use named coordinates. Two seeds compared seven folds before and after corrections. Reopen and export pinned ordered versions 1.1 and 2.0 at 32 cutoffs. Missing historical and current versions blocked open. SQL round-tripped AVG, COUNT, MIN, MAX and FIRST. Seven killed writers recovered the entire old or new catalog and both recomputed rows. Full verification remains pending.

Both builds and demos passed with 123 tests per configuration, including mismatched resolver options, guarded type conversion and stale ETL after migration. Compatibility review identified that a LATEST-only rename could look readable to a legacy engine. Added a parent-linked schema marker to make older readers reject migrations and added a rename test with unchanged gold bytes. Rechecking both configurations.

- [x] Exercise persistent recovery failures, rerun both solution configurations and update contracts.

### Phase 5 acceptance — complete

The final Windows run used dotnet restore ZeraxisDB.sln and the Debug and Release loop in the Phase 4 acceptance section with quiet build output. Both full rebuilds succeeded with zero warnings and errors. Both test runs passed 124/124 with no skips. Both headless demo verifications passed. This adds 16 cases to the Phase 4 baseline. The final rename case preserved old and new historical names and allowed an amendment after reopening.

Seven writer terminations covered page write, manifest write, page flush, root verification, decision write, decision flush and return. Pre-decision failures retained the old schema. Flushed decisions retained the new one. At decision write either complete outcome was allowed. These are Windows process crashes. Physical power loss remains untested.

See [resolver behavior and examples](docs/RESOLVER_CONTRACT.md) and [format compatibility](docs/STORAGE_FORMAT.md). Checkpoints are rebuilt from durable inputs at open. The trusted host must supply every retained custom version with matching options. New tags and column alterations require a Phase 5 reader. No performance benchmark was run.

### Next gate — Phase 6

Start with GTRI-based foreign key integrity and version-aware relationship checks. Add the derived dependency graph, invalidation and lineage against the reference engine.

## Phase 4 and 5 limitation review — verified scope

- [x] Render the real WinForms demo and inspect both tabs. Verify example selection, execution and error recovery.
- [x] Expand native SQL coverage with persistent execution tests and document the coverage boundary.
- [x] Identify file reader and resolver requirements without loading custom code. Preserve rejection of unsafe downgrades.
- [x] Add opt-in durable replay checkpoints and test recovery, invalidation and corruption.
- [x] Measure persistent writes, reopen, current reads, SQL and historical replay against the reference fold.
- [x] Exercise lost or partially persisted writes in isolated fixtures and document the physical testing boundary.
- [x] Rebuild and test both configurations. Update supported contracts and remaining limitations.

WinForms review. Rendered the actual controls at 1050×720 and 800×600. Fixed line endings that visually joined SQL tokens and removed automatic selection in the diagnostics view. A failed query cleared the grid. Selecting history and running it returned five rows. Reproduce with the demo argument --verify-ui and a fresh output directory.

Storage checkpoint. Nine focused versioned replay tests passed in Release, including opt-in prefix persistence for built-ins and a versioned custom binary codec, preflight requirements inspection, export and reopen. Retain the trusted registry boundary.

SQL progress. Added set queries, derived tables, CTEs, additional joins, window calculations, predicates and scalar functions. Added statement-atomic bulk inserts, private DML transactions and SQL schema changes. The prior negative BEGIN TRANSACTION case now uses invalid trailing syntax. Persistent query, rollback and stale publication tests are running.

Second SQL checkpoint. Release passed 77/77 SQL and checkpoint recovery cases after adding correlated subqueries, temporary views, savepoints, persisted UNIQUE and defaults. Eight killed SQL transactions returned only complete pairs across two tables. Explicit GOLD and system metadata stay on the committed base during a transaction. The media simulation covered 20 combinations of missing pack tails and partial decisions, plus checksum and truncation failures after a complete decision. That test cannot certify the hardware.

Initial benchmark. Depths 32 and 256 with eight fixed rows showed fewer applied inputs during recovery with persisted prefixes and increased storage. Rerun with tiered compilation disabled for the recorded comparison.

### Final verification

- Windows restore and Debug and Release rebuilds passed with zero warnings and errors. Both full test runs passed 180/180 with zero skips. The Phase 4 reproduction loop above still applies. Both headless demos and the Release UI smoke check passed.
- Separate CLI processes wrote a transaction, inspected its catalog requirements and reopened it. A CTE with RANK returned Ada 25 and Ben 10 in that order. Final coverage also includes ADD COLUMN, scripts, multi-key shifts, expression groups, bounded rolling windows and binding failures.
- [Benchmark and commands](docs/BENCHMARKS.md) record latency, allocations, write amplification and file sizes. With 256 revisions per row, persisted prefixes reduced replay work but increased storage and did not improve median reopen time on this run.
- [SQL coverage](docs/SQL_DIALECT.md) records the implemented embedded dialect and remaining syntax gaps. [Reader requirements](docs/STORAGE_FORMAT.md) document the opt-in extension. Keep trusted registry checks and never bypass missing versions or incompatible file readers.

### Outstanding validation

Physical power interruption requires a disposable test device with a separate observer recording acknowledged commit IDs. No host shutdown was attempted. A future hardware run should compare the last acknowledged ID, recovered row pairs and historical results after restart. Require every acknowledged decision and reject split outcomes. The simulated tests do not establish device-cache durability.

At the close of Phase 5, Phase 6 was the next product gate for foreign keys, relationship integrity and derived dependencies.

## Phase 6 recovery — verified

Baseline from Phase 5 follow-up was 180 passing tests. The engine has stable GTRIs, immutable snapshots, scoped ETL and single-column uniqueness. No declared links or derived materializations existed.

- [x] Validate typed foreign keys, alternate and composite keys, nullability, cardinality, RESTRICT and key reuse through native, SQL and staged writes.
- [x] Pin both directions of the relationship index. Exercise snapshot, GOLD, pinned and business-time navigation, including historical cutoffs.
- [x] Bind a versioned acyclic derivation graph, reject contribution writes, refresh changed groups and expose lineage and stale inputs. Compare with full evaluation.
- [x] Publish definitions, links and derived materializations with the same durable decision. Verify reopen, export, relocation, corruption and process interruption.
- [x] Verify SQL execution on the persistent engine, both solution configurations, demos and updated format and behavior docs.

Implementation checkpoint. The core graph compiles in Release. Foreign keys use typed tuples and stable source coordinates. Both directions of each edge and a topological materialization are part of the candidate. Sections 14 and 15 store the catalog and canonical materialized results. SQL parser wiring initially exposed four abstract Statement constructor errors. Switched those sites to explicit Alter nodes. Verification follows.

First persistent slice. Release passed 3/3 focused tests after the parser fix. The $250 and $150 sales materialized $400. Approving a correction to $275 produced $425 while the earlier pin remained $400. The test moved an order between groups, retracted its amount, deleted and reused a business key, relocated pages, exported, and reopened both stores. Composite junction uniqueness, nullable keys, reverse links, snapshot vs pinned vs statement GOLD and zero folds on current reads passed. Business-time gaps, lineage, differential tests and process interruption remain in progress.

Focused Release verification passed 17/17. Two seeded runs checked 144 changes against independent totals and retained snapshots after reopen. Seven separate writer interruptions recovered complete old or new links and both groups. Checking optional interval restrictions and GOLD lookups before the full rebuild.

Release passed 18/18 focused cases after adding one-to-one reuse, nullable interval RESTRICT, empty INSERT SELECT protection and GOLD cutoff parity. Added target interval and alternate key lineage. The Release benchmark refreshed one group for a single edit and all 16 for 128 edits. Each matched full evaluation. Sparse publication amplified writes by 683.75× in this small workload. Full solution verification follows.

### Phase 6 acceptance

- dotnet restore ZeraxisDB.sln succeeded. For each configuration, ran dotnet build ZeraxisDB.sln -t:Rebuild -c CONFIG --no-restore, dotnet test ZeraxisDB.sln -c CONFIG --no-build and dotnet demo/bin/CONFIG/net10.0-windows/Zeraxis.Demo.dll --verify.
- Debug and Release each rebuilt with zero warnings and errors. Both passed 198/198 tests with zero skipped, including the 18 Phase 6 cases. Both demo checks passed.
- [Relationship contract](docs/RELATIONSHIPS.md), [SQL](docs/SQL_DIALECT.md) and [durable format](docs/STORAGE_FORMAT.md) describe the implementation. Active catalogs require a Phase 6 reader. Tests cover process death and corruption. No physical power loss was induced.
- Scope choices include RESTRICT, MATCH SIMPLE, explicit junction tables, integer half-open business intervals and typed materialized formulas. Composite primary keys, cascading actions and standalone CREATE RELATIONSHIP syntax remain outside this implementation. Historical navigation follows previously approved bindings. Candidate indexes are rebuilt by scan and retained in memory.

Next gate is Phase 7. Use the [benchmark](docs/BENCHMARKS.md) to assess smaller durable updates and index maintenance against the existing correctness oracle.
