# ZeraxisDB SQL quick start

[Home](../../README.md) · [C# API](../api/README.md) · [Full dialect](../SQL_DIALECT.md)

## Build and run the demo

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
@'
SELECT SYSTEM_GTRI,* FROM Demo;
SELECT Balance FROM Demo AT REVISION 0;
SELECT SYSTEM_REVISION, Balance FROM HISTORY(Demo, 'Balance') ORDER BY SYSTEM_REVISION;
'@ | dotnet demo/bin/Release/net10.0-windows/Zeraxis.Demo.dll --sql .\example.zrx
```

The second query returns the opening balance of **100**. The history query shows two contributions, **100** at revision 0 and **20** at revision 1. The current balance of **120** is their sum.

The CLI reads one statement per line. In an application, use `SqlExecutor.Execute` with bound parameters. It returns a `DataTable` for queries and a receipt with the publication snapshot for approved writes.

Use `--inspect .\example.zrx` in place of `--sql .\example.zrx` to check reader requirements without executing custom code. The [SQL guide](../SQL_DIALECT.md) includes transactions, savepoints, CTEs, windows, subqueries, bulk writes and schema changes. To exercise the real Windows controls, pass `--verify-ui` followed by a fresh directory for the three renderings.

## Calculate a total across tables

Foreign keys bind to stable row identities. If a customer is deleted and another customer later receives the same business key, historical links still identify the original customer. Ordinary SQL joins compare values.

A relationship can follow the source snapshot (`SNAPSHOT`), read the target at statement gold (`GOLD`), preserve the target at binding time (`PINNED`), or select an effective interval (`BUSINESS_TIME`).

Two orders worth 250 and 150 belong to the same customer. Run each line in a fresh database using the CLI above.

```sql
CREATE TABLE Customers (Id BIGINT PRIMARY KEY, Name TEXT, Lifetime BIGINT);
CREATE TABLE Orders (Id BIGINT PRIMARY KEY, Customer BIGINT NOT NULL CONSTRAINT Buyer REFERENCES Customers(Id), Amount BIGINT);
ALTER TABLE Customers ALTER COLUMN Lifetime DERIVED FROM SUM(Orders.Amount) VIA Buyer;
INSERT INTO Customers VALUES (1,'Ada');
INSERT INTO Orders VALUES (10,1,250),(11,1,150);
SELECT Name, Lifetime FROM Customers;
```

The result is Ada and **400**. The engine maintains `Lifetime` as a read-only calculation. Approving a correction to an order refreshes the affected customer's total in the same publication. Moving an order refreshes both customers. Inspect `SYSTEM_DEPENDENCIES` for the inputs and `SYSTEM_DERIVED_VALUES` for versions and stale flags.

See [relationships](../RELATIONSHIPS.md) for typed keys, interval boundaries and the supported calculation operators.

## Compatibility

The SQL dialect supports composite foreign keys and unique constraints, single-column primary keys and RESTRICT actions. Cascading actions and transactional DDL are unsupported. Databases with relationship definitions or derived materializations require a Phase 6 reader. Custom resolvers require the host registry on reopen. Review [reader requirements](../STORAGE_FORMAT.md) before sharing a database.
