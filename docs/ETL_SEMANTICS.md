# Phase 2 embedded ETL contract

A batch replaces the complete set of contributions owned by one logical scope. A retry uses the same idempotency key. A new run of the same scope uses a new key. Use InMemoryEngine for a volatile database or PersistentDatabase to retain decisions across restarts.

## Example

```csharp
using Zeraxis.Core;
using Zeraxis.Engine;

using var db = new InMemoryEngine();
db.CreateTable("Accounts", ("Balance", ValueKind.Int64, Resolution.Sum));
var account = db.Insert("Accounts", "A", ("Balance", 100L));
var monday = new Batch("Sales", "Monday") { Watermark = "file-1" };
var tuesday = new Batch("Sales", "Tuesday");
var target = new BatchTarget("Accounts", "Balance", account);
db.DefineScope(monday.Scope, target);
db.DefineScope(tuesday.Scope, target);

BatchInput Sale(string source, long amount) =>
    new("Accounts", source, "Balance", amount, account);

PromotionResult Load(Batch batch, params BatchInput[] inputs)
{
    var staged = db.StageBatch(batch, inputs, "loader");
    var result = db.PromoteAttempt(staged.Id, "reviewer");
    if (!result.Success) throw new InvalidOperationException(result.Message);
    return result;
}

Load(monday, Sale("a", 20), Sale("b", 30));
Load(tuesday, Sale("c", 25));
var old = db.Current;
var replacement = new Batch("Sales", "Monday") { Watermark = "file-2" };
var published = Load(replacement, Sale("a", 25), Sale("d", 5));
var retry = Load(replacement, Sale("d", 5), Sale("a", 25));
Console.WriteLine(old.Read(account, "Balance").Value);         // 175
Console.WriteLine(db.Current.Read(account, "Balance").Value);  // 155
Console.WriteLine(retry == published);                         // True
```

## Scope and identity

- BatchScope contains the definition name and business key. Include the partition or business interval in that key. String identities use ordinal comparison. Business time does not determine logical revision order.
- DefineScope fixes the grants for the lifetime of the engine. A target with a GTRI grants that table, column and existing row. A target without a GTRI permits creation for stable source identities in this scope. Each written column requires its own grant. Multiple scopes can have explicit grants to the same cell. The embedded caller is trusted to declare grants and actor labels.
- BatchInput requires either an existing Record or a NewKey. To insert a row, grant a target without a GTRI and pass NewKey with the initial primary key. Repeat the same NewKey for this source on subsequent runs, even after ChangeKey. The saved GTRI directs updates. A new source cannot claim an occupied primary key. A deleted binding cannot attach to a replacement row.
- Table and SourceKey identify a source record within the scope. Column and ContributionKey distinguish individual inputs. Duplicate coordinates or inconsistent bindings fail. Several source records may feed a single explicitly granted GTRI. Values must be string, long or null and match the column. Use a stable contribution key when one source produces multiple inputs for a cell.

## Replacement

Reconciliation compares against the last promoted map in the pinned snapshot. First-time row creations receive distinct original lifecycle revisions. All newly introduced input keys in that run share one additional original Z. Their ordinals follow table, source key, column and contribution key order. Resolvers use logical Z and ordinal, independent of file order and approval time.

| Condition | Result |
| --- | --- |
| Same fingerprint and still present | Retain the coordinate without a new value |
| Changed value or returning retracted key | Amend the original Z at its existing ordinal |
| Missing previously present key | Retract only that input, retaining the binding |
| Explicit NULL | Store a present null input |
| Empty replacement | Retract all present contributions of this scope |

Each affected old Z gets a single sparse W against its accepted parent. Direct StageAmendment cannot edit a batch revision. Omission never deletes a row. A distinct execution with unchanged content still publishes lineage and a new snapshot. An identical retry returns the earlier committed result without a publication.

## Attempts and decisions

StageBatch(batch, inputs, author) freezes the request before returning. ValidateAttempt(id) constructs a private candidate. PromoteAttempt(id, actor) validates automatically if needed and checks the base under the writer lock. RejectAttempt and AbandonAttempt record the actor and reason. Use GetAttempt(id) to fetch the current immutable record and Attempts(scope) for the numbered log. A returned record is a point-in-time view.

- Malformed API arguments such as mutable payload types fail before staging. Validation failures retain an attempt and diagnostic. Use a new idempotency key to change a staged payload. Restage unchanged content after a stale base with a fresh execution ID.
- SHA-256 digests cover canonical output values and the request metadata, including scope, pipeline version, watermark and declared inputs. The key is database-wide. Input order, author, execution ID and current base are excluded. A conflicting request fails. Concurrent identical requests can validate independently but publish once.
- Candidate row IDs are consumed even after failure. New Z numbers remain provisional until promotion. Reserved W numbers survive rejection. Inspect rejected originals through their execution record, since provisional Z numbers may be reassigned. Approved revisions include their execution ID.
- Promotion installs every changed cell, table, key, accepted revision, ownership map and dependency flag in one snapshot. Checked overflow, stale publication or invalid scope leaves gold unchanged. The engine retains audit metadata, digests and resolved changes. It does not archive external source files.

## Lineage and consistency

InputSnapshots records exact historical snapshot IDs as provenance. Declare freshness requirements through Dependencies for effective batch execution IDs and InputRevisions for direct non-batch Z/W pairs. The engine rejects missing, stale, superseded or cyclic dependencies. Replacing an execution marks its consumers stale transitively, even if values match. An approved direct correction similarly invalidates consumers of the original revision. Rejection leaves downstream flags unchanged.

Check snapshot.Batches[scope].Stale when reading related outputs. Previous materialized values remain readable while stale. A composite promotion that declares a stale dependency fails. Refresh upstream first, then rerun downstream with the new execution IDs. No scheduler, automatic source discovery or rollback of external side effects is provided.

## Compatibility and limits

The one-argument StageBatch overload returns the older mutable Balance builder. Finish editing before submission. Its first submission can declare the listed Balance targets implicitly. GTRI and ordinal supply stable identifiers, and the engine assigns revisions. Use the immutable overload for empty replacement, new rows, multiple tables and explicit preapproval validation. Keep a single input-key convention per scope.

## Schema changes

Reconciliation uses the resolver pinned to the attempt base. LATEST assigns, while the other supported resolvers consume contributions. A schema change makes earlier staged and validated attempts stale. Restage against the new catalog. A resolver change preserves source ownership and ordinals. The engine rejects renaming or retyping a granted column because grant and contribution keys include its name and expect the existing input kind.

## Durable retries

PersistentDatabase stores the staged input vector, validated candidate changes and output map, approved and rejected attempts, request digests, ownership, dependency pins and committed results. Every completed transition of the immutable attempt API survives reopen. The compatibility builder is mutable caller-side staging until its first submission.

Keep the original idempotency GUID and exact request metadata outside the process. After an I/O error, close the failed instance and reopen the directory. GetAttempt can look up a known execution ID. Resubmit the same batch and inputs with the same GUID to recover a committed receipt without applying it twice. A different attempt with a stale base must be restaged. External pipeline side effects are outside the database transaction.

## Foreign keys and calculated fields

An attempt may supply a parent and child in either order. The engine checks the entire candidate before promotion. Invalid references and calculation failures leave the published graph unchanged. ETL cannot target derived fields, and an existing grant prevents converting that column to a calculation. Derived refresh is synchronous. Stale upstream batch outputs can still affect fresh calculations. GoldSnapshot.IsStale follows direct dependencies, including relationship inputs, and SYSTEM_DERIVED_VALUES exposes the flag. A rerun with current dependency receipts can clear it. Earlier snapshots preserve their own lineage and stale state.
