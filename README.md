# ZeraxisDB

**Query the present. Reopen the past. Correct a mistake without losing the original.**

ZeraxisDB is an embedded relational database for .NET applications and integrations. Use SQL or C# to work with tables, transactions and relationships. The engine keeps current values ready to read and lets you revisit earlier versions of the same data.

[Try it](#try-it) · [C# API](docs/api/README.md) · [SQL](docs/sql/README.md) · [Integrations](docs/etl/README.md) · [Architecture](docs/ARCHITECTURE.md)

## What did the customer see?

A customer places an order while a product costs **$40**. The price later changes to **$45**. Your storefront needs the latest price, customer support needs the catalog as it appeared at checkout, and your order record needs the amount actually charged.

With ZeraxisDB, the storefront can run a normal query. Save the snapshot ID at checkout and support can run the same query against that version. Store the agreed charge on the order so it stays independent of catalog changes.

```sql
SELECT Name, Price FROM Products WHERE Id = @id;
SELECT Name, Price FROM Products AT SNAPSHOT @checkout WHERE Id = @id;
```

The first query returns **$45** and the second returns **$40**. [Run this example in C#](docs/api/README.md#reopen-a-catalog-at-checkout) with a database that survives a restart.

## What you can build

| Application | What ZeraxisDB gives you |
| --- | --- |
| Inventory and reservations | Record changes in quantity and read the available total directly. A correction can target one earlier movement. |
| Collaborative tools | Pin a consistent version while a user reviews changes. Publish related edits together in a transaction. |
| Catalogs and pricing | Follow the current product, preserve a particular version or select the price effective on a business date. |
| Dashboards and reporting | Save a snapshot ID with a report, reproduce the original figures and compare them with corrected totals. |
| Connected applications | Match records across repeated deliveries, retry a request safely and trace which inputs produced a value. |

## How it works

**Current reads stay simple.** ZeraxisDB stores the resolved value of each field. A regular `SELECT` reads that value directly, without replaying its history. A name usually uses `LATEST`. An inventory count can use `SUM` so receipts and withdrawals contribute to the total. [Choose how a column resolves](docs/RESOLVER_CONTRACT.md).

**Corrections preserve the original.** If a stock receipt recorded 20 units and should have recorded 25, amend that receipt. Once approved, the current total increases by five. An earlier snapshot still shows what the warehouse saw before the correction. [See the correction API](docs/api/README.md#correct-an-earlier-value).

**Relationships survive changes to business keys.** Each row has a permanent database-wide identity. Renaming a key keeps that identity. Reusing a deleted key creates a new identity, so historical links still point to the original record. [Explore relationship policies](docs/RELATIONSHIPS.md).

**Calculated values update together.** Declare a customer's lifetime sales as the sum of their orders. Moving an order updates both customers' totals in the same publication. Readers see a consistent result, and the database can show which inputs contributed to it. [Try a derived column](docs/sql/README.md#calculate-a-total-across-tables).

## Try it

The engine runs inside your application, in memory or on disk. The full solution includes a Windows Forms demo. From the repository root on Windows with the .NET 10 SDK, run

```powershell
dotnet restore ZeraxisDB.sln
dotnet build ZeraxisDB.sln -c Release -t:Rebuild
dotnet run --project demo -c Release --no-build
```

For a terminal walkthrough, [create a database and query it from a second process](docs/sql/README.md). To embed the engine directly, [start with the C# API](docs/api/README.md).

## Deployment and maturity

The current implementation supports one writer with exclusive file access and immutable snapshots for readers in the same process. The host application manages access and authentication. There is no separate database server to install.

The persistent engine restores retained state into memory on open. History grows without automatic pruning, and rebuilding relationship indexes can make small updates expensive. Review the [benchmarks](docs/BENCHMARKS.md) and [storage and recovery guide](docs/STORAGE_FORMAT.md) when sizing an application.

See [implementation status](docs/IMPLEMENTATION_STATUS.md) for tested features, [recovery checks](RECOVERY_PLAN.md) for failure scenarios and the [implementation plan](ZERAXISDB_IMPLEMENTATION_PLAN.md) for future work.
