# ETL and application integrations

[Home](../../README.md) · [C# API](../api/README.md) · [ETL contract](../ETL_SEMANTICS.md) · [SQL dialect](../SQL_DIALECT.md)

Use a scoped batch when an external system can resend a complete set of records, such as a day's sales, a supplier's catalog or a warehouse stock count. ZeraxisDB reconciles the new set with the last approved set for that scope.

**A replacement must be complete.** Omitting an earlier input retracts that contribution. For a stream that sends only changed items, use individual writes or reconstruct the full scope before replacing it.

## Replace Monday and preserve Tuesday

An account opens with 100. Monday contributes 20 and 30. Tuesday contributes 25. A corrected Monday file changes 20 to 25, removes 30 and adds 5. Tuesday stays intact.

| Step | Calculation | Balance |
| --- | --- | ---: |
| Original | 100 + 20 + 30 + 25 | 175 |
| Corrected Monday | 100 + 25 + 5 + 25 | 155 |
| Same request in a different order | Original receipt returned | 155 |

Follow the [C# setup](../api/README.md), then use this standalone Program.cs.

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

## Connect a source system

1. Choose a stable scope such as source and business date. Use DefineScope to grant only the rows and fields the source owns.
2. Use stable source identifiers across deliveries. Supply ContributionKey when a record contributes several inputs to the same field.
3. Stage the complete set. Use ValidateAttempt for a separate review step. PromoteAttempt publishes the validated changes together or leaves the earlier snapshot visible.
4. Persist the idempotency key before sending the request. Reuse it with the same content on retry. Use a new key for a corrected delivery. For durable retries, open PersistentDatabase and reuse the existing grants and record identities on restart.
5. Record the publication snapshot and execution ID. Declare dependencies for downstream work and check stale flags before consuming its results.

The host owns scheduling, source files, authentication and external side effects. The [ETL contract](../ETL_SEMANTICS.md) details conflicts, rejected attempts, lineage and recovery.
