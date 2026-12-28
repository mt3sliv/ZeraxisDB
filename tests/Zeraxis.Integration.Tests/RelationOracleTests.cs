using Zeraxis.Core;
using Zeraxis.Engine;
using Zeraxis.Sql;
using Zeraxis.Storage;

namespace Zeraxis.Integration.Tests;

public sealed partial class RelationTests
{
    [Theory]
    [InlineData(792)]
    [InlineData(9305)]
    public void RandomMovesAndSparseAmendmentsMatchIndependentGroups(int seed)
    {
        var rng = new Random(seed);
        var owner = new long[] {1,1};
        var amount = new long?[] {250,150};
        var quantity = new long[] {1,1};
        var expected = new Dictionary<GoldSnapshotId,(long?[] Sums, long[] Counts, long[] Owners)>();
        void Verify(GoldSnapshot view)
        {
            var answer = expected[view.Id];
            for (int i = 0; i < 3; i++)
            {
                var customer = new Gtri((ulong)i+1);
                var total = view.Read(customer,"Lifetime");
                Assert.Equal(answer.Sums[i],(long?)total.Value);
                Assert.Equal(answer.Counts[i],view.Read(customer,"OrderCount").Value);
                Assert.Equal(total,view.Recompute(customer,"Lifetime"));
                var references = view.Referencing(customer,"Buyer");
                Assert.Equal(answer.Owners.Count(x => x == i+1),references.Length);
                foreach (var source in references)
                {
                    Assert.Equal(i+1,answer.Owners[(int)source.Value-4]);
                    Assert.Equal(customer,view.Related(source,"Buyer")!.Record);
                }
            }
        }
        void Capture(GoldSnapshot view)
        {
            var sums = new long?[3];
            var counts = new long[3];
            for (int i=0; i<2; i++)
            {
                if (amount[i] == null) continue;
                var k = owner[i]-1;
                sums[k] = (sums[k] ?? 0L) + amount[i]*quantity[i];
                counts[k]++;
            }
            expected.Add(view.Id,(sums,counts,owner.ToArray()));
            Verify(view);
        }
        for (int pass = 0; pass < 2; pass++)
        {
            using var db = new PersistentDatabase(Db, persistCheckpoints:true);
            if (pass == 0)
            {
                new SqlExecutor(db).ExecuteScript(Orders);
                Capture(db.Current);
            }
            else Verify(db.Current);
            for (int n = 0; n < 36; n++)
            {
                var before = db.Current;
                int i = rng.Next(2);
                var order = new Gtri((ulong)i+4);
                if (n % 3 == 0)
                {
                    owner[i] = rng.Next(1,4);
                    db.Append(Input.Assign(order,"Customer",owner[i]));
                }
                else if (n % 3 == 1)
                {
                    quantity[i] = rng.Next(0,9);
                    db.Append(Input.Assign(order,"Qty",quantity[i]));
                }
                else
                {
                    amount[i] = rng.Next(4) == 0 ? null : rng.Next(-100,101);
                    var z = new RevisionId(i+3);
                    var input = amount[i].HasValue ? Input.Assign(order,"Amount",amount[i]) : Input.Retract(order,"Amount");
                    db.Approve(db.StageAmendment(z, before.Accepted(z).Amendment, input),"seed");
                }
                Verify(before);
                Capture(db.Current);
            }
        }
        using var reopened = new PersistentDatabase(Db);
        foreach (var snapshot in expected.Keys) Verify(reopened.GetSnapshot(snapshot));
    }

    [Fact]
    public void CorruptRelationshipBlockFailsClosed()
    {
        GoldSnapshotId prior;
        long offset;
        using (var db = new PersistentDatabase(Db))
        {
            var sql = new SqlExecutor(db);
            sql.ExecuteScript(Orders);
            prior = db.Current.Id;
            sql.Execute("UPDATE Orders SET Customer=2 WHERE Id=10");
            offset = db.Files.Offset(new(Section.RelationData, (ulong)db.Current.Id.Value))!.Value;
        }
        using (var pack = File.Open(Path.Combine(Db,"pages.zpk"), FileMode.Open, FileAccess.ReadWrite))
        {
            pack.Position = offset+32;
            var b = pack.ReadByte();
            pack.Position--;
            pack.WriteByte((byte)(b ^ 1));
        }
        Assert.Throws<InvalidDataException>(() => new PersistentDatabase(Db));
        using var fallback = PersistentDatabase.OpenLastValid(Db);
        Assert.True(fallback.IsReadOnly);
        Assert.Equal(prior,fallback.Current.Id);
        Assert.Equal(400L,fallback.Current.Read(new(1),"Lifetime").Value);
        Assert.Equal(new Gtri(1),fallback.Current.Related(new(4),"Buyer")!.Record);
    }
}
