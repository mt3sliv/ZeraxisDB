# Zeraxis SQL — embedded feature guide

SqlExecutor.Execute executes one statement against its supplied InMemoryEngine or PersistentDatabase. Each executor is a session. Dispose the database after use. Results are materialized DataTable objects with DBNull.Value for SQL NULL. A write returns a one-row receipt with STATUS, ROWS_AFFECTED, SYSTEM_SNAPSHOT, SYSTEM_GTRI and SYSTEM_EXECUTION where applicable. A result snapshot on a retry is the original publication.

## Persistent example

```csharp
using Zeraxis.Engine;
using Zeraxis.Sql;

using (var db = new PersistentDatabase("sales.zrx"))
{
    var sql = new SqlExecutor(db, "operator");
    sql.Execute("""
        CREATE TABLE Customers (
            CustomerId BIGINT PRIMARY KEY,
            Name VARCHAR(80) NOT NULL,
            Balance DECIMAL(18,2) RESOLVE SUM MATERIALIZED
        )
        """);
    sql.Execute("INSERT INTO Customers(CustomerId,Name,Balance) VALUES(@id,@name,@amount)",
        new Dictionary<string, object?> { ["id"] = 1, ["name"] = "O'Brien", ["amount"] = 100m });
    sql.Execute("CONTRIBUTE INTO Customers(CustomerId,Balance) VALUES(1,20.25)");
}
using var reopened = InMemoryEngine.LoadFromDirectory("sales.zrx");
var result = new SqlExecutor(reopened).Execute("SELECT Name,Balance FROM Customers WHERE CustomerId=@id",
    new Dictionary<string, object?> { ["id"] = 1 });
Console.WriteLine(result.Rows[0]["Balance"]); // 120.25
```

Use a fresh directory for this example. SQL-created tables use the same catalog, constraints, audit, snapshots, commit decisions and recovery path as C# calls.

## Statement rules

- Case-insensitive keywords, identifiers and parameter names. A double-quoted identifier permits spaces and escaped double quotes. A single quoted string escapes a quote by doubling it. Line comments start with two hyphens. Block comments use slash-star and star-slash. One optional trailing semicolon. Maximum statement length 1,048,576 UTF-16 code units and 8,192 tokens. Expression depth and join count are bounded.
- Pass values through @name parameters. Dictionary keys can include or omit @. Accepted values include string, bool, integral CLR primitives, decimal, Guid, Gtri, GoldSnapshotId, RevisionId, Amendment, null and DBNull. Signed and small integral values normalize to Int64. GTRIs use UInt64. Parameters cannot substitute identifiers or SQL syntax.
- SqlException gives line and column. An invalid statement cannot partially publish rows. Storage errors propagate as I/O errors. Follow the [recovery guide](STORAGE_FORMAT.md) after an uncertain decision.
- Outside a transaction the executor pins one snapshot for each statement. AT SNAPSHOT GOLD uses this pin throughout. An explicit snapshot must already exist at that pin. A stale write fails before mutation. Use one pinned snapshot explicitly across statements if required.
- The embedded host is trusted. The optional actor string labels audit entries. There is no SQL authentication or server endpoint.

## Schema and writes

Declare one inline PRIMARY KEY of type BIGINT, TEXT or VARCHAR(n) and at least one data column. SYSTEM_ names are reserved. The primary key projects first and is separate from the row's GTRI. Existing native C# tables expose their string key as SYSTEM_KEY. Use SYSTEM_GTRI explicitly to project the immutable unsigned identity.

| Declaration | Semantics |
| --- | --- |
| BIGINT, INT, INTEGER | Signed 64-bit integer with checked arithmetic |
| TEXT, VARCHAR(n) | Ordinal strings. VARCHAR length is 1 to 2,000,000 UTF-16 code units |
| DECIMAL(p,s) | Fixed-point, 1 ≤ p ≤ 18 and 0 ≤ s ≤ p. Reject overflow or assignments that require rounding |
| RESOLVE LATEST | Default. An explicit NULL is an assignment |
| RESOLVE SUM | Numeric only. Ignore NULL inputs. Empty sum is NULL |
| RESOLVE AVG | BIGINT inputs, decimal projection. Ignore NULL |
| RESOLVE COUNT | BIGINT inputs, BIGINT non-null count, including zero for empty histories |
| RESOLVE MIN, RESOLVE MAX | Numeric minimum or maximum, ignoring NULL |
| RESOLVE FIRST | First non-null contribution in logical order, including text |
| UNIQUE | One column or a table-level tuple. Enforced on non-null live gold values for all writers, including amendments |
| DEFAULT literal | Omitted input on INSERT. Numeric, text or NULL. Explicit NULL overrides the default |
| NOT NULL | Validate the final materialized result before publishing |
| MATERIALIZED | Optional, the only storage mode |

DECIMAL is projected as System.Decimal. Direct C# engine and ETL calls use scaled Int64 units. For example 120.25 at scale two is 12025L. Table.Rules exposes scale, precision, lengths and nullability. Engine validation applies to all writers. See [format compatibility](STORAGE_FORMAT.md).

```sql
INSERT INTO Customers(CustomerId, Name, Balance) VALUES(1, 'Ada', 100.00);
CONTRIBUTE INTO Customers(CustomerId, Balance) VALUES(1, 20.00);
UPDATE Customers SET Name = @newName WHERE CustomerId = @id;
UPDATE Customers SET CustomerId = @newId WHERE CustomerId = @id;
DELETE FROM Customers WHERE CustomerId = @id;
```

Each line is a separate statement. INSERT accepts multiple tuples or a SELECT with the same width. Without a column list supply the key first and all value columns in column ID order. Omitted values without defaults are absent. Ordinary UPDATE targets LATEST only. A multi-row key change moves rows into available keys first. Cycles and duplicate keys fail atomically. All assigned expressions read the prior row. Ordinary CONTRIBUTE appends inputs to non-LATEST columns on an existing row. DELETE tombstones matching rows. UPDATE and DELETE without WHERE affect all live rows. A multi-row statement publishes one snapshot. Each deleted record has a separate logical lifecycle revision. Reusing a deleted key allocates a new GTRI.

CREATE TABLE IF NOT EXISTS returns EXISTS for an existing table. The engine does not compare schemas in this case. SQL defaults are recorded as original inputs on SQL and native inserts. ETL submissions remain explicitly scoped.

```sql
ALTER TABLE Customers ADD COLUMN Visits BIGINT RESOLVE SUM;
ALTER TABLE Customers RENAME COLUMN Visits TO OrdersPlaced;
ALTER TABLE Customers ALTER COLUMN OrdersPlaced SET RESOLVE MAX;
ALTER TABLE Customers ALTER COLUMN Absolute TYPE TEXT;
```

ADD creates a nullable BIGINT or TEXT column without backfill. TYPE changes the input kind subject to the [conversion rules](RESOLVER_CONTRACT.md). Columns with defaults must retain their type. SET RESOLVE accepts an optional VERSION '2.0' after the resolver name. The host must register that exact version. All these changes publish a new schema and preserve older catalogs.

## Transactions and scripts

ExecuteScript parses a semicolon-separated script before executing statements and returns a list of result tables. Pass the same parameter dictionary as Execute. The token and length bounds apply to the entire script. A runtime error stops execution. Earlier autocommitted statements stay committed. Use explicit transactions for atomic groups of writes.

```sql
BEGIN TRANSACTION;
INSERT INTO Customers(CustomerId, Name, Balance) VALUES (2,'Bea',30),(3,'Cy',40);
SAVEPOINT review;
DELETE FROM Customers WHERE CustomerId=2;
ROLLBACK TO review;
RELEASE SAVEPOINT review;
COMMIT;
```

BEGIN pins a base. A session reads its own pending writes. Other sessions see approved snapshots. Explicit GOLD, history and system views use the committed base. Each write returns PENDING without a published snapshot. COMMIT checks that the base is still current and publishes all row revisions in one decision. A read-only commit publishes nothing. ROLLBACK discards the branch. GTRIs consumed by aborted work remain reserved. Errors require ROLLBACK or ROLLBACK TO an existing savepoint before further work. Restaging on a fresh base is necessary after a conflicting publication. DDL, temporary view management and ETL batches run outside DML transactions.

## Reading and grouping

```sql
SELECT c.Name, COUNT(*) AS Orders, SUM(o.Amount) AS Total
FROM Customers AS c
JOIN Orders AS o ON o.CustomerId = c.CustomerId
WHERE o.Amount IS NOT NULL
GROUP BY c.Name HAVING SUM(o.Amount) > @minimum
ORDER BY Total DESC, c.Name ASC LIMIT 20 OFFSET 0;
```

- SELECT supports constants without FROM, ALL, DISTINCT, *, alias.*, optional AS aliases, up to 16 INNER, LEFT, RIGHT or FULL joins with ON, CROSS and comma joins, WHERE, GROUP BY columns, expressions or positions, HAVING, ORDER BY expressions, names or positions, LIMIT and OFFSET or OFFSET … ROWS FETCH NEXT … ROWS ONLY. Table aliases may omit AS. Ambiguous names fail binding even on empty sources. Duplicate result labels receive numeric suffixes.
- Expressions support parentheses, TRUE, FALSE, NULL, comparisons, IS NULL, IS NOT NULL, AND, OR, NOT, unary signs, addition, subtraction, multiplication, division and remainder. Integer division truncates toward zero. Mixed decimal arithmetic uses checked CLR decimal operations. Comparisons propagate UNKNOWN from NULL. Only TRUE passes a predicate.
- COUNT(*), COUNT(expression), SUM, AVG, MIN and MAX. Value aggregates ignore NULL. COUNT returns Int64, AVG returns decimal. A global aggregate on an empty source emits one row. Only COUNT yields zero.
- Text comparison uses ordinal order. Ascending order places NULL first, descending last. Without ORDER BY, row order is unspecified. Include a unique final sort key for repeatable pagination. LIMIT and OFFSET accept nonnegative Int32-range integer constants or parameters.
- Execution uses materialized scans, nested-loop joins, filtering, grouped aggregation, ordering and projection. Joins and sorts can buffer rows. This reference executor has no optimizer or spill-to-disk support.

### Composable queries

- Use derived tables with aliases, nonrecursive WITH definitions, scalar subqueries, EXISTS, IN and single-level correlation. A scalar subquery must return one column and at most one row.
- UNION, UNION ALL, INTERSECT and EXCEPT align columns by position and require compatible types. INTERSECT binds first. Final sorting and pagination operate on the combined result.
- CASE supports searched and simple forms. Predicates include BETWEEN, IN, LIKE with % and _, and their NOT forms. Use || to concatenate with NULL propagation or CONCAT to treat NULL as empty. Text matching is case-sensitive.
- Functions include COALESCE, NULLIF, CAST to BIGINT, TEXT, DECIMAL or BOOLEAN, ABS, ROUND, FLOOR, CEILING, UPPER, LOWER, TRIM, LTRIM, RTRIM, LENGTH, CHAR_LENGTH, REPLACE and SUBSTRING or SUBSTR with one-based positions. ROUND uses midpoint rounding away from zero.
- Aggregates accept DISTINCT. Window functions include ROW_NUMBER, RANK, DENSE_RANK, LAG and LEAD with optional nonnegative offset, and the five aggregates. Use PARTITION BY and ORDER BY. Aggregate windows default to the partition without ordering or through the current peer group with ordering. ROWS BETWEEN n PRECEDING AND CURRENT ROW and UNBOUNDED PRECEDING are supported. Window grouped results via a derived table.
- CREATE TEMP VIEW name AS SELECT … stores a parameter-free query in this session. It reevaluates at read time. DROP VIEW removes a temporary view. Schema changes can invalidate a view.

```sql
WITH totals AS (
    SELECT Name, SUM(Balance) AS amount
    FROM Customers WHERE Name IS NOT NULL GROUP BY Name
)
SELECT Name, amount, DENSE_RANK() OVER (ORDER BY amount DESC) AS position
FROM totals ORDER BY position, Name;
```

## Time and history

```sql
SELECT * FROM Customers AT SNAPSHOT GOLD;
SELECT * FROM Customers AT SNAPSHOT @prior;
SELECT * FROM Customers AT REVISION @z AS KNOWN AT SNAPSHOT @prior;

SELECT a.CustomerId, b.Balance AS Previous, a.Balance - b.Balance AS Difference
FROM Customers AT SNAPSHOT GOLD AS a
JOIN Customers AT SNAPSHOT @prior AS b ON a.SYSTEM_GTRI = b.SYSTEM_GTRI;

SELECT SYSTEM_GTRI, SYSTEM_REVISION, SYSTEM_AMENDMENT, SYSTEM_ORDINAL, Balance
FROM HISTORY(Customers, 'Balance') AT SNAPSHOT @prior
ORDER BY SYSTEM_REVISION, SYSTEM_AMENDMENT, SYSTEM_ORDINAL;

SELECT CustomerId, VALUE_AT(Balance, REVISION => 1) AS Resolved,
       CONTRIBUTION_AT(Balance, REVISION => 1, AMENDMENT => 0) AS Original
FROM Customers;

SELECT * FROM CHANGES(Customers, @earlier, @later);
```

AT REVISION is an inclusive logical cutoff under the pinned approval view. Omitting AS KNOWN AT SNAPSHOT uses current approvals. Logical reads respect key changes, row creation and deletion. Ordinary gold reads use the stored output without folding history.

HISTORY emits original and accepted sparse inputs including retractions. Its columns include SYSTEM_GTRI, the business key at that revision, SYSTEM_REVISION, SYSTEM_AMENDMENT, SYSTEM_ORDINAL, SYSTEM_OPERATION, the named value, SYSTEM_PRESENT, SYSTEM_NULL, SYSTEM_SNAPSHOT, SYSTEM_COMMIT, SYSTEM_ACTOR, SYSTEM_EXECUTION and SYSTEM_PARENT. SYSTEM_CORRECTION aliases SYSTEM_AMENDMENT. Rejected and pending work is excluded.

VALUE_AT resolves by the driving GTRI. CONTRIBUTION_AT reads the exact sparse input, accepts CORRECTION in place of AMENDMENT, and accepts an optional final ORDINAL => n. Ambiguous scalar inputs and unapproved W selectors fail. Missing values, retractions and absent historical rows project SQL NULL. Use HISTORY to inspect presence separately. CHANGES compares the two explicit snapshot populations by GTRI, emitting INSERT, UPDATE or DELETE with SYSTEM_OLD_KEY, the new key and final values. Deleted rows have NULL final values.

System views support AT SNAPSHOT. SYSTEM_SNAPSHOTS and SYSTEM_COMMITS list publications. SYSTEM_REVISIONS and SYSTEM_AMENDMENTS expose approved originals and corrections. SYSTEM_LIFECYCLE lists row events. SYSTEM_COLUMNS lists stored column IDs and resolver versions. SYSTEM_BATCHES and SYSTEM_LINEAGE show published executions and declared inputs. Use the embedded attempt API for private staging and rejection diagnostics.

## Batch replacement

The host first calls DefineScope with explicit grants for the intended table, columns and records. See [ETL semantics](ETL_SEMANTICS.md). Use the same SqlExecutor from BEGIN through COMMIT.

```sql
BEGIN BATCH 'Sales' FOR BUSINESS_DATE 'Monday' MODE REPLACE IDEMPOTENCY KEY @request;
CONTRIBUTE INTO Customers(CustomerId, Balance) VALUES(1, 20.00) SOURCE KEY 'sale-1';
COMMIT BATCH;
VALIDATE ATTEMPT @attempt;
PROMOTE ATTEMPT @attempt TO GOLD;
```

SOURCE KEY is mandatory inside a batch. It supplies the stable source identity for one contribution per source and column. Use separate source keys for independent inputs. REPLACE retracts omitted inputs owned by that scope, including all of them if committed empty. A failed buffered statement requires ROLLBACK BATCH. ROLLBACK BATCH discards only an uncommitted buffer.

COMMIT BATCH stages a durable attempt on PersistentDatabase and returns its GUID in SYSTEM_EXECUTION. It does not promote. Supply that GUID as @attempt in later statements, including after reopen. PROMOTE validates if necessary. REJECT ATTEMPT @attempt REASON 'reason' records a rejection. IDEMPOTENCY KEY is optional and accepts Guid or a GUID string. Keep the key to retry identical content. Use a fresh key for changed output. A committed retry returns REPLAYED with the original receipt. The C# API also supports explicitly keyed ordinals and dependency metadata.

## Versioned catalogs

AT SNAPSHOT binds names and resolver versions in the requested snapshot. AT REVISION and VALUE_AT replay inputs under that snapshot's definition. HISTORY and CONTRIBUTION_AT project input types, so AVG exposes integer inputs and decimal gold. SYSTEM_COLUMNS exposes the exact resolver ID and version. Use the [embedded API](RESOLVER_CONTRACT.md) for custom registration. SQL CREATE TABLE declarations select built-ins at 1.0.

## Coverage boundary

The engine targets embedded Zeraxis SQL. There is no ANSI or vendor conformance claim. Remaining gaps include composite primary keys, cascading actions, standalone CREATE RELATIONSHIP, CHECK constraints, recursive CTEs, persistent views, table or column drops, MERGE, RETURNING, triggers, procedures, user-created indexes, date and binary storage types, transactional DDL and network access. Parameters bind values only. Keep untrusted code outside the embedded host.

## Foreign keys and materialized calculations

```sql
CREATE TABLE Customers(Id BIGINT PRIMARY KEY, Name TEXT, Lifetime BIGINT);
CREATE TABLE Orders(Id BIGINT PRIMARY KEY,
  Customer BIGINT NOT NULL CONSTRAINT Buyer REFERENCES Customers(Id),
  Amount BIGINT, Qty BIGINT, Total BIGINT DERIVED FROM (Amount * Qty) MATERIALIZED);
ALTER TABLE Customers ALTER COLUMN Lifetime DERIVED FROM SUM(Orders.Total) VIA Buyer;
INSERT INTO Customers VALUES(1,'Ada');
INSERT INTO Orders VALUES(10,1,250,1),(11,1,150,1);
SELECT Lifetime FROM Customers WHERE Id=1;
SELECT RELATED_VALUE(Customer,'Name','Buyer') AS BuyerName, Total FROM Orders;
```

The first query returns 400. INSERT without a column list omits calculated fields. Direct assignments fail. Declare a calculation inline or attach it to an unused output with ALTER COLUMN. Use two local columns with +, - or *, LOOKUP(Target.Field), or SUM, COUNT, MIN or MAX over Source.Field. Specify VIA when several paths exist. An optional VERSION integer follows VIA. MATERIALIZED is implicit. Changing a definition preserves prior snapshots.

Use inline REFERENCES or a table constraint such as `CONSTRAINT Project FOREIGN KEY(Tenant,Code) REFERENCES Projects(Tenant,Code)` targeting `UNIQUE(Tenant,Code)`. An unnamed reference gets FK_table_column with further columns separated by underscores. After REFERENCES and its target, add RELATION RESOLVE SNAPSHOT, GOLD, PINNED or BUSINESS_TIME(AtDay,Starts,Ends). ON UPDATE RESTRICT and ON DELETE RESTRICT are the defaults and only actions. RELATED_VALUE accepts a source field, target field name and optional constraint name. See [policies and examples](RELATIONSHIPS.md).

Inspect SYSTEM_RELATIONSHIPS, SYSTEM_LINKS, SYSTEM_DERIVATIONS, SYSTEM_DERIVED_VALUES and SYSTEM_DEPENDENCIES for definitions, edges, versions, provenance and stale flags.
