using Zeraxis.Core;
using Zeraxis.Engine;
using Zeraxis.Sql;

namespace Zeraxis.Integration.Tests;

public sealed class EmbeddedSqlTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("zeraxis-relational-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void UniqueDefaultsAndSavepointsSurviveReopen()
    {
        using (var db = new PersistentDatabase(_root))
        {
            var sql = new SqlExecutor(db);
            sql.Execute("CREATE TABLE U (Id INT PRIMARY KEY, Code TEXT UNIQUE, V BIGINT DEFAULT 10, Cost DECIMAL(6,2) DEFAULT 1.25)");
            sql.Execute("INSERT INTO U (Id,Code) VALUES (1,'X'),(2,NULL),(3,NULL)");
            sql.Execute("BEGIN");
            sql.Execute("UPDATE U SET V=25 WHERE Id=1");
            sql.Execute("SAVEPOINT p");
            sql.Execute("INSERT INTO U(Id,Code) VALUES(4,'Y')");
            Assert.Throws<SqlException>(() => sql.Execute("UPDATE U SET Code='X' WHERE Id=4"));
            sql.Execute("ROLLBACK TO p");
            sql.Execute("RELEASE SAVEPOINT p");
            sql.Execute("COMMIT");
            Assert.Equal(3L, sql.Execute("SELECT COUNT(*) FROM U").Rows[0][0]);
        }
        Assert.True(DatabaseRequirements.Inspect(_root).ExtendedRules);
        using var reopened = new PersistentDatabase(_root);
        var query = new SqlExecutor(reopened);
        Assert.Throws<InvalidOperationException>(() => reopened.Insert("U", "4", ("Code", "X")));
        query.Execute("INSERT INTO U(Id,Code) VALUES(4,'Y')");
        Assert.Equal(55L, query.Execute("SELECT SUM(V) FROM U").Rows[0][0]);
        Assert.Equal(5m, query.Execute("SELECT SUM(Cost) FROM U").Rows[0][0]);
    }

    [Fact]
    public void ViewsAreSessionLocalAndReevaluate()
    {
        Seed();
        using var db = new PersistentDatabase(_root);
        var sql = new SqlExecutor(db);
        sql.Execute("CREATE TEMP VIEW LargeSales AS SELECT * FROM Sales WHERE V>15");
        Assert.Equal(2L, sql.Execute("SELECT COUNT(*) FROM LargeSales").Rows[0][0]);
        Assert.Throws<SqlException>(() => new SqlExecutor(db).Execute("SELECT * FROM LargeSales"));
        sql.Execute("UPDATE Sales SET V=1 WHERE Id=2");
        Assert.Equal(1L, sql.Execute("SELECT COUNT(*) FROM LargeSales").Rows[0][0]);
        sql.Execute("DROP VIEW LargeSales");
        Assert.Throws<SqlException>(() => sql.Execute("SELECT * FROM LargeSales"));
    }

    [Fact]
    public void AddingAColumnPreservesTheOldCatalogAndSparseRows()
    {
        Seed();
        GoldSnapshotId old;
        using (var db = new PersistentDatabase(_root))
        {
            var sql = new SqlExecutor(db);
            old = db.Current.Id;
            sql.Execute("CREATE TABLE IF NOT EXISTS Sales (Id INT PRIMARY KEY, V TEXT)");
            Assert.Equal(old, db.Current.Id);
            sql.Execute("ALTER TABLE Sales ADD COLUMN Increment BIGINT RESOLVE SUM");
            sql.Execute("CONTRIBUTE INTO Sales(Id,Increment) VALUES (2,15)");
        }
        using var reopened = new PersistentDatabase(_root);
        var query = new SqlExecutor(reopened);
        Assert.Equal(1L, query.Execute("SELECT COUNT(Increment) FROM Sales").Rows[0][0]);
        var p = new Dictionary<string,object?> { ["old"] = old, ["now"] = reopened.Current.Id };
        Assert.Throws<SqlException>(() => query.Execute("SELECT Increment FROM Sales AT SNAPSHOT @old", p));
        Assert.Equal(15L, query.Execute("SELECT Increment FROM CHANGES(Sales,@old,@now)", p).Rows[0][0]);
    }

    [Fact]
    public void ExpressionsAndWindowFrames()
    {
        Seed();
        using var db = new PersistentDatabase(_root);
        var sql = new SqlExecutor(db);
        var groups = sql.Execute("SELECT COALESCE(Team,'X') AS part,COUNT(*) AS n FROM Sales GROUP BY COALESCE(Team,'X') ORDER BY part");
        Assert.Equal(3, groups.Rows.Count);
        Assert.Equal(2L, groups.Rows[0][1]);
        var rolling = sql.Execute("SELECT SUM(V) OVER(ORDER BY Id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) AS total FROM Sales ORDER BY Id");
        Assert.Equal(new long[] {10,30,40,20}, rolling.Rows.Cast<System.Data.DataRow>().Select(r => (long)r[0]));
    }

    [Theory]
    [InlineData("SELECT (SELECT Id FROM Sales)")]
    [InlineData("SELECT 1 UNION SELECT 'text'")]
    [InlineData("SELECT V FROM Sales GROUP BY V+1")]
    [InlineData("SELECT * FROM Sales WHERE EXISTS (SELECT bogus FROM Teams)")]
    [InlineData("WITH x AS (SELECT 1) SELECT missing FROM x")]
    [InlineData("SELECT COUNT(DISTINCT *) FROM Sales")]
    [InlineData("SELECT V FROM Sales WHERE ROW_NUMBER() OVER (ORDER BY Id)=1")]
    [InlineData("SELECT CAST('oops' AS BIGINT)")]
    [InlineData("INSERT INTO Sales SELECT * FROM Teams")]
    [InlineData("ALTER TABLE Sales RENAME COLUMN V TO Id")]
    [InlineData("CREATE TEMP VIEW V AS SELECT missing FROM Teams")]
    [InlineData("SAVEPOINT x")]
    public void BindingAndConstraintErrorsLeaveNoPublishedChanges(string query)
    {
        Seed();
        using var db = new PersistentDatabase(_root);
        var before = db.Current;
        Assert.Throws<SqlException>(() => new SqlExecutor(db).Execute(query));
        Assert.Same(before, db.Current);
    }

    [Fact]
    public void ParameterizedScriptAndMultiKeyUpdateRemainAtomic()
    {
        Seed();
        using (var db = new PersistentDatabase(_root))
        {
            var sql = new SqlExecutor(db);
            var original = db.Current;
            Assert.Throws<SqlException>(() => sql.ExecuteScript("DELETE FROM Sales; SELECT ("));
            Assert.Same(original, db.Current);
            var results = sql.ExecuteScript("""
                BEGIN;
                UPDATE Sales SET Id=Id+1, Team=@team;
                SELECT 'semi;colon', COUNT(*) FROM Sales;
                COMMIT;
                """, new Dictionary<string,object?> { ["team"] = "a;b" });
            Assert.Equal(4, results.Count);
            Assert.Equal("semi;colon", results[2].Rows[0][0]);
            Assert.Equal(original.Find("Sales","1"), db.Current.Find("Sales","2"));
            Assert.Equal(original.Id.Value+1, db.Current.Id.Value);
        }
        using var reopened = new PersistentDatabase(_root);
        Assert.Equal(4L, new SqlExecutor(reopened).Execute("SELECT COUNT(*) FROM Sales WHERE Team='a;b' AND Id BETWEEN 2 AND 5").Rows[0][0]);
    }

    private void Seed()
    {
        using var db = new PersistentDatabase(_root);
        var sql = new SqlExecutor(db);
        sql.Execute("CREATE TABLE Sales(Id BIGINT PRIMARY KEY, Team TEXT, V BIGINT)");
        var start = db.Current.Id;
        var receipt = sql.Execute("INSERT INTO Sales VALUES(1,'A',10),(2,'A',20),(3,'B',20),(4,NULL,NULL)");
        Assert.Equal(4L, receipt.Rows[0]["ROWS_AFFECTED"]);
        Assert.Equal(start.Value + 1, db.Current.Id.Value);
        sql.Execute("CREATE TABLE Teams(Id TEXT PRIMARY KEY, Label TEXT)");
        sql.Execute("INSERT INTO Teams VALUES ('A','North'),('C','West')");
    }

    [Theory]
    [InlineData("SELECT COUNT(*) FROM Sales s WHERE EXISTS (SELECT 1 FROM Teams t WHERE t.Id=s.Team)", 2)]
    [InlineData("SELECT COUNT(*) FROM Teams t WHERE NOT EXISTS (SELECT 1 FROM Sales s WHERE s.Team=t.Id)", 1)]
    [InlineData("SELECT SUM((SELECT COUNT(*) FROM Sales s WHERE s.Team=t.Id)) FROM Teams t", 2)]
    [InlineData("SELECT COUNT(*) FROM Sales s RIGHT JOIN Teams t ON s.Team=t.Id", 3)]
    [InlineData("SELECT COUNT(*) FROM Sales s FULL OUTER JOIN Teams t ON s.Team=t.Id", 5)]
    [InlineData("SELECT COUNT(*) FROM Sales CROSS JOIN Teams", 8)]
    [InlineData("SELECT COUNT(*) FROM Sales, Teams WHERE Sales.Team=Teams.Id", 2)]
    [InlineData("SELECT COUNT(DISTINCT V) FROM Sales", 2)]
    [InlineData("SELECT SUM(DISTINCT V) FROM Sales", 30)]
    [InlineData("SELECT COUNT(*) FROM Sales WHERE Team IN (SELECT Id FROM Teams)", 2)]
    [InlineData("SELECT COUNT(*) FROM Sales WHERE V NOT IN (10,NULL)", 0)]
    [InlineData("SELECT COUNT(*) FROM Sales WHERE V BETWEEN 10 AND 20 AND Team LIKE 'A%'", 2)]
    [InlineData("SELECT COUNT(*) FROM Sales WHERE Team NOT LIKE 'A_' AND V NOT BETWEEN 15 AND 25", 1)]
    [InlineData("SELECT COUNT(*) FROM Sales WHERE V > (SELECT AVG(V) FROM Sales)", 2)]
    [InlineData("SELECT COUNT(*) FROM Sales WHERE EXISTS (SELECT 1 FROM Teams WHERE Id='C')", 4)]
    [InlineData("SELECT SUM(n) FROM (SELECT COUNT(*) n FROM Sales GROUP BY Team) q", 4)]
    [InlineData("WITH x(k) AS (SELECT V FROM Sales), y AS (SELECT k FROM x WHERE k IS NOT NULL) SELECT SUM(k) FROM y", 50)]
    [InlineData("SELECT COUNT(*) FROM (SELECT Team FROM Sales UNION SELECT Id FROM Teams) q", 4)]
    [InlineData("SELECT COUNT(*) FROM (SELECT Team FROM Sales UNION ALL SELECT Id FROM Teams) q", 6)]
    [InlineData("SELECT COUNT(*) FROM (SELECT Team FROM Sales INTERSECT SELECT Id FROM Teams) q", 1)]
    [InlineData("SELECT COUNT(*) FROM (SELECT Team FROM Sales EXCEPT SELECT Id FROM Teams) q", 2)]
    [InlineData("SELECT 3 AS n UNION SELECT 1 UNION SELECT 2 ORDER BY n OFFSET 1 ROW FETCH NEXT 1 ROW ONLY", 2)]
    [InlineData("SELECT SUM(CASE WHEN Team='A' THEN V ELSE 0 END) FROM Sales", 30)]
    public void ComposableReadsOnReopen(string statement, long expected)
    {
        Seed();
        using var db = new PersistentDatabase(_root);
        Assert.Equal(expected, new SqlExecutor(db).Execute(statement).Rows[0][0]);
    }

    [Fact]
    public void WindowPeersPartitionsAndOffsets()
    {
        Seed();
        using var db = new PersistentDatabase(_root);
        var data = new SqlExecutor(db).Execute("""
            SELECT Id, ROW_NUMBER() OVER(PARTITION BY Team ORDER BY Id) AS seq,
                   RANK() OVER(ORDER BY V DESC) AS r, DENSE_RANK() OVER(ORDER BY V DESC) AS dr,
                   SUM(V) OVER(ORDER BY V DESC) AS total, LAG(V) OVER(ORDER BY Id) AS prev,
                   LEAD(V) OVER(ORDER BY Id) AS nxt FROM Sales ORDER BY 1
            """);
        Assert.Equal(new object[] {1L,1L,3L,2L,50L,DBNull.Value,20L}, data.Rows[0].ItemArray);
        Assert.Equal(new object[] {2L,2L,1L,1L,40L,10L,20L}, data.Rows[1].ItemArray);
        Assert.Equal(new object[] {3L,1L,1L,1L,40L,20L,DBNull.Value}, data.Rows[2].ItemArray);
    }

    [Fact]
    public void ScalarFunctionsAndNullSemantics()
    {
        using var db = new PersistentDatabase(_root);
        var row = new SqlExecutor(db).Execute("""
            SELECT UPPER(TRIM(' a ')) || LOWER('B'), SUBSTRING('abc',2,2),
                   NULLIF(1,1), COALESCE(NULL, 4, 1/0), CASE 1 WHEN 1 THEN 7 ELSE 1/0 END,
                   ROUND(CAST('1.555' AS DECIMAL),2), CAST(1 AS TEXT), 3 NOT IN (2,NULL),
                   LENGTH(REPLACE('abc','a','xx')), ABS(-2), FLOOR(1.6), CEILING(1.1)
            """).Rows[0];
        Assert.Equal(new object[] {"Ab","bc",DBNull.Value,4L,7L,1.56m,"1",DBNull.Value,4L,2L,1m,2m}, row.ItemArray);
    }

    [Fact]
    public void TransactionsKeepPrivateWritesAndPublishOnlyOneRoot()
    {
        Seed();
        GoldSnapshotId pin;
        using (var db = new PersistentDatabase(_root))
        {
            var sql = new SqlExecutor(db);
            var reader = new SqlExecutor(db);
            pin = db.Current.Id;
            sql.Execute("BEGIN TRANSACTION");
            sql.Execute("DELETE FROM Sales WHERE Id=4");
            sql.Execute("UPDATE Sales SET V=V+1 WHERE Id=2");
            sql.Execute("INSERT INTO Sales SELECT Id+10, Team, V FROM Sales WHERE Id<=2");
            Assert.Equal(82L, sql.Execute("SELECT SUM(V) FROM Sales").Rows[0][0]);
            Assert.Equal(50L, sql.Execute("SELECT SUM(V) FROM Sales AT SNAPSHOT GOLD").Rows[0][0]);
            Assert.Equal(pin.Value, sql.Execute("SELECT MAX(SYSTEM_SNAPSHOT) FROM SYSTEM_SNAPSHOTS").Rows[0][0]);
            Assert.Equal(50L, reader.Execute("SELECT SUM(V) FROM Sales").Rows[0][0]);
            Assert.Equal(pin, db.Current.Id);
            sql.Execute("COMMIT");
            Assert.Equal(pin.Value+1, db.Current.Id.Value);
        }
        using var reopened = new PersistentDatabase(_root);
        var query = new SqlExecutor(reopened);
        Assert.Equal(82L, query.Execute("SELECT SUM(V) FROM Sales").Rows[0][0]);
        Assert.Equal(50L, query.Execute("SELECT SUM(V) FROM Sales AT SNAPSHOT @pin",
            new Dictionary<string,object?> { ["pin"] = pin }).Rows[0][0]);
    }

    [Fact]
    public void FailedStaleAndRolledBackWritesCannotPublish()
    {
        Seed();
        using var db = new PersistentDatabase(_root);
        var sql = new SqlExecutor(db);
        var basis = db.Current;
        Assert.Throws<SqlException>(() => sql.Execute("INSERT INTO Sales VALUES(5,'B',10),(1,'X',11)"));
        Assert.Same(basis, db.Current);
        sql.Execute("BEGIN");
        var reserved = (ulong)sql.Execute("INSERT INTO Sales VALUES(5,'B',10)").Rows[0]["SYSTEM_GTRI"];
        Assert.Throws<SqlException>(() => sql.Execute("INSERT INTO Sales VALUES(1,'X',11)"));
        Assert.Throws<SqlException>(() => sql.Execute("COMMIT"));
        sql.Execute("ROLLBACK");
        Assert.Same(basis, db.Current);
        sql.Execute("BEGIN");
        sql.Execute("DELETE FROM Sales");
        var actual = new SqlExecutor(db).Execute("INSERT INTO Sales VALUES(5,'B',10)");
        Assert.True((ulong)actual.Rows[0]["SYSTEM_GTRI"] > reserved);
        Assert.Throws<SqlException>(() => sql.Execute("COMMIT"));
        sql.Execute("ROLLBACK");
        Assert.Equal(5L, sql.Execute("SELECT COUNT(*) FROM Sales").Rows[0][0]);
    }

    [Fact]
    public void AlterAndHistoricalQueriesUseStableIdentity()
    {
        using (var db = new PersistentDatabase(_root, registry: VersionedReplayTests.Registry()))
        {
            var sql = new SqlExecutor(db);
            sql.Execute("CREATE TABLE T(Id BIGINT PRIMARY KEY,V TEXT)");
            sql.Execute("INSERT INTO T VALUES (1,'5')");
            sql.Execute("ALTER TABLE T RENAME COLUMN V TO Score");
            sql.Execute("ALTER TABLE T ALTER COLUMN Score TYPE BIGINT");
            sql.Execute("ALTER TABLE T ALTER COLUMN Score SET RESOLVE ordered VERSION '2.0'");
            sql.Execute("CONTRIBUTE INTO T VALUES (1,6)");
        }
        using var reopened = new PersistentDatabase(_root, registry: VersionedReplayTests.Registry());
        var query = new SqlExecutor(reopened);
        Assert.Equal(41L, query.Execute("SELECT Score FROM T").Rows[0][0]);
        Assert.Equal("5", query.Execute("SELECT V FROM T AT SNAPSHOT 2").Rows[0][0]);
    }
}
