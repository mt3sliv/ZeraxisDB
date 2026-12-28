using System.Data;
using Zeraxis.Core;
using Zeraxis.Engine;
using Zeraxis.Sql;

namespace Zeraxis.Integration.Tests;

public sealed class SqlQueryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("zeraxis-query-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void ReopenedSqlMatchesPinnedAndCurrentApiAndActualApprovedHistory()
    {
        Gtri id;
        GoldSnapshotId before;
        using (var db = new PersistentDatabase(_root))
        {
            db.CreateTable("Accounts", ("Name", ValueKind.Text, Resolution.Latest),
                ("Balance", ValueKind.Int64, Resolution.Sum));
            id = db.Insert("Accounts", "A", ("Balance", 100L), ("Name", "O'Brien"));
            var z = db.Append(Input.Add(id, "Balance", 20));
            db.Append(Input.Add(id, "Balance", 30));
            db.Append(Input.Add(id, "Balance", 25));
            before = db.Current.Id;
            db.Approve(db.StageAmendment(z, new(0), Input.Add(id, "Balance", 25)), "reviewer");
            db.Reject(db.StageAmendment(z, new(1), Input.Add(id, "Balance", 999)), "reviewer");
            db.ChangeKey(id, "new");
        }
        using var disk = InMemoryEngine.LoadFromDirectory(_root);
        var sql = new SqlExecutor(disk);
        var p = new Dictionary<string, object?> { ["@pin"] = before, ["row"] = id, ["z"] = 1 };
        var result = sql.Execute("""
            SELECT a.SYSTEM_GTRI, a.SYSTEM_KEY, b.SYSTEM_KEY AS OldKey,
                   a.Balance, b.Balance AS Previous, a.Balance - b.Balance AS Difference
            FROM Accounts AT SNAPSHOT GOLD AS a
            JOIN Accounts AT SNAPSHOT @pin AS b ON a.SYSTEM_GTRI = b.SYSTEM_GTRI
            WHERE a.SYSTEM_GTRI = @row AND a.Name = 'O''Brien'; -- pinned comparison
            """, p);
        Assert.Single(result.Rows.Cast<DataRow>());
        Assert.Equal(new object[] { id.Value, "new", "A", 180L, 175L, 5L }, result.Rows[0].ItemArray);
        Assert.Equal(disk.GetGoldBalance(id), result.Rows[0]["Balance"]);
        Assert.Equal(disk.GetGoldBalance(id, before), result.Rows[0]["Previous"]);
        Assert.Equal(0, disk.Current.Diagnostics.FoldCount);
        Assert.Equal(120L, sql.Execute("SELECT Balance FROM Accounts AT REVISION @z AS KNOWN AT SNAPSHOT @pin", p).Rows[0][0]);
        Assert.Equal(125L, sql.Execute("SELECT Balance FROM Accounts AT REVISION 1").Rows[0][0]);
        var actual = sql.Execute("""
            SELECT VALUE_AT(Balance, REVISION => @z) AS Resolved,
                   CONTRIBUTION_AT(Balance, REVISION => 1, AMENDMENT => 0) AS Original,
                   CONTRIBUTION_AT(Balance, REVISION => 1, CORRECTION => 1) AS Correction
            FROM Accounts
            """, p);
        Assert.Equal(new object[] { 125L, 20L, 25L }, actual.Rows[0].ItemArray);
        var history = sql.Execute("""
            SELECT SYSTEM_AMENDMENT, Balance, SYSTEM_ACTOR
            FROM HISTORY(Accounts, 'Balance') WHERE SYSTEM_REVISION = 1 ORDER BY SYSTEM_AMENDMENT
            """);
        Assert.Equal(2, history.Rows.Count);
        Assert.Equal(new object[] { 0L, 20L, "embedded" }, history.Rows[0].ItemArray);
        Assert.Equal(new object[] { 1L, 25L, "reviewer" }, history.Rows[1].ItemArray);
        Assert.Equal(4L, sql.Execute("SELECT COUNT(*) FROM HISTORY(Accounts,'Balance') AT SNAPSHOT @pin", p).Rows[0][0]);
        Assert.Equal(1L, sql.Execute("SELECT COUNT(*) FROM SYSTEM_AMENDMENTS").Rows[0][0]);
        Assert.Throws<SqlException>(() => sql.Execute("SELECT CONTRIBUTION_AT(Balance, REVISION=>1, AMENDMENT=>2) FROM Accounts"));
        Assert.Throws<SqlException>(() => sql.Execute("SELECT CONTRIBUTION_AT(Balance, REVISION=>1, AMENDMENT=>1) FROM Accounts AT SNAPSHOT @pin", p));
    }

    [Fact]
    public void GroupJoinNullSemanticsOrderingAndParametersMatchReference()
    {
        using var db = new PersistentDatabase(_root);
        db.CreateTable("People", ("Name", ValueKind.Text));
        db.CreateTable("Sales", ("Owner", ValueKind.Text), ("Amount", ValueKind.Int64));
        foreach (string name in new[] { "Ada", "Bea", "Cam" }) db.Insert("People", name, ("Name", name));
        db.Insert("Sales", "x", ("Owner", "Ada"), ("Amount", 4L));
        db.Insert("Sales", "y", ("Owner", "Ada"), ("Amount", 6L));
        db.Insert("Sales", "z", ("Owner", "Bea"), ("Amount", null));
        var sql = new SqlExecutor(db);
        var data = sql.Execute("""
            SELECT p.Name, COUNT(*) AS N, COUNT(s.Amount) AS Paid, SUM(s.Amount) AS Total,
                   MIN(s.Amount) AS Low, MAX(s.Amount) AS High, AVG(s.Amount) AS Mean
            FROM People p LEFT JOIN Sales s ON s.Owner=p.Name
            GROUP BY p.Name HAVING COUNT(*) >= @n ORDER BY Total DESC, p.Name LIMIT 2 OFFSET 0
            """, new Dictionary<string, object?> { ["n"] = 1 });
        Assert.Equal(2, data.Rows.Count);
        Assert.Equal(new object[] { "Ada", 2L, 2L, 10L, 4L, 6L, 5m }, data.Rows[0].ItemArray);
        Assert.Equal(new object[] { "Bea", 1L, 0L, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value }, data.Rows[1].ItemArray);
        Assert.Equal("Cam", sql.Execute("SELECT Name FROM People ORDER BY Name LIMIT 1 OFFSET 2").Rows[0][0]);
        Assert.Equal(0, sql.Execute("SELECT * FROM Sales WHERE Amount = NULL OR NOT (Amount <> NULL)").Rows.Count);
        var empty = sql.Execute("SELECT SUM(Amount), COUNT(*), AVG(Amount) FROM Sales WHERE 1=0");
        Assert.Equal(new object[] { DBNull.Value, 0L, DBNull.Value }, empty.Rows[0].ItemArray);
        Assert.Equal(2, sql.Execute("SELECT DISTINCT Owner FROM Sales").Rows.Count);
        Assert.Equal(1, sql.Execute("SELECT * FROM Sales WHERE Amount IS NULL OR (FALSE AND Amount > 0)").Rows.Count);
        Assert.Equal(0, sql.Execute("SELECT * FROM People WHERE Name = @name",
            new Dictionary<string, object?> { ["name"] = "' OR 1=1 --" }).Rows.Count);
        Assert.Throws<SqlException>(() => sql.Execute("SELECT SYSTEM_GTRI FROM Sales s JOIN People p ON s.Owner=p.Name"));
    }

    [Fact]
    public void HistoryIsSparseAndNetChangesDistinguishReusedKeys()
    {
        using var db = new PersistentDatabase(_root);
        db.CreateTable("T", ("S", ValueKind.Int64, Resolution.Sum));
        var old = db.Insert("T", "K");
        var z = db.Append(Input.Add(old, "S", 1), Input.Add(old, "S", 2, 1));
        var before = db.Current.Id;
        var sql = new SqlExecutor(db);
        Assert.Throws<SqlException>(() => sql.Execute("SELECT CONTRIBUTION_AT(S, REVISION=>1, AMENDMENT=>0) FROM T"));
        Assert.Equal(2L, sql.Execute("SELECT CONTRIBUTION_AT(S, REVISION=>1, AMENDMENT=>0, ORDINAL=>1) FROM T").Rows[0][0]);
        db.Approve(db.StageAmendment(z, new(0), Input.Retract(old, "S", 1)), "test");
        db.Delete(old);
        var fresh = db.Insert("T", "K", ("S", 9L));
        var changes = sql.Execute("SELECT SYSTEM_GTRI,SYSTEM_OPERATION,S FROM CHANGES(T,@old,@new) ORDER BY SYSTEM_GTRI",
            new Dictionary<string, object?> { ["old"] = before, ["new"] = db.Current.Id });
        Assert.Equal(new object[] { old.Value, "DELETE", DBNull.Value }, changes.Rows[0].ItemArray);
        Assert.Equal(new object[] { fresh.Value, "INSERT", 9L }, changes.Rows[1].ItemArray);
        Assert.Equal(1L, sql.Execute("SELECT S FROM T AT REVISION 1").Rows[0][0]);
        Assert.Equal(DBNull.Value, sql.Execute("SELECT VALUE_AT(S,REVISION=>1) FROM T").Rows[0][0]);
        var retracted = sql.Execute("SELECT SYSTEM_NULL,SYSTEM_PRESENT FROM HISTORY(T,'S') WHERE SYSTEM_OPERATION='RETRACT'");
        Assert.Equal(new object[] { false, false }, retracted.Rows[0].ItemArray);
    }

    [Theory]
    [InlineData("SELECT missing FROM T WHERE FALSE")]
    [InlineData("SELECT * FROM T WHERE N = '2'")]
    [InlineData("SELECT * FROM T WHERE @missing IS NULL")]
    [InlineData("SELECT * FROM T WHERE N = 1.2.3")]
    [InlineData("SELECT * FROM T; DELETE FROM T")]
    [InlineData("SELECT * FROM T WHERE 'unclosed")]
    [InlineData("SELECT N, COUNT(*) FROM T")]
    [InlineData("SELECT SUM(MAX(N)) FROM T")]
    [InlineData("SELECT * FROM T AT SNAPSHOT 99")]
    [InlineData("SELECT * FROM T AT REVISION -1")]
    [InlineData("SELECT * FROM T LIMIT -1")]
    [InlineData("SELECT * FROM T OFFSET 2147483648")]
    [InlineData("SELECT N + 1 FROM T")]
    [InlineData("SELECT N / 0 FROM T")]
    [InlineData("SELECT * FROM T /*")]
    [InlineData("DROP TABLE T")]
    public void InvalidQueriesCannotMutateDatabase(string text)
    {
        using var db = new InMemoryEngine();
        db.CreateTable("T", ("N", ValueKind.Int64));
        db.Insert("T", "a", ("N", long.MaxValue));
        var pin = db.Current;
        var error = Assert.Throws<SqlException>(() => new SqlExecutor(db).Execute(text));
        Assert.True(error.Line > 0 && error.Column > 0);
        Assert.Same(pin, db.Current);
    }
}
