using System.Buffers.Binary;
using System.Diagnostics;
using Zeraxis.Core;
using Zeraxis.Engine;
using Zeraxis.Storage;
using Zeraxis.Sql;

namespace Zeraxis.Integration.Tests;

// Runs in a dedicated dotnet child, never in the runner. The parent kills the
// child while it is blocked at the chosen boundary, without unwinding Dispose.
internal static class CrashWriter
{
    public static int Main(string[] args)
    {
        if (args.Length != 3 || args[0] != "--crash-fixture" || !Guid.TryParse(args[1], out var attempt))
            return 2;
        bool relation = args[2].StartsWith("fk.", StringComparison.Ordinal);
        bool transaction = args[2].StartsWith("tx.", StringComparison.Ordinal);
        bool migration = args[2].StartsWith("schema.", StringComparison.Ordinal);
        using var db = InMemoryEngine.LoadFromDirectory("fixture", migration ? VersionedReplayTests.Registry() : null);
        bool sql = args[2].StartsWith("sql.", StringComparison.Ordinal);
        string target = transaction || relation ? args[2][3..] : migration ? args[2][7..] : sql ? args[2][4..] : args[2];
        void Stop(string point)
        {
            if (point != target) return;
            Console.WriteLine(args[2]);
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        }
        db.Files.Boundary = Stop;
        if (args[2].StartsWith("reserve.", StringComparison.Ordinal)) db.AllocateGtri();
        else if (relation)
        {
            var session = new SqlExecutor(db);
            session.Execute("UPDATE Orders SET Customer=2, Amount=275 WHERE Id=10");
        }
        else if (transaction)
        {
            var session = new SqlExecutor(db);
            session.Execute("BEGIN");
            session.Execute("CONTRIBUTE INTO A (SYSTEM_KEY,Balance) VALUES('key',20)");
            session.Execute("CONTRIBUTE INTO B (SYSTEM_KEY,Balance) VALUES('key',30)");
            Stop("pending");
            session.Execute("COMMIT");
        }
        else if (migration) db.AlterColumn("T", "Old", new("New", ValueKind.Int64, "ordered", "2.0"));
        else if (sql)
            new SqlExecutor(db, "writer").Execute("PROMOTE ATTEMPT @attempt TO GOLD",
                new Dictionary<string, object?> { ["attempt"] = attempt });
        else if (!db.PromoteAttempt(attempt, "writer").Success) return 3;
        Stop("returned");
        return 4;
    }
}

public sealed class CrashRecoveryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("zeraxis-crash-").FullName;
    private string Fixture => Path.Combine(_root, "fixture");
    private string Log => Path.Combine(Fixture, "database.zrx");
    private string Pack => Path.Combine(Fixture, "pages.zpk");
    private readonly Batch _batch = new("Payments", "Day");
    private readonly Gtri _a = new(1), _b = new(2);
    private Guid _attempt;
    private GoldSnapshotId _base;
    public void Dispose() => Directory.Delete(_root, true);

    private BatchInput[] Payload() =>
    [
        new("A", "src", "Balance", 20L, _a),
        new("B", "src", "Balance", 30L, _b),
        new("A", "src", "Name", new string('x', 1300), _a)
    ];

    private void Seed()
    {
        using var db = new PersistentDatabase(Fixture, new(512, 16));
        foreach (string name in new[] { "A", "B" })
        {
            db.CreateTable(name, ("Balance", ValueKind.Int64, Resolution.Sum), ("Name", ValueKind.Text, Resolution.Latest));
            db.Insert(name, "key", ("Balance", 100L));
        }
        db.DefineScope(_batch.Scope, new BatchTarget("A", "Balance", _a),
            new BatchTarget("B", "Balance", _b), new BatchTarget("A", "Name", _a));
        _base = db.Current.Id;
        _attempt = db.StageBatch(_batch, Payload()).Id;
        Assert.Equal(AttemptStatus.Validated, db.ValidateAttempt(_attempt).Status);
    }

    private void VerifyAndRetry(bool? expected)
    {
        using (var db = new PersistentDatabase(Fixture))
        {
            bool published = db.Current.Id != _base;
            if (expected.HasValue) Assert.Equal(expected.Value, published);
            Assert.Equal(_base.Value + (published ? 1 : 0), db.Current.Id.Value);
            Assert.Equal(published ? 120L : 100L, db.GetGoldBalance(_a));
            Assert.Equal(published ? 130L : 100L, db.GetGoldBalance(_b));
            Assert.Equal(published ? 1300 : 0, db.GetGoldName(_a)?.Length ?? 0);
            Assert.Equal(published, db.Current.Batches.ContainsKey(_batch.Scope));
            Assert.Equal(published ? AttemptStatus.Promoted : AttemptStatus.Validated, db.GetAttempt(_attempt).Status);
            Assert.True(db.PromoteAttempt(_attempt).Success);
            Assert.Equal(_attempt, db.PromoteAttempt(db.StageBatch(_batch, Payload()).Id).ExecutionId);
            Assert.Equal(_base.Value + 1, db.Current.Id.Value);
            db.Append(Input.Add(_a, "Balance", 1));
        }
        using var final = new PersistentDatabase(Fixture);
        Assert.Equal(121L, final.GetGoldBalance(_a));
        Assert.Equal(130L, final.GetGoldBalance(_b));
        Assert.Equal(100L, final.GetGoldBalance(_a, _base));
    }

    [Theory]
    [InlineData("sql.page.write")]
    [InlineData("sql.pages.flush")]
    [InlineData("sql.decision.write")]
    [InlineData("sql.decision.flush")]
    [InlineData("sql.returned")]
    [InlineData("page.write")]
    [InlineData("manifest.write")]
    [InlineData("pages.flush")]
    [InlineData("roots.verified")]
    [InlineData("decision.write")]
    [InlineData("decision.flush")]
    [InlineData("returned")]
    [InlineData("reserve.write")]
    [InlineData("reserve.flush")]
    public async Task AbruptProcessTermination(string stop)
    {
        Seed();
        await KillWriter(stop);
        VerifyInterruptedBatch(stop);
    }

    [Theory]
    [InlineData("page.write", false)]
    [InlineData("manifest.write", false)]
    [InlineData("pages.flush", false)]
    [InlineData("roots.verified", false)]
    [InlineData("decision.write", null)]
    [InlineData("decision.flush", true)]
    [InlineData("returned", true)]
    public async Task SchemaAndRecomputedCellsRecoverTogether(string boundary, bool? committed)
    {
        using (var db = new PersistentDatabase(Fixture, registry: VersionedReplayTests.Registry()))
        {
            db.CreateResolvedTable("T", new ColumnDefinition("Old", ValueKind.Int64, "ordered", "1.1"));
            db.Insert("T", "a", ("Old", 2L));
            db.Insert("T", "b", ("Old", 4L));
            db.Append(Input.Add(_a, "Old", 3), Input.Add(_b, "Old", 5));
            _base = db.Current.Id;
        }
        await KillWriter("schema." + boundary);
        using var reopened = new PersistentDatabase(Fixture, registry: VersionedReplayTests.Registry());
        var view = reopened.Current;
        var column = view.Tables["T"].Columns.Values.Single();
        bool changed = view.Id != _base;
        if (committed.HasValue) Assert.Equal(committed.Value, changed);
        Assert.Equal(changed ? "New" : "Old", column.Name);
        Assert.Equal(changed ? "2.0" : "1.1", column.Version);
        Assert.Equal(changed ? 17L : 9L, view.Read(_a, column.Name).Value);
        Assert.Equal(changed ? 33L : 17L, view.Read(_b, column.Name).Value);
        Assert.Equal(9L, reopened.GetSnapshot(_base).Read(_a, "Old").Value);
        Assert.Equal(view.Replay(_b, column.Name, new(2)), view.Read(_b, column.Name));
    }

    [Theory]
    [InlineData("pending", false)]
    [InlineData("page.write", false)]
    [InlineData("manifest.write", false)]
    [InlineData("pages.flush", false)]
    [InlineData("roots.verified", false)]
    [InlineData("decision.write", null)]
    [InlineData("decision.flush", true)]
    [InlineData("returned", true)]
    public async Task DirectSqlTransactionRecoversTogether(string boundary, bool? committed)
    {
        Seed();
        await KillWriter("tx." + boundary);
        using var db = new PersistentDatabase(Fixture);
        var changed = db.Current.Id != _base;
        if (committed.HasValue) Assert.Equal(committed.Value, changed);
        Assert.Equal(_base.Value + (changed ? 1 : 0), db.Current.Id.Value);
        Assert.Equal(changed ? 120L : 100L, db.GetGoldBalance(_a));
        Assert.Equal(changed ? 130L : 100L, db.GetGoldBalance(_b));
        Assert.Equal(100L, db.GetGoldBalance(_a, _base));
    }

    [Theory]
    [InlineData("page.write", false)]
    [InlineData("manifest.write", false)]
    [InlineData("pages.flush", false)]
    [InlineData("roots.verified", false)]
    [InlineData("decision.write", null)]
    [InlineData("decision.flush", true)]
    [InlineData("returned", true)]
    public async Task RelationMoveAndBothTotalsRecoverTogether(string boundary, bool? committed)
    {
        using (var db = new PersistentDatabase(Fixture, new(512,16)))
        {
            new SqlExecutor(db).ExecuteScript(RelationTests.Orders);
            _base = db.Current.Id;
        }
        await KillWriter("fk." + boundary);
        using var recovered = new PersistentDatabase(Fixture);
        var view = recovered.Current;
        bool changed = view.Id != _base;
        if (committed.HasValue) Assert.Equal(committed.Value, changed);
        Assert.Equal(changed ? _b : _a, view.Related(new(4), "Buyer")!.Record);
        Assert.Equal(changed ? 1 : 2, view.Referencing(_a,"Buyer").Length);
        Assert.Equal(changed ? 1 : 0, view.Referencing(_b,"Buyer").Length);
        Assert.Equal(changed ? 150L : 400L, view.Read(_a,"Lifetime").Value);
        Assert.Equal(changed ? 275L : null, (long?)view.Read(_b,"Lifetime").Value);
        Assert.Equal(view.Recompute(_a,"Lifetime"), view.Read(_a,"Lifetime"));
        Assert.Equal(400L, recovered.GetSnapshot(_base).Read(_a,"Lifetime").Value);
        Assert.Equal(changed ? 275L : 250L, new SqlExecutor(recovered)
            .Execute("SELECT Total FROM Orders WHERE Id=10").Rows[0][0]);
    }

    private async Task KillWriter(string stop)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _root,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { typeof(CrashWriter).Assembly.Location, "--crash-fixture", _attempt.ToString(), stop }
        };
        using var child = Process.Start(info)!;
        try
        {
            var line = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(line == stop, line ?? await child.StandardError.ReadToEndAsync());
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync();
            child.Dispose();
        }
        // Windows can signal the process before the last kernel file handles drain.
        // Wait only for sharing violations, never retry a recovery or parse failure.
        var release = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var log = File.Open(Log, FileMode.Open, FileAccess.Read, FileShare.None);
                using var pack = File.Open(Pack, FileMode.Open, FileAccess.Read, FileShare.None);
                break;
            }
            catch (IOException e) when ((e.HResult & 0xffff) == 32 && release.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(25);
            }
        }
    }

    private void VerifyInterruptedBatch(string stop)
    {
        if (stop.StartsWith("reserve.", StringComparison.Ordinal))
        {
            using var db = new PersistentDatabase(Fixture);
            Assert.True(db.AllocateGtri().Value > (stop == "reserve.flush" ? 3UL : 2UL));
        }
        if (stop.StartsWith("sql.", StringComparison.Ordinal))
        {
            using var reopened = InMemoryEngine.LoadFromDirectory(Fixture);
            var row = new SqlExecutor(reopened).Execute(
                "SELECT a.Balance AS A, b.Balance AS B FROM A a JOIN B b ON a.SYSTEM_KEY=b.SYSTEM_KEY").Rows[0];
            Assert.True(((long)row[0], (long)row[1]) is (100, 100) or (120, 130));
            stop = stop[4..];
        }
        VerifyAndRetry(stop switch { "decision.write" => null, "returned" or "decision.flush" => true, _ => false });
    }

    [Fact]
    public void EveryFragmentAndFlushCanFailWithoutPartialPublication()
    {
        Seed();
        byte[] log = File.ReadAllBytes(Log), pack = File.ReadAllBytes(Pack);
        var points = new List<string>();
        using (var db = new PersistentDatabase(Fixture))
        {
            db.Files.Boundary = points.Add;
            Assert.True(db.PromoteAttempt(_attempt).Success);
        }
        Assert.True(points.Count(x => x == "page.write") > 8);
        Assert.Equal("decision.flush", points[^1]);
        for (int index = 0; index < points.Count; index++)
        {
            File.WriteAllBytes(Log, log);
            File.WriteAllBytes(Pack, pack);
            using (var db = new PersistentDatabase(Fixture))
            {
                var pin = db.Current;
                int ordinal = 0;
                db.Files.Boundary = point =>
                {
                    Assert.Equal(points[ordinal], point);
                    if (ordinal++ == index) throw new IOException("Simulated storage failure.");
                };
                var error = Assert.Throws<IOException>(() => db.PromoteAttempt(_attempt));
                Assert.IsType<IOException>(error.InnerException);
                Assert.Throws<IOException>(() => db.Current);
                Assert.Throws<IOException>(() => db.GetAttempt(_attempt));
                Assert.Equal(100L, pin.Read(_a, "Balance").Value);
            }
            VerifyAndRetry(points[index] switch { "decision.write" => null, "decision.flush" => true, _ => false });
        }
    }

    [Fact]
    public void AllShortDecisionLengthsIgnoreCandidateAndAllowAnotherCommit()
    {
        Seed();
        long start = new FileInfo(Log).Length;
        using (var db = new PersistentDatabase(Fixture)) Assert.True(db.PromoteAttempt(_attempt).Success);
        var complete = File.ReadAllBytes(Log);
        Assert.Equal(64L, complete.Length - start);
        for (int bytes = 0; bytes < 64; bytes++)
        {
            File.WriteAllBytes(Log, complete[..((int)start + bytes)]);
            using var db = new PersistentDatabase(Fixture);
            Assert.Equal(_base, db.Current.Id);
            Assert.Equal(100L, db.GetGoldBalance(_b));
        }
        VerifyAndRetry(false);
    }

    [Theory]
    [InlineData("decision")]
    [InlineData("manifest")]
    [InlineData("page")]
    [InlineData("truncated")]
    public void CompleteDecisionWithDamagedRootsRequiresExplicitReadOnlyFallback(string damage)
    {
        Seed();
        long priorEnd = new FileInfo(Pack).Length;
        using (var db = new PersistentDatabase(Fixture)) Assert.True(db.PromoteAttempt(_attempt).Success);
        var log = File.ReadAllBytes(Log);
        var pack = File.ReadAllBytes(Pack);
        switch (damage)
        {
            case "decision": log[^1] ^= 1; break;
            case "manifest":
                long offset = BinaryPrimitives.ReadInt64LittleEndian(log.AsSpan(log.Length - 64 + 28));
                pack[offset + 32] ^= 1;
                break;
            case "page": pack[priorEnd + 32] ^= 1; break;
            case "truncated": pack = pack[..^4]; break;
        }
        File.WriteAllBytes(Log, log);
        File.WriteAllBytes(Pack, pack);
        Assert.Throws<InvalidDataException>(() => new PersistentDatabase(Fixture));
        using (var safe = PersistentDatabase.OpenLastValid(Fixture))
        {
            Assert.True(safe.IsReadOnly);
            Assert.NotNull(safe.RecoveryWarning);
            Assert.Equal(_base, safe.Current.Id);
            Assert.Equal(100L, safe.GetGoldBalance(_a));
            Assert.Equal(100L, safe.GetGoldBalance(_b));
            Assert.Throws<InvalidOperationException>(() => safe.PromoteAttempt(_attempt));
            Assert.Throws<InvalidOperationException>(() => safe.AllocateGtri());
        }
        Assert.Equal(log, File.ReadAllBytes(Log));
        Assert.Equal(pack, File.ReadAllBytes(Pack));
    }

    [Fact]
    public void WrongDatabaseVersionAndMalformedHeadersAreRejected()
    {
        Seed();
        var header = File.ReadAllBytes(Log);
        foreach (int offset in new[] { 0, 4, 8, 24, 28, 56 })
        {
            var changed = header.ToArray();
            changed[offset] ^= 1;
            File.WriteAllBytes(Log, changed);
            Assert.Throws<InvalidDataException>(() => new PersistentDatabase(Fixture));
        }
        File.WriteAllBytes(Log, header);
        string other = Path.Combine(_root, "other");
        using (new PersistentDatabase(other)) { }
        File.Copy(Path.Combine(other, "pages.zpk"), Pack, true);
        Assert.Throws<InvalidDataException>(() => new PersistentDatabase(Fixture));
    }
}
