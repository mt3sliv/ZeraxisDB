using Zeraxis.Core;
using Zeraxis.Engine;
using Zeraxis.Sql;

namespace Zeraxis.Integration.Tests;

public class EngineVerticalSliceTests
{
    private static Table Customers(InMemoryEngine db, string table = "Customers") =>
        db.CreateTable(table, ("Name", ValueKind.Text, Resolution.Latest),
            ("Balance", ValueKind.Int64, Resolution.Sum), ("Absolute", ValueKind.Int64, Resolution.Latest));

    [Fact]
    public void RealSparseCorrectionPinsBothKnowledgeAndLogicalCutoff()
    {
        using var db = new InMemoryEngine();
        Customers(db);
        var id = db.Insert("Customers", "A", ("Name", "Initial"), ("Balance", 100L), ("Absolute", 100L));
        var z1 = db.Append(Input.Add(id, "Balance", 20), Input.Assign(id, "Absolute", 120L));
        db.Append(Input.Add(id, "Balance", 30), Input.Assign(id, "Absolute", 150L));
        db.Append(Input.Add(id, "Balance", 25), Input.Assign(id, "Absolute", 175L));
        Assert.Equal(new RevisionId(1), z1);
        var s1 = db.GetSnapshot(db.CreateSnapshot());
        var changes = new[] { Input.Add(id, "Balance", 25), Input.Assign(id, "Absolute", 125L) };
        var w1 = db.StageAmendment(z1, Amendment.Original, changes);
        changes[0] = Input.Add(id, "Balance", 999);
        Assert.Same(s1, db.Current);
        Assert.Equal(175L, db.GetGoldBalance(id));
        Assert.Throws<InvalidOperationException>(() => db.Approve(w1 with { Actor = "forged" }, "reviewer"));
        var s2 = db.GetSnapshot(db.Approve(w1, "reviewer"));
        Assert.Equal(180L, db.GetGoldBalance(id));
        Assert.Equal(175L, db.GetGoldBalance(id, s1.Id));
        Assert.Equal(120L, s1.ReadAt(id, "Balance", z1).Value);
        Assert.Equal(125L, s2.ReadAt(id, "Balance", z1).Value);
        Assert.Equal(125L, s2.ReadAt(id, "Absolute", z1).Value);
        Assert.Equal(175L, s2.Read(id, "Absolute").Value);
        Assert.Equal(20L, db.Inspect(z1, Amendment.Original).Inputs[0].Value);
        Assert.Equal(25L, db.Inspect(z1, new(1)).Inputs[0].Value);
        Assert.Equal("reviewer", s2.Accepted(z1).Actor);
        Assert.Equal(s2.Id, s2.Accepted(z1).Published);
        Assert.Equal(new object[] { 100L, 25L, 30L, 25L },
            s2.EffectiveHistory(id, "Balance").Select(c => c.Payload));

        var w2 = db.StageAmendment(z1, w1.Amendment, Input.Assign(id, "Absolute", 999L));
        db.Reject(w2, "reviewer");
        Assert.Same(s2, db.Current);
        Assert.Equal(Decision.Rejected, db.Inspect(z1, new(2)).Status);
        Assert.Throws<InvalidOperationException>(() => db.Approve(w2, "reviewer"));
        Assert.Throws<InvalidOperationException>(() => db.StageAmendment(z1, w2.Amendment, Input.Add(id, "Balance", 40)));
        var w3 = db.StageAmendment(z1, new(1), Input.Add(id, "Balance", 40));
        db.Approve(w3, "reviewer");
        Assert.Equal(new Amendment(3), w3.Amendment);
        Assert.Equal(new Amendment(1), w3.Parent);
        Assert.Equal(195L, db.GetGoldBalance(id));
        Assert.Equal(125L, db.Current.ReadAt(id, "Absolute", z1).Value);
        Assert.Equal(180L, db.GetGoldBalance(id, s2.Id));
    }

    [Fact]
    public void CatalogKeysAndTombstonesAreSnapshotScoped()
    {
        using var db = new InMemoryEngine();
        var empty = db.Current;
        var customers = Customers(db);
        var a = db.Insert("Customers", "K", ("Name", "Ada"));
        var first = db.Current;
        var vendors = Customers(db, "Vendors");
        var b = db.Insert("Vendors", "K");
        Assert.Empty(empty.Tables);
        Assert.False(first.Tables.ContainsKey("Vendors"));
        Assert.NotEqual(customers.Columns["Name"].Id, vendors.Columns["Name"].Id);
        Assert.Equal("1.0", first.Tables["Customers"].Columns["Name"].Version);
        Assert.NotEqual(a, b);
        Assert.Equal("Customers", db.Current.TableOf(a));
        Assert.Equal("Vendors", db.Current.TableOf(b));
        Assert.Throws<ArgumentException>(() => db.Insert("Customers", "K"));
        db.ChangeKey(a, "New");
        Assert.Equal(a, first.Find("Customers", "K"));
        Assert.Equal(a, db.Current.Find("Customers", "New"));
        Assert.Null(db.Current.Find("Customers", "K"));
        db.Delete(a);
        Assert.Null(db.Current.Find("Customers", "New"));
        Assert.Equal(CellStatus.MissingRow, db.Current.Read(a, "Name").Status);
        Assert.Equal("Ada", db.Current.ReadAt(a, "Name", new(0)).Value);
        Assert.Equal("Ada", first.Read(a, "Name").Value);
        Assert.Throws<InvalidOperationException>(() => db.Append(Input.Assign(a, "Name", "ghost")));
        var replacement = db.Insert("Customers", "New");
        Assert.True(replacement.Value > b.Value);
        var fix = db.StageAmendment(new(0), new(0), Input.Assign(a, "Name", "Corrected"));
        db.Approve(fix, "reviewer");
        Assert.Equal("Corrected", db.Current.ReadAt(a, "Name", new(0)).Value);
        Assert.Equal(CellStatus.MissingRow, db.Current.Read(a, "Name").Status);
        Assert.Equal(CellStatus.Absent, db.Current.Read(replacement, "Name").Status);
        Assert.Equal("K", db.Current.KeyAt(a, new(0)));
        Assert.Equal("New", db.Current.KeyAt(a, new(2)));
        Assert.Null(db.Current.KeyAt(a, new(3)));
        Assert.Equal(CellStatus.MissingRow, db.Current.ReadAt(replacement, "Name", new(0)).Status);
        Assert.Equal(b, db.Current.Find("Vendors", "K"));
        Assert.Throws<ArgumentException>(() => db.GetOrCreateRecord(Gtri.Invalid));
        Assert.Throws<ArgumentException>(() => db.GetOrCreateRecord(new(500)));
    }

    [Fact]
    public void NullZeroAbsenceRetractionAndOrdinalRemainDistinct()
    {
        using var db = new InMemoryEngine();
        Customers(db);
        var id = db.Insert("Customers", "A", ("Name", "old"));
        Assert.Equal(CellStatus.Absent, db.Current.Read(id, "Balance").Status);
        var z = db.Append(Input.Add(id, "Balance", null), Input.Assign(id, "Name", null));
        Assert.Equal(CellStatus.Null, db.Current.Read(id, "Balance").Status);
        Assert.Equal(CellStatus.Null, db.Current.Read(id, "Name").Status);
        db.Approve(db.StageAmendment(z, new(0), Input.Retract(id, "Balance"), Input.Retract(id, "Name")), "a");
        Assert.Equal(CellStatus.Absent, db.Current.Read(id, "Balance").Status);
        Assert.Equal("old", db.GetGoldName(id));
        var z2 = db.Append(Input.Add(id, "Balance", 0), Input.Add(id, "Balance", 7, 1),
            Input.Assign(id, "Name", "second", 1), Input.Assign(id, "Name", "first"));
        Assert.Equal("second", db.GetGoldName(id));
        db.Approve(db.StageAmendment(z2, new(0), Input.Retract(id, "Balance", 1),
            Input.Retract(id, "Name", 1)), "a");
        Assert.Equal(new GoldValue(CellStatus.Value, 0L), db.Current.Read(id, "Balance"));
        Assert.Equal("first", db.GetGoldName(id));
    }

    [Fact]
    public void FailedWritesAndStaleApprovalsPublishNothing()
    {
        using var db = new InMemoryEngine();
        Customers(db);
        var a = db.Insert("Customers", "A", ("Balance", 10L));
        var b = db.Insert("Customers", "B", ("Balance", long.MaxValue));
        var pin = db.Current;
        Assert.Throws<OverflowException>(() => db.Append(Input.Add(a, "Balance", 1), Input.Add(b, "Balance", 1)));
        Assert.Throws<ArgumentException>(() => db.Append(Input.Assign(a, "Balance", 123L)));
        Assert.Throws<ArgumentException>(() => db.Append(Input.Assign(a, "Name", new object())));
        Assert.Throws<ArgumentException>(() => db.Append(Input.Add(a, "Balance", 1), Input.Add(a, "Balance", 2)));
        Assert.Throws<InvalidOperationException>(() => db.StageAmendment(new(0), new(0), Input.Add(b, "Balance", 1)));
        Assert.Same(pin, db.Current);
        var z = db.Append(Input.Add(a, "Balance", 1), Input.Add(b, "Balance", 0));
        var before = db.Current;
        var bad = db.StageAmendment(z, new(0), Input.Add(a, "Balance", 5), Input.Add(b, "Balance", 1));
        Assert.Throws<OverflowException>(() => db.Approve(bad, "test"));
        Assert.Same(before, db.Current);
        Assert.Equal(11L, db.GetGoldBalance(a));
        db.Reject(bad, "test");
        var left = db.StageAmendment(z, new(0), Input.Add(a, "Balance", 2));
        var right = db.StageAmendment(z, new(0), Input.Add(a, "Balance", 3));
        db.Approve(left, "test");
        Assert.Throws<InvalidOperationException>(() => db.Approve(right, "test"));
        Assert.Equal(12L, db.GetGoldBalance(a));
    }

    [Fact]
    public void EmbeddedAttemptRejectsPartialWrites()
    {
        using var db = new InMemoryEngine();
        var id = db.AllocateGtri();
        var record = db.GetOrCreateRecord(id, "Ada");
        var attempt = db.StageBatch(new("Example", "A"));
        attempt.StagedContributions[id] = [new(new(1), new(0), 0, true, false, 10L),
            new(new(1), new(0), 1, true, false, "invalid")];
        Assert.False(db.PromoteAttempt(attempt.Id).Success);
        Assert.Null(record.GetBalance());
        attempt.StagedContributions[id].RemoveAt(1);
        var committed = db.PromoteAttempt(attempt.Id);
        Assert.True(committed.Success);
        Assert.Equal(committed, db.PromoteAttempt(attempt.Id));
        Assert.Equal(10L, record.GetBalance());
    }

    [Fact]
    public void InvalidCatalogAndKeyChangesAreAtomicAndPinsSurviveDisposal()
    {
        using var db = new InMemoryEngine();
        Assert.Throws<ArgumentException>(() => db.CreateTable("Bad", ("Text", ValueKind.Text, Resolution.Sum)));
        Assert.Empty(db.Current.Tables);
        Customers(db);
        var a = db.Insert("Customers", "A", ("Balance", 4L));
        db.Insert("Customers", "B");
        var pin = db.Current;
        Assert.Throws<ArgumentException>(() => db.ChangeKey(a, "B"));
        Assert.Same(pin, db.Current);
        Assert.Equal(a, pin.Find("Customers", "A"));
        Assert.Throws<ArgumentOutOfRangeException>(() => db.GetSnapshot(new(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => pin.ReadAt(a, "Balance", new(2)));
        db.Dispose();
        Assert.Throws<ObjectDisposedException>(() => db.AllocateGtri());
        Assert.Equal(4L, pin.Read(a, "Balance").Value);
    }

    [Fact]
    public void MissingDatabaseAndUnknownTableCannotReportSuccess()
    {
        string missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Assert.Throws<FileNotFoundException>(() => InMemoryEngine.LoadFromDirectory(missing));
        Assert.False(Directory.Exists(missing));
        using var engine = new InMemoryEngine();
        Assert.Throws<SqlException>(() => new SqlExecutor(engine).Execute("SELECT * FROM Missing"));
    }
}

