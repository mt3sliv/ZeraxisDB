# ZeraxisDB C# API

[Home](../../README.md) · [SQL](../sql/README.md) · [Integrations](../etl/README.md) · [Storage](../STORAGE_FORMAT.md)

Use the database inside a .NET 10 application. From the repository root, create a console project next to the checkout and reference the SQL project. It brings in Engine, Core and Storage. For native calls alone you can reference Zeraxis.Engine instead.

```powershell
dotnet new console -f net10.0 -o ../ZeraxisSample
dotnet add ../ZeraxisSample/ZeraxisSample.csproj reference src/Zeraxis.Sql/Zeraxis.Sql.csproj
```

Each example is a separate Program.cs. Run with `dotnet run --project ../ZeraxisSample`. Relative database directories are created under your working directory.

## Reopen a catalog at checkout

Use a fresh directory for this example. The insert receipt identifies the snapshot in which the product first appeared. A real application would save the catalog snapshot it read at checkout alongside the order.

```csharp
using Zeraxis.Engine;
using Zeraxis.Sql;

object checkout;
using (var db = new PersistentDatabase("catalog.zrx"))
{
    var sql = new SqlExecutor(db);
    sql.Execute("CREATE TABLE Products (Id BIGINT PRIMARY KEY, Name TEXT, Price BIGINT)");
    var receipt = sql.Execute("INSERT INTO Products VALUES (1,'Lamp',40)");
    checkout = receipt.Rows[0]["SYSTEM_SNAPSHOT"];
    sql.Execute("UPDATE Products SET Price=45 WHERE Id=1");
}

using var reopened = new PersistentDatabase("catalog.zrx");
var session = new SqlExecutor(reopened);
var argsByName = new Dictionary<string, object?> { ["id"] = 1, ["checkout"] = checkout };
var today = session.Execute("SELECT Name, Price FROM Products WHERE Id = @id", argsByName);
var then = session.Execute("SELECT Name, Price FROM Products AT SNAPSHOT @checkout WHERE Id = @id", argsByName);
Console.WriteLine(today.Rows[0]["Price"]); // 45
Console.WriteLine(then.Rows[0]["Price"]);  // 40
```

Each SqlExecutor is a session. Execute one statement with bound values, or use ExecuteScript for trusted scripts. Query results are DataTable objects. Check DataRow.IsNull for SQL NULL. For transactions, savepoints and result receipts see the [SQL dialect](../SQL_DIALECT.md).

## Correct an earlier value

The opening 100 and three deposits add up to 175. A deposit of 20 should have been 25. The example holds a snapshot before the correction so the two answers can be compared.

```csharp
using Zeraxis.Core;
using Zeraxis.Engine;

using var db = new InMemoryEngine();
db.CreateTable("Customers", ("Name", ValueKind.Text, Resolution.Latest),
    ("Balance", ValueKind.Int64, Resolution.Sum));
var id = db.Insert("Customers", "C1", ("Name", "Ada"), ("Balance", 100L));
var z1 = db.Append(Input.Add(id, "Balance", 20));
db.Append(Input.Add(id, "Balance", 30));
db.Append(Input.Add(id, "Balance", 25));
var s1 = db.Current;
var w1 = db.StageAmendment(z1, Amendment.Original, Input.Add(id, "Balance", 25));
Console.WriteLine(db.Current.Read(id, "Balance").Value);          // 175, pending
db.Approve(w1, "reviewer");
Console.WriteLine(s1.Read(id, "Balance").Value);                  // 175
Console.WriteLine(db.Current.Read(id, "Balance").Value);          // 180
Console.WriteLine(db.Current.ReadAt(id, "Balance", z1).Value);    // 125
```

ReadAt includes the selected revision. At that point the corrected inputs total 100 + 25. The saved snapshot still sees the original 20. For subsequent corrections supply the accepted amendment as parent. Restage if the base snapshot changes before approval. The host supplies trusted actor identities.

## Open or create a durable database

```csharp
using Zeraxis.Core;
using Zeraxis.Engine;

using (var db = new PersistentDatabase("accounts.zrx"))
{
    if (!db.Current.Tables.ContainsKey("Accounts"))
        db.CreateTable("Accounts", ("Balance", ValueKind.Int64, Resolution.Sum));
    if (db.Current.Find("Accounts", "A") is null)
        db.Insert("Accounts", "A", ("Balance", 100L));
}

using var reopened = InMemoryEngine.LoadFromDirectory("accounts.zrx");
var account = reopened.Current.Find("Accounts", "A")!.Value;
Console.WriteLine(reopened.GetGoldBalance(account)); // 100
```

Dispose the writer before opening another handle. Keep database.zrx and pages.zpk together. Use SaveToDirectory to export an independent copy to a new or empty directory. InMemoryEngine retains data only for the process lifetime unless exported.

## Reading the model

A table has rows, columns and keys. ZeraxisDB adds two coordinates to describe how a value changed. The four coordinates are logical. Only changed inputs need new history entries.

| Coordinate | Meaning | Example |
| --- | --- | --- |
| X | A database-wide row identifier called a GTRI | Ada's account keeps its identity when its business key changes. |
| Y | A stable column identifier | Renaming Balance preserves its history. |
| Z | An original revision in logical order | A deposit contributes 20 to Balance. |
| W | An amendment to a particular revision | A reviewer approves replacing that 20 with 25. |

The engine stores the current approved result at **XY**, called **gold**. Ordinary reads use this materialized value directly. A column's **resolver** determines how its approved inputs combine. For example, `LATEST` selects the most recent effective name assignment and `SUM` adds contributions to a balance. Correcting an older deposit can change today's balance even when correcting an older name leaves today's name unchanged.

### Three ways to ask about the past

| Question | SQL selector |
| --- | --- |
| What did the report show when it ran? | `AT SNAPSHOT @prior` |
| What was the balance through a particular revision, including corrections approved since then? | `AT REVISION @z` |
| What was the balance through that revision using only approvals known when the report ran? | `AT REVISION @z AS KNOWN AT SNAPSHOT @prior` |

A **snapshot** pins a consistent view of the schema, rows, relationships and approvals. A **revision** sets an inclusive cutoff on the original inputs. Business time, such as the date a price took effect, is separate from both. The [SQL guide](../SQL_DIALECT.md#time-and-history) shows how to bind parameters and compare snapshots.

See [architecture](../ARCHITECTURE.md) for identity and publication rules, and [resolver versions](../RESOLVER_CONTRACT.md) for custom registration and historical replay.
