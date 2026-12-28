using Zeraxis.Core;
using Zeraxis.Engine;

namespace Zeraxis.Integration.Tests;

public class ReferenceOracleTests
{
    private record Entry(long? Value, bool Present = true);

    // Independent reference model. One slot per original Z, replaced only on approval.
    private static GoldValue Oracle(IEnumerable<Entry> entries, bool sum)
    {
        var present = entries.Where(x => x.Present).ToList();
        if (present.Count == 0) return new(CellStatus.Absent);
        var values = present.Where(x => x.Value.HasValue).ToArray();
        long? result = sum
            ? values.Length == 0 ? null : values.Sum(x => x.Value!.Value)
            : present[^1].Value;
        return result.HasValue ? new(CellStatus.Value, result.Value) : new(CellStatus.Null);
    }

    [Theory]
    [InlineData(17)]
    [InlineData(109)]
    [InlineData(8421)]
    public void EachPublicationMatchesIndependentFoldAndPinnedCutoffs(int seed)
    {
        using var db = new InMemoryEngine();
        db.CreateTable("T", ("S", ValueKind.Int64, Resolution.Sum), ("L", ValueKind.Int64, Resolution.Latest));
        var id = db.Insert("T", "K", ("S", 0L), ("L", 0L));
        var random = new Random(seed);
        List<Entry> sum = [new(0)], latest = [new(0)];
        List<Amendment> accepted = [new(0)];
        List<(GoldSnapshot View, GoldValue Sum, GoldValue Latest)> pins = [];
        long? Number() => random.Next(5) == 0 ? null : random.Next(-25, 26);
        for (int i = 0; i < 180; i++)
        {
            var pin = db.Current;
            pins.Add((pin, Oracle(sum, true), Oracle(latest, false)));
            if (random.Next(3) == 0)
            {
                var s = new Entry(Number());
                var l = new Entry(Number());
                var z = db.Append(Input.Add(id, "S", s.Value), Input.Assign(id, "L", l.Value));
                Assert.Equal(sum.Count, z.Value);
                sum.Add(s);
                latest.Add(l);
                accepted.Add(new(0));
            }
            else
            {
                int z = random.Next(sum.Count);
                bool isSum = random.Next(2) == 0;
                var change = new Entry(Number(), random.Next(4) != 0);
                var input = !change.Present ? Input.Retract(id, isSum ? "S" : "L")
                    : isSum ? Input.Add(id, "S", change.Value) : Input.Assign(id, "L", change.Value);
                var candidate = db.StageAmendment(new(z), accepted[z], input);
                Assert.Same(pin, db.Current);
                if (random.Next(5) == 0)
                {
                    db.Reject(candidate, "oracle");
                    Assert.Same(pin, db.Current);
                }
                else
                {
                    db.Approve(candidate, "oracle");
                    accepted[z] = candidate.Amendment;
                    (isSum ? sum : latest)[z] = change;
                }
            }
            var current = db.Current;
            Assert.Equal(Oracle(sum, true), current.Read(id, "S"));
            Assert.Equal(Oracle(latest, false), current.Read(id, "L"));
            int cutoff = random.Next(sum.Count);
            Assert.Equal(Oracle(sum.Take(cutoff + 1), true), current.ReadAt(id, "S", new(cutoff)));
            Assert.Equal(Oracle(latest.Take(cutoff + 1), false), current.ReadAt(id, "L", new(cutoff)));
            Assert.Equal("K", current.KeyAt(id, new(0)));
        }
        foreach (var (view, s, l) in pins)
        {
            Assert.Equal(s, view.Read(id, "S"));
            Assert.Equal(l, view.Read(id, "L"));
        }
    }

    [Fact]
    public void CurrentAndPinnedReadsNeverReplay()
    {
        using var db = new InMemoryEngine();
        db.CreateTable("T", ("Name", ValueKind.Text));
        var id = db.Insert("T", "K", ("Name", "original"));
        var first = db.Current;
        for (int i = 0; i < 128; i++) db.Append(Input.Assign(id, "Name", i.ToString()));
        var counter = first.Diagnostics;
        long before = counter.FoldCount;
        for (int i = 0; i < 100; i++)
        {
            Assert.Equal("127", db.GetGoldName(id));
            Assert.Equal("original", db.GetGoldName(id, first.Id));
        }
        Assert.Equal(before, counter.FoldCount);
        Assert.Equal("original", db.Current.ReadAt(id, "Name", new(0)).Value);
        Assert.Equal(before + 1, counter.FoldCount);
    }

    [Fact]
    public async Task PinnedReadersSeeWholeCrossTableRevisions()
    {
        using var db = new InMemoryEngine();
        db.CreateTable("A", ("Value", ValueKind.Int64));
        db.CreateTable("B", ("Value", ValueKind.Int64));
        var a = db.Insert("A", "K", ("Value", 0L));
        var b = db.Insert("B", "K", ("Value", 0L));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Run(async () =>
        {
            await start.Task;
            for (long i = 1; i <= 100; i++)
                db.Append(Input.Assign(a, "Value", i), Input.Assign(b, "Value", i));
        });
        var initial = db.Current;
        start.SetResult();
        for (int i = 0; i < 200; i++)
        {
            var pin = db.Current;
            var left = pin.Read(a, "Value");
            await Task.Yield();
            Assert.Equal(left, pin.Read(b, "Value"));
        }
        await writer;
        Assert.Equal(0L, initial.Read(a, "Value").Value);
        Assert.Equal(100L, db.Current.Read(b, "Value").Value);
    }
}
