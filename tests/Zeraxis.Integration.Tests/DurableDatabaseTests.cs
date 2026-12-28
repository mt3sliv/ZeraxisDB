using Zeraxis.Core;
using Zeraxis.Engine;
using Zeraxis.Storage;

namespace Zeraxis.Integration.Tests;

public sealed class DurableDatabaseTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("zeraxis-db-").FullName;
    public void Dispose() => Directory.Delete(_root, true);
    private string Folder(string name = "main") => Path.Combine(_root, name);
    private static void Create(InMemoryEngine db, string table = "Accounts") =>
        db.CreateTable(table, ("Balance", ValueKind.Int64, Resolution.Sum), ("Name", ValueKind.Text, Resolution.Latest));

    [Fact]
    public void ReopenRestoresMaterializedColumnsSelectorsAuditAndPinsWithoutFolding()
    {
        var large = string.Concat(Enumerable.Repeat("尾🦊", 400));
        Guid database;
        GoldSnapshot pin;
        Gtri id;
        using (var db = new PersistentDatabase(Folder(), new(512, 3)))
        {
            database = db.DatabaseId;
            Create(db);
            id = db.Insert("Accounts", "one", ("Balance", 100L), ("Name", large));
            db.Append(Input.Add(id, "Balance", 20));
            db.Append(Input.Add(id, "Balance", 30));
            db.Append(Input.Add(id, "Balance", 25));
            pin = db.Current;
            db.StageAmendment(new(1), new(0), Input.Add(id, "Balance", 25));
            Assert.Throws<IOException>(() => new PersistentDatabase(Folder()));
        }
        using (var db = InMemoryEngine.LoadFromDirectory(Folder()))
        {
            Assert.Equal(database, db.DatabaseId);
            Assert.Equal(new StorageOptions(512, 3), db.Layout);
            Assert.Equal(175L, db.GetGoldBalance(id));
            Assert.Equal(large, db.GetGoldName(id));
            Assert.Equal(0, db.Current.Diagnostics.FoldCount);
            db.Approve(db.Inspect(new(1), new(1)), "reviewer");
            var rejected = db.StageAmendment(new(1), new(1), Input.Add(id, "Balance", 999));
            db.Reject(rejected, "reviewer");
        }
        using (var db = new PersistentDatabase(Folder()))
        {
            Assert.Equal(180L, db.GetGoldBalance(id));
            Assert.Equal(175L, db.GetGoldBalance(id, pin.Id));
            Assert.Equal(0, db.Current.Diagnostics.FoldCount);
            Assert.Equal(125L, db.Current.ReadAt(id, "Balance", new(1)).Value);
            Assert.Equal(120L, db.GetSnapshot(pin.Id).ReadAt(id, "Balance", new(1)).Value);
            Assert.Equal(20L, db.Inspect(new(1), new(0)).Inputs[0].Value);
            Assert.Equal(Decision.Rejected, db.Inspect(new(1), new(2)).Status);
            var next = db.StageAmendment(new(1), new(1), Input.Retract(id, "Balance"));
            Assert.Equal(new Amendment(3), next.Amendment);
            db.Approve(next, "reviewer");
            db.Append(Input.Assign(id, "Name", null));
        }
        using var last = new PersistentDatabase(Folder());
        Assert.Equal(155L, last.GetGoldBalance(id));
        Assert.Equal(CellStatus.Null, last.Current.Read(id, "Name").Status);
        Assert.Equal(175L, pin.Read(id, "Balance").Value);
        Assert.Equal("reviewer", last.Current.Accepted(new(1)).Actor);
    }

    [Fact]
    public void CopyOnWriteAndRelocationKeepOldBytesAndGtriStable()
    {
        var pack = Path.Combine(Folder(), "pages.zpk");
        long? oldName, oldBalance, newBalance;
        Gtri a, b;
        GoldSnapshotId before;
        using (var db = new PersistentDatabase(Folder(), new(1024, 2)))
        {
            Create(db);
            a = db.Insert("Accounts", "a", ("Name", "unchanged"), ("Balance", 1L));
            db.Insert("Accounts", "middle");
            b = db.Insert("Accounts", "b", ("Balance", 12L));
            oldName = db.GoldPageOffset(a, "Name");
            oldBalance = db.GoldPageOffset(a, "Balance");
            before = db.Current.Id;
        }
        var prefix = File.ReadAllBytes(pack);
        using (var db = new PersistentDatabase(Folder()))
        {
            var unaffected = db.GoldPageOffset(b, "Balance");
            db.Append(Input.Add(a, "Balance", 4));
            Assert.NotNull(oldName);
            Assert.NotNull(unaffected);
            Assert.Equal(oldName, db.GoldPageOffset(a, "Name"));
            Assert.Equal(unaffected, db.GoldPageOffset(b, "Balance"));
            Assert.NotEqual(oldBalance, db.GoldPageOffset(a, "Balance"));
            var pin = db.Current;
            var previous = db.GoldPageOffset(a, "Balance");
            db.RelocateGoldPages();
            newBalance = db.GoldPageOffset(a, "Balance");
            Assert.NotEqual(previous, newBalance);
            Assert.NotEqual(oldName, db.GoldPageOffset(a, "Name"));
            Assert.Equal(5L, pin.Read(a, "Balance").Value);
            db.ChangeKey(a, "renamed");
            db.Delete(b);
        }
        Assert.True(File.ReadAllBytes(pack).AsSpan(0, prefix.Length).SequenceEqual(prefix));
        using var reopened = new PersistentDatabase(Folder());
        Assert.Equal(newBalance, reopened.GoldPageOffset(a, "Balance"));
        Assert.Equal(a, reopened.Current.Find("Accounts", "renamed"));
        Assert.Equal(a, reopened.GetSnapshot(before).Find("Accounts", "a"));
        Assert.Equal(1L, reopened.GetGoldBalance(a, before));
        Assert.Equal(5L, reopened.GetGoldBalance(a));
        Assert.Equal(12L, reopened.GetGoldBalance(b, before));
        Assert.Equal(CellStatus.MissingRow, reopened.Current.Read(b, "Balance").Status);
        Assert.True(reopened.Insert("Accounts", "b").Value > b.Value);
    }

    [Fact]
    public void ReservationsAndFailedWritesLeaveGapsAfterRestart()
    {
        Gtri reserved;
        using (var db = new PersistentDatabase(Folder()))
        {
            Create(db);
            reserved = db.AllocateGtri();
            db.Insert("Accounts", "key");
            Assert.Throws<ArgumentException>(() => db.Insert("Accounts", "key"));
        }
        using (var db = new PersistentDatabase(Folder()))
        {
            db.GetOrCreateRecord(reserved, "held");
            Assert.True(db.AllocateGtri().Value > reserved.Value + 2);
        }
        using var last = new PersistentDatabase(Folder());
        Assert.Equal("held", last.GetGoldName(reserved));
    }

    [Fact]
    public void BatchStagingValidationRejectionAndRetrySurviveSeparateRestarts()
    {
        var batch = new Batch("Sales", "day") { Watermark = "w1" };
        BatchInput Item(long amount) => new("Accounts", "stable", "Balance", amount, NewKey: "A");
        Guid execution;
        using (var db = new PersistentDatabase(Folder()))
        {
            Create(db);
            db.DefineScope(batch.Scope, new BatchTarget("Accounts", "Balance"));
            execution = db.StageBatch(batch, [Item(10)], "loader").Id;
        }
        using (var db = new PersistentDatabase(Folder()))
        {
            Assert.Equal(AttemptStatus.Staged, db.GetAttempt(execution).Status);
            Assert.Equal(AttemptStatus.Validated, db.ValidateAttempt(execution).Status);
            Assert.Null(db.Current.Find("Accounts", "A"));
        }
        PromotionResult result;
        Gtri id;
        using (var db = new PersistentDatabase(Folder()))
        {
            Assert.Equal(AttemptStatus.Validated, db.GetAttempt(execution).Status);
            result = db.PromoteAttempt(execution, "qa");
            Assert.True(result.Success);
            id = db.Current.Find("Accounts", "A")!.Value;
            db.Append(Input.Add(id, "Balance", 9));
        }
        using (var db = new PersistentDatabase(Folder()))
        {
            Assert.Equal(result, db.PromoteAttempt(db.StageBatch(batch, [Item(10)]).Id));
            Assert.False(db.PromoteAttempt(db.StageBatch(batch, [Item(12)]).Id).Success);
            Assert.Equal(19L, db.GetGoldBalance(id));
            var bad = db.StageBatch(new("Sales", "day"), [Item(88)]);
            db.ValidateAttempt(bad.Id);
            db.RejectAttempt(bad.Id, "qa", "wrong file");
        }
        using (var db = new PersistentDatabase(Folder()))
        {
            Assert.Equal("wrong file", db.Attempts(batch.Scope)[^1].Diagnostic);
            var corrected = db.StageBatch(new("Sales", "day"), [Item(15)]);
            Assert.True(db.PromoteAttempt(corrected.Id).Success);
            var w = Assert.Single(db.GetAttempt(corrected.Id).Changes);
            Assert.Equal(new Amendment(2), w.Amendment);
            Assert.Equal(Amendment.Original, w.Parent);
            Assert.Equal(Decision.Rejected, db.Inspect(w.Id, new(1)).Status);
            db.SaveToDirectory(Folder("backup"));
            Assert.Throws<IOException>(() => db.SaveToDirectory(Folder("backup")));
        }
        foreach (var folder in new[] { Folder(), Folder("backup") })
        {
            using var db = new PersistentDatabase(folder);
            Assert.Equal(id, db.Current.Find("Accounts", "A"));
            Assert.Equal(24L, db.GetGoldBalance(id));
            Assert.Equal(10L, db.GetGoldBalance(id, result.NewSnapshotId));
            Assert.Equal(execution, db.Current.Batches[batch.Scope].Supersedes);
            Assert.Equal(result, db.PromoteAttempt(db.StageBatch(batch, [Item(10)]).Id));
            Assert.True(db.PromoteAttempt(db.StageBatch(new("Sales", "day"), []).Id).Success);
            Assert.Equal(9L, db.GetGoldBalance(id));
        }
    }

    [Fact]
    public void ReopenedHistoryMatchesInMemoryOracleAtEveryRetainedSnapshot()
    {
        using var oracle = new InMemoryEngine();
        Create(oracle);
        var id = oracle.Insert("Accounts", "x", ("Balance", 100L));
        using (var seed = new PersistentDatabase(Folder()))
        {
            Create(seed);
            Assert.Equal(id, seed.Insert("Accounts", "x", ("Balance", 100L)));
        }
        var random = new Random(54321);
        for (int round = 0; round < 5; round++)
        {
            using var disk = new PersistentDatabase(Folder());
            for (int step = 0; step < 10; step++)
            {
                long value = random.Next(-10, 11);
                if (random.Next(2) == 0)
                {
                    oracle.Append(Input.Add(id, "Balance", value));
                    disk.Append(Input.Add(id, "Balance", value));
                }
                else
                {
                    var z = new RevisionId(random.NextInt64(oracle.Current.NextZ));
                    var parent = oracle.Current.Accepted(z).Amendment;
                    var input = step % 3 == 0 ? Input.Retract(id, "Balance") : Input.Add(id, "Balance", value);
                    foreach (var db in new InMemoryEngine[] { oracle, disk })
                        db.Approve(db.StageAmendment(z, parent, input), "oracle");
                }
            }
        }
        using var reopened = new PersistentDatabase(Folder());
        Assert.Equal(oracle.Current.Id, reopened.Current.Id);
        for (long i = 0; i <= reopened.Current.Id.Value; i++)
        {
            var a = oracle.GetSnapshot(new(i));
            var b = reopened.GetSnapshot(new(i));
            Assert.Equal(a.Read(id, "Balance"), b.Read(id, "Balance"));
            for (long z = 0; z < a.NextZ; z++)
                Assert.Equal(a.ReadAt(id, "Balance", new(z)), b.ReadAt(id, "Balance", new(z)));
        }
    }
    [Fact]
    public void LineageInvalidationAndStaleApprovalRemainEnforcedOnDisk()
    {
        var raw = new Batch("Raw", "A");
        var id = new Gtri(1);
        BatchInput Item(long value) => new("Accounts", "src", "Balance", value, id);
        Guid reportId, staleId;
        using (var db = new PersistentDatabase(Folder()))
        {
            Create(db);
            Assert.Equal(id, db.Insert("Accounts", "K"));
            var target = new BatchTarget("Accounts", "Balance", id);
            db.DefineScope(raw.Scope, target);
            db.DefineScope(new("Report", "A"), target);
            var first = db.StageBatch(raw, [Item(10)]);
            Assert.True(db.PromoteAttempt(first.Id).Success);
            var report = new Batch("Report", "A") { Dependencies = [first.Id], InputSnapshots = [db.Current.Id] };
            reportId = db.StageBatch(report, [Item(30)]).Id;
            Assert.True(db.PromoteAttempt(reportId).Success);
            staleId = db.ValidateAttempt(db.StageBatch(new("Raw", "A"), [Item(99)]).Id).Id;
            db.Append(Input.Add(id, "Balance", 1));
        }
        using (var db = new PersistentDatabase(Folder()))
        {
            Assert.False(db.PromoteAttempt(staleId).Success);
            Assert.True(db.PromoteAttempt(db.StageBatch(new("Raw", "A"), [Item(20)]).Id).Success);
        }
        using var final = new PersistentDatabase(Folder());
        Assert.Equal(51L, final.GetGoldBalance(id));
        Assert.True(final.Current.Batches[new("Report", "A")].Stale);
        Assert.Equal(AttemptStatus.Failed, final.GetAttempt(staleId).Status);
        var invalid = new Batch("Raw", "A") { Dependencies = [reportId] };
        Assert.False(final.PromoteAttempt(final.StageBatch(invalid, [Item(44)]).Id).Success);
    }

    [Fact]
    public void IncompleteExportsAndUnknownDirectoriesCannotBeMistakenForEmptyDatabases()
    {
        using var db = new InMemoryEngine();
        Create(db);
        db.SaveToDirectory(Folder());
        string log = Path.Combine(Folder(), "database.zrx");
        using (var file = File.OpenWrite(log)) file.SetLength(file.Length - 1);
        Assert.Throws<InvalidDataException>(() => new PersistentDatabase(Folder()));
        Assert.Throws<InvalidDataException>(() => PersistentDatabase.OpenLastValid(Folder()));
        Directory.CreateDirectory(Folder("unknown"));
        var existing = Path.Combine(Folder("unknown"), "gold.pack");
        File.WriteAllText(existing, "existing data");
        Assert.Throws<InvalidDataException>(() => new PersistentDatabase(Folder("unknown")));
        Assert.Equal("existing data", File.ReadAllText(existing));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PersistentDatabase(Folder("bad"), new(511, 8)));
    }

    [Fact]
    public void OverlappingReaderSurvivesDurablePromotionAndWriterDisposal()
    {
        GoldSnapshot pin;
        using (var db = new PersistentDatabase(Folder()))
        {
            Create(db);
            var id = db.Insert("Accounts", "A", ("Balance", 100L));
            pin = db.Current;
            db.Append(Input.Add(id, "Balance", 10));
        }
        using var reopened = new PersistentDatabase(Folder());
        var saved = reopened.Current.Find("Accounts", "A")!.Value;
        Assert.Equal(100L, pin.Read(saved, "Balance").Value);
        Assert.Equal(110L, reopened.Current.Read(saved, "Balance").Value);
    }
}
