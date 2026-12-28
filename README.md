# ZeraxisDB

A version-native, ETL-oriented relational database engine emphasizing reproducible history, sparse amendments (Z/W model), materialized authoritative "gold" values (XY), and per-column temporal resolvers (LATEST, SUM, etc.).

## Status

Phases 1–6 provide embedded C# and [SQL](docs/SQL_DIALECT.md) access to in-memory and directory-backed databases, scoped ETL reruns, [version-aware relationships and derived columns](docs/RELATIONSHIPS.md), and recovery. See the [recovery plan](RECOVERY_PLAN.md) for verified commands, acceptance results and pending gates. [Implementation status](docs/IMPLEMENTATION_STATUS.md) links the current contracts.

## Build and run

Use .NET 10 on Windows for the full solution, which includes a Windows Forms demo.

```powershell
dotnet restore ZeraxisDB.sln
dotnet build ZeraxisDB.sln -c Release -t:Rebuild
dotnet test ZeraxisDB.sln -c Release --no-build
dotnet run --project demo -c Release --no-build
```

## Run SQL across two processes

After the Release build, run this PowerShell example in the repository root with a fresh database directory. The first process writes the data. The second reopens it and returns GTRI 1, Id 1, Ada and balance 120.

```powershell
@'
CREATE TABLE Demo (Id BIGINT PRIMARY KEY, Name VARCHAR(30), Balance BIGINT RESOLVE SUM);
INSERT INTO Demo (Id,Name,Balance) VALUES (1,'Ada',100);
CONTRIBUTE INTO Demo (Id,Balance) VALUES(1,20);
'@ | dotnet demo/bin/Release/net10.0-windows/Zeraxis.Demo.dll --sql .\example.zrx
'SELECT SYSTEM_GTRI,* FROM Demo;' | dotnet demo/bin/Release/net10.0-windows/Zeraxis.Demo.dll --sql .\example.zrx
```

The CLI reads one statement per line. Creating a table through SQL adds [catalog rules](docs/STORAGE_FORMAT.md) that require a Phase 4 reader on subsequent opens.

Use `--inspect .\example.zrx` in place of `--sql .\example.zrx` to check reader requirements without executing custom code. The [SQL guide](docs/SQL_DIALECT.md) includes transactions, savepoints, CTEs, windows, subqueries, bulk writes and schema changes. To exercise the real Windows controls, pass `--verify-ui` followed by a fresh directory for the three renderings.

## Versioned resolvers

The [resolver guide](docs/RESOLVER_CONTRACT.md) shows how to change a SUM column to AVG, reopen the database and compare both catalogs. Phase 5 also supports COUNT, MIN, MAX, FIRST and explicitly registered C# resolvers. New resolver tags require a Phase 5 reader. Custom databases require the host registry on reopen. Extended rules, added columns and optional durable checkpoints require this release. See the [benchmark results](docs/BENCHMARKS.md) for the recovery and storage trade-off.

## A real correction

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
db.Approve(w1, "reviewer");
Console.WriteLine(s1.Read(id, "Balance").Value);                  // 175
Console.WriteLine(db.Current.Read(id, "Balance").Value);          // 180
Console.WriteLine(db.Current.ReadAt(id, "Balance", z1).Value);    // 125
```

The [architecture](docs/ARCHITECTURE.md) describes identity, snapshots and approval. The [implementation plan](ZERAXISDB_IMPLEMENTATION_PLAN.md) also describes future work. InMemoryEngine keeps data in memory unless you export it.

## Scoped ETL reruns

The [ETL example and contract](docs/ETL_SEMANTICS.md) shows how to declare output grants, stage a file, approve a replacement and retry safely. The demo reruns Monday while retaining Tuesday. It checks a balance of 175 before replacement and 155 after one change, one addition and one retraction. Retrying in a different order returns the original publication.

## Durable databases

Use a new or empty directory for a new database. PersistentDatabase writes each successful change before returning. Dispose closes the files. An existing database reopens with the same API.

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

Keep database.zrx and pages.zpk together. The [storage and recovery guide](docs/STORAGE_FORMAT.md) covers durable retries, export, exclusive access, read-only recovery and limits. The demo uses a disposable temporary directory. It does not touch the old demo_db files.
