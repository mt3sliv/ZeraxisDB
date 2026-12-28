using System.Data;
using Zeraxis.Core;
using Zeraxis.Engine;
using Zeraxis.Sql;

namespace Zeraxis.Integration.Tests;

public sealed class SqlPersistenceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("zeraxis-write-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private const string Schema = """
        CREATE TABLE Customers (
            CustomerId BIGINT PRIMARY KEY,
            Name VARCHAR(40) NOT NULL RESOLVE LATEST,
            Balance DECIMAL(8,2) RESOLVE SUM MATERIALIZED,
            Absolute BIGINT
        );
        """;

    [Fact]
    public void SchemaTypedWritesAndConstraintsSurviveMultipleReopens()
    {
        Gtri id;
        GoldSnapshotId original;
        string name = "Ada'); DELETE FROM Customers; --";
        using (var db = new PersistentDatabase(_root))
        {
            var sql = new SqlExecutor(db, "origin");
            sql.Execute(Schema);
            var result = sql.Execute("INSERT INTO Customers (CustomerId,Name,Balance,Absolute) VALUES(@id,@n,@v,100)",
                new Dictionary<string, object?> { ["id"] = 1, ["n"] = name, ["v"] = 123.45m });
            id = new((ulong)result.Rows[0]["SYSTEM_GTRI"]);
            original = db.Current.Id;
            Assert.Equal(12345L, db.GetGoldBalance(id));
            Assert.Equal(name, db.GetGoldName(id));
            sql.Execute("CONTRIBUTE INTO Customers (CustomerId, Balance) VALUES (1, -23.45)");
            sql.Execute("UPDATE Customers SET Absolute=Absolute+5, Name='new', CustomerId=10 WHERE CustomerId=1");
            db.CreateTable("Native", ("Value", ValueKind.Text));
            sql.Execute("CREATE TABLE More (Code TEXT PRIMARY KEY, Reading BIGINT)");
        }
        using (var disk = new PersistentDatabase(_root))
        {
            var sql = new SqlExecutor(disk);
            var data = sql.Execute("SELECT SYSTEM_GTRI,* FROM customers WHERE CustomerId=10");
            Assert.Equal(new object[] { id.Value, 10L, "new", 100m, 105L }, data.Rows[0].ItemArray);
            Assert.Equal(typeof(decimal), data.Columns["Balance"]!.DataType);
            Assert.Equal(10000L, disk.GetGoldBalance(id));
            Assert.Equal(id, disk.Current.Find("Customers", "10"));
            var old = sql.Execute("SELECT * FROM Customers AT SNAPSHOT @s",
                new Dictionary<string, object?> { ["s"] = original });
            Assert.Equal(new object[] { 1L, name, 123.45m, 100L }, old.Rows[0].ItemArray);
            Assert.Equal("origin", sql.Execute("SELECT SYSTEM_ACTOR FROM HISTORY(Customers,'Balance') WHERE SYSTEM_REVISION=0").Rows[0][0]);
            Assert.Equal(123.45m, sql.Execute("SELECT Balance FROM HISTORY(Customers,'Balance') WHERE SYSTEM_REVISION=0").Rows[0][0]);
            Assert.Throws<SqlException>(() => sql.Execute("SELECT * FROM More AT SNAPSHOT 1"));
            var pin = disk.Current;
            Assert.Throws<SqlException>(() => sql.Execute("INSERT INTO Customers (CustomerId) VALUES (2)"));
            Assert.Throws<SqlException>(() => sql.Execute("INSERT INTO Customers (CustomerId,Name) VALUES(10,'duplicate')"));
            Assert.Throws<SqlException>(() => sql.Execute("UPDATE Customers SET Balance=1 WHERE CustomerId=10"));
            Assert.Throws<SqlException>(() => sql.Execute("UPDATE Customers SET Name=NULL"));
            Assert.Throws<SqlException>(() => sql.Execute("UPDATE Customers SET Name=1 WHERE FALSE"));
            Assert.Throws<SqlException>(() => sql.Execute("CONTRIBUTE INTO Customers (CustomerId,Balance) VALUES(10,0.001)"));
            Assert.Throws<SqlException>(() => sql.Execute("CONTRIBUTE INTO Customers (CustomerId,Balance) VALUES(10,999999.99)"));
            Assert.Throws<ArgumentException>(() => disk.ChangeKey(id, "01"));
            Assert.Throws<ArgumentException>(() => disk.Append(Input.Assign(id, "Name", new string('x', 41))));
            Assert.Throws<ArgumentException>(() => disk.Append(Input.Assign(id, "Name", null)));
            Assert.Same(pin, disk.Current);
            sql.Execute("DELETE FROM Customers WHERE CustomerId=10");
            sql.Execute("INSERT INTO Customers(CustomerId,Name) VALUES(10,'replacement')");
        }
        using var reopened = new PersistentDatabase(_root);
        var read = new SqlExecutor(reopened);
        var current = read.Execute("SELECT SYSTEM_GTRI,Name,Balance FROM Customers");
        Assert.NotEqual(id.Value, current.Rows[0][0]);
        Assert.Equal("replacement", current.Rows[0][1]);
        Assert.Equal(DBNull.Value, current.Rows[0][2]);
        Assert.Equal(1L, read.Execute("SELECT COUNT(*) FROM SYSTEM_LIFECYCLE WHERE SYSTEM_OPERATION='DELETE'").Rows[0][0]);
    }

    [Fact]
    public void MultiRowStatementIsAtomicAndRetainsIdentity()
    {
        using var db = new PersistentDatabase(_root);
        var sql = new SqlExecutor(db);
        sql.Execute("CREATE TABLE Flags (K VARCHAR(4) PRIMARY KEY, N BIGINT NOT NULL)");
        sql.Execute("INSERT INTO Flags (K,N) VALUES('a',1)");
        sql.Execute("INSERT INTO Flags (K,N) VALUES('b',9223372036854775807)");
        var before = db.Current;
        Assert.Throws<SqlException>(() => sql.Execute("UPDATE Flags SET N=N+1"));
        Assert.Throws<SqlException>(() => sql.Execute("UPDATE Flags SET K='x'"));
        Assert.Same(before, db.Current);
        Assert.Equal(2L, sql.Execute("UPDATE Flags SET N=N-1").Rows[0]["ROWS_AFFECTED"]);
        Assert.Same(before, db.Current.Parent);
        Assert.Equal(0L, sql.Execute("SELECT N FROM Flags WHERE K='a'").Rows[0][0]);
        Assert.Equal(2L, sql.Execute("DELETE FROM Flags").Rows[0]["ROWS_AFFECTED"]);
        Assert.Empty(sql.Execute("SELECT * FROM Flags").Rows.Cast<DataRow>());
    }

    [Fact]
    public void DurableSqlBatchCommitDoesNotPublishAndRerunAmendsTheOriginal()
    {
        var batch = new Batch("Daily", "Monday");
        var p = new Dictionary<string, object?> { ["request"] = batch.IdempotencyKey };
        const string begin = "BEGIN BATCH 'Daily' FOR BUSINESS_DATE 'Monday' MODE REPLACE IDEMPOTENCY KEY @request";
        const string add = "CONTRIBUTE INTO Customers(CustomerId,Balance) VALUES(1,@amount) SOURCE KEY 'sale-1'";
        Guid attempt;
        Gtri id;
        using (var db = new PersistentDatabase(_root))
        {
            var sql = new SqlExecutor(db, "loader");
            sql.Execute(Schema);
            sql.Execute("INSERT INTO Customers(CustomerId,Name,Balance) VALUES(1,'Ada',100)");
            id = db.Current.Find("Customers", "1")!.Value;
            db.DefineScope(batch.Scope, new BatchTarget("Customers", "Balance", id));
            sql.Execute(begin, p);
            p["amount"] = 20;
            sql.Execute(add, p);
            attempt = (Guid)sql.Execute("COMMIT BATCH").Rows[0]["SYSTEM_EXECUTION"];
            Assert.Equal(100m, sql.Execute("SELECT Balance FROM Customers").Rows[0][0]);
        }
        GoldSnapshotId pin;
        using (var db = new PersistentDatabase(_root))
        {
            var sql = new SqlExecutor(db, "reviewer");
            p["attempt"] = attempt;
            sql.Execute("VALIDATE ATTEMPT @attempt", p);
            Assert.Equal(10000L, db.GetGoldBalance(id));
            sql.Execute("PROMOTE ATTEMPT @attempt TO GOLD", p);
            sql.Execute("CONTRIBUTE INTO Customers(CustomerId,Balance) VALUES(1,30)");
            sql.Execute("CONTRIBUTE INTO Customers(CustomerId,Balance) VALUES(1,25)");
            pin = db.Current.Id;
            Assert.Equal(175m, sql.Execute("SELECT Balance FROM Customers").Rows[0][0]);
            sql.Execute(begin, p);
            sql.Execute(add, p);
            Assert.Equal("REPLAYED", sql.Execute("COMMIT BATCH").Rows[0]["STATUS"]);
            Assert.Equal(pin, db.Current.Id);
            p["request"] = Guid.NewGuid();
            p["amount"] = 25;
            sql.Execute(begin, p);
            sql.Execute(add, p);
            p["attempt"] = sql.Execute("COMMIT BATCH").Rows[0]["SYSTEM_EXECUTION"];
            Assert.Equal(175m, sql.Execute("SELECT Balance FROM Customers").Rows[0][0]);
            sql.Execute("PROMOTE ATTEMPT @attempt TO GOLD", p);
        }
        using var last = new PersistentDatabase(_root);
        var query = new SqlExecutor(last);
        Assert.Equal(180m, query.Execute("SELECT Balance FROM Customers").Rows[0][0]);
        Assert.Equal(17500L, last.GetGoldBalance(id, pin));
        Assert.Equal(2L, query.Execute("SELECT COUNT(*) FROM SYSTEM_BATCHES").Rows[0][0]);
        var corrections = query.Execute("SELECT Balance,SYSTEM_ACTOR FROM HISTORY(Customers,'Balance') WHERE SYSTEM_AMENDMENT=1");
        Assert.Equal(new object[] { 25m, "reviewer" }, corrections.Rows[0].ItemArray);
        Assert.Equal(attempt, last.Current.Batches[batch.Scope].Supersedes);
    }

    [Fact]
    public void FailedBatchCannotCommitAPartialReplacement()
    {
        using var db = new PersistentDatabase(_root);
        var sql = new SqlExecutor(db);
        sql.Execute(Schema);
        db.DefineScope(new("Daily", "A"), new BatchTarget("Customers", "Name"));
        const string begin = "BEGIN BATCH 'Daily' FOR BUSINESS_DATE 'A' MODE REPLACE";
        const string command = "CONTRIBUTE INTO Customers(CustomerId,Name) VALUES(1,'Ada') SOURCE KEY 'a'";
        sql.Execute(begin);
        sql.Execute(command);
        Assert.Throws<SqlException>(() => sql.Execute("CONTRIBUTE INTO Customers(CustomerId,Balance) VALUES(1,10) SOURCE KEY 'a'"));
        Assert.Throws<SqlException>(() => sql.Execute("COMMIT BATCH"));
        sql.Execute("ROLLBACK BATCH");
        sql.Execute(begin);
        sql.Execute(command);
        var id = sql.Execute("COMMIT BATCH").Rows[0]["SYSTEM_EXECUTION"];
        sql.Execute("REJECT ATTEMPT @id REASON 'test'", new Dictionary<string, object?> { ["id"] = id });
        Assert.Equal(AttemptStatus.Rejected, db.GetAttempt((Guid)id).Status);
        Assert.Equal(0L, sql.Execute("SELECT COUNT(*) FROM Customers").Rows[0][0]);
    }

    [Theory]
    [InlineData("CREATE TABLE A (Name TEXT)")]
    [InlineData("CREATE TABLE A (Id BIGINT PRIMARY KEY, V TEXT RESOLVE SUM)")]
    [InlineData("CREATE TABLE A (Id BIGINT PRIMARY KEY, V BIGINT RESOLVE UNKNOWN_RESOLVER)")]
    [InlineData("CREATE TABLE A (Id BIGINT PRIMARY KEY, V DECIMAL(19,2))")]
    [InlineData("CREATE TABLE A (Id BIGINT PRIMARY KEY, V DECIMAL(4,5))")]
    [InlineData("CREATE TABLE A (Id BIGINT PRIMARY KEY, ID TEXT)")]
    [InlineData("CREATE TABLE A (Id BIGINT PRIMARY KEY, V VARCHAR(0))")]
    [InlineData("BEGIN TRANSACTION INVALID")]
    public void RejectedStatementsDoNotWrite(string sql)
    {
        using var db = new PersistentDatabase(_root);
        var sequence = db.DurableSequence;
        Assert.Throws<SqlException>(() => new SqlExecutor(db).Execute(sql));
        Assert.Equal(sequence, db.DurableSequence);
    }
    [Theory]
    [InlineData("pages.flush", false)]
    [InlineData("decision.flush", true)]
    public void SchemaAndRulesRecoverTogether(string point, bool committed)
    {
        using (var db = new PersistentDatabase(_root))
        {
            db.CreateTable("Existing", ("X", ValueKind.Int64));
            db.Files.Boundary = name =>
            {
                if (name == point) throw new IOException("Injected catalog failure");
            };
            Assert.Throws<IOException>(() => new SqlExecutor(db).Execute(Schema));
        }
        using var reopened = new PersistentDatabase(_root);
        var sql = new SqlExecutor(reopened);
        Assert.True(reopened.Current.Tables.ContainsKey("Existing"));
        Assert.Equal(committed, reopened.Current.Tables.ContainsKey("Customers"));
        if (!committed) sql.Execute(Schema);
        Assert.Throws<SqlException>(() => sql.Execute("INSERT INTO Customers(CustomerId) VALUES(1)"));
        sql.Execute("INSERT INTO Customers(CustomerId,Name,Balance) VALUES(1,'A',1.25)");
        Assert.Equal(125L, reopened.GetGoldBalance(reopened.Current.Find("Customers", "1")!.Value));
    }

    [Theory]
    [InlineData(73)]
    [InlineData(436)]
    public void ReopenedAggregatesAndHistoryMatchIndependentReference(int seed)
    {
        var random = new Random(seed);
        var expected = new List<(long Id, string? Category, long? Amount)>();
        using (var db = new PersistentDatabase(_root))
        {
            var sql = new SqlExecutor(db);
            sql.Execute("CREATE TABLE Sales (Id BIGINT PRIMARY KEY, Category TEXT, Amount BIGINT RESOLVE SUM)");
            for (long id = 1; id <= 32; id++)
            {
                string? category = random.Next(4) == 0 ? null : "group-" + random.Next(3);
                long? amount = random.Next(5) == 0 ? null : random.Next(-20, 40);
                sql.Execute("INSERT INTO Sales(Id,Category,Amount) VALUES(@id,@category,@value)",
                    new Dictionary<string, object?> { ["id"] = id, ["category"] = category, ["value"] = amount });
                expected.Add((id, category, amount));
            }
        }
        using var store = new PersistentDatabase(_root);
        var read = new SqlExecutor(store);
        for (int cutoff = 0; cutoff < expected.Count; cutoff++)
        {
            var values = new Dictionary<string, object?> { ["z"] = cutoff, ["min"] = -8 };
            var rows = read.Execute("""
                SELECT Category, COUNT(Amount), SUM(Amount), MIN(Amount), MAX(Amount)
                FROM Sales AT REVISION @z WHERE Amount >= @min OR Amount IS NULL
                GROUP BY Category ORDER BY Category
                """, values);
            var groups = expected.Take(cutoff + 1).Where(x => x.Amount == null || x.Amount >= -8)
                .GroupBy(x => x.Category).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
            Assert.Equal(groups.Count, rows.Rows.Count);
            for (int j = 0; j < groups.Count; j++)
            {
                var g = groups[j];
                var numbers = g.Where(x => x.Amount.HasValue).Select(x => x.Amount!.Value).ToArray();
                Assert.Equal(new object[] { (object?)g.Key ?? DBNull.Value, numbers.LongLength,
                    numbers.Length == 0 ? DBNull.Value : numbers.Sum(),
                    numbers.Length == 0 ? DBNull.Value : numbers.Min(),
                    numbers.Length == 0 ? DBNull.Value : numbers.Max() }, rows.Rows[j].ItemArray);
            }
        }
    }
}
