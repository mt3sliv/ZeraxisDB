using Zeraxis.Core;
using Zeraxis.Engine;
using Zeraxis.Sql;
using Zeraxis.Storage;

namespace Zeraxis.Integration.Tests;

public sealed class CheckpointRecoveryTests : IDisposable
{
    private readonly string _path = Directory.CreateTempSubdirectory("zeraxis-cp-").FullName;
    public void Dispose() => Directory.Delete(_path, true);

    [Fact]
    public void LostWritesAndTornCheckpointCannotSplitATransaction()
    {
        var log = Path.Combine(_path, "database.zrx");
        var pack = Path.Combine(_path, "pages.zpk");
        long logStart, packStart, prefix;
        using (var db = new PersistentDatabase(_path, persistCheckpoints: true))
        {
            var sql = new SqlExecutor(db);
            sql.Execute("CREATE TABLE T(Id BIGINT PRIMARY KEY,V BIGINT RESOLVE SUM)");
            sql.Execute("INSERT INTO T VALUES(1,1),(2,1)");
            for (int i = 0; i < 6; i++)
                db.Append(Input.Add(new(1), "V", 1), Input.Add(new(2), "V", 1));
            logStart = new FileInfo(log).Length;
            packStart = new FileInfo(pack).Length;
            sql.Execute("BEGIN");
            sql.Execute("CONTRIBUTE INTO T VALUES(1,2)");
            sql.Execute("CONTRIBUTE INTO T VALUES(2,4)");
            sql.Execute("COMMIT");
            prefix = db.Files.Offset(new(Section.Checkpoint, 1, 1))!.Value;
        }
        var full = File.ReadAllBytes(pack);
        var decisions = File.ReadAllBytes(log);
        Assert.Equal(64, decisions.Length - logStart);
        Assert.InRange(prefix, packStart, full.Length - 33);

        static void Verify(PersistentDatabase db, long a, long b)
        {
            var sql = new SqlExecutor(db);
            var result = sql.Execute("SELECT V FROM T ORDER BY Id");
            Assert.Equal(a, result.Rows[0][0]);
            Assert.Equal(b, result.Rows[1][0]);
        }

        // Simulate media images in a private fixture. A missing decision can
        // leave any suffix of the uncommitted pack absent, including a torn page.
        foreach (long end in new[] { packStart, prefix + 12, prefix + 33, full.Length - 1, full.Length })
        {
            File.WriteAllBytes(pack, full[..(int)end]);
            foreach (int tail in new[] { 0, 1, 32, 63 })
            {
                File.WriteAllBytes(log, decisions[..((int)logStart + tail)]);
                using var db = new PersistentDatabase(_path);
                Verify(db, 7, 7);
            }
        }
        File.WriteAllBytes(log, decisions);
        var damaged = full.ToArray();
        damaged[prefix + 32] ^= 1;
        foreach (var image in new[] { damaged, full[..(int)prefix] })
        {
            File.WriteAllBytes(pack, image);
            Assert.Throws<InvalidDataException>(() => new PersistentDatabase(_path));
            using var safe = PersistentDatabase.OpenLastValid(_path);
            Assert.True(safe.IsReadOnly);
            Verify(safe, 7, 7);
        }
        File.WriteAllBytes(pack, full);
        using var complete = new PersistentDatabase(_path);
        Verify(complete, 9, 11);
        Assert.Equal(2, complete.RecoveryDiagnostics.PersistedPrefixesLoaded);
        Assert.Equal(complete.Current.Replay(new(1), "V", new(8)), complete.Current.Read(new(1), "V"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryBuiltInSurvivesRetractionsAndReopen(bool enabled)
    {
        var kinds = Enum.GetValues<Resolution>().Where(r => r != Resolution.Custom).ToArray();
        var id = new Gtri(1);
        using (var db = new PersistentDatabase(_path, persistCheckpoints: enabled))
        {
            db.CreateTable("T", kinds.Select(r => (r.ToString(), ValueKind.Int64, r)).ToArray());
            db.Insert("T", "1");
            for (int i = 1; i <= 16; i++)
                db.Append(kinds.Select(r => r == Resolution.Latest ? Input.Assign(id, r.ToString(), (long)i)
                    : Input.Add(id, r.ToString(), i)).ToArray());
            db.Approve(db.StageAmendment(new(1), default, kinds.Select(r => Input.Retract(id, r.ToString())).ToArray()), "review");
        }
        Assert.Equal(enabled, DatabaseRequirements.Inspect(_path).UsesCheckpoints);
        using var reopened = new PersistentDatabase(_path);
        Assert.Equal(enabled ? 28 : 0, reopened.RecoveryDiagnostics.PersistedPrefixesLoaded);
        foreach (var r in kinds)
        for (int z = 1; z <= 16; z++)
            Assert.Equal(reopened.Current.Replay(id, r.ToString(), new(z)),
                reopened.Current.ReadAt(id, r.ToString(), new(z)));
    }
}
