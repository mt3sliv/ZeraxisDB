using Zeraxis.Core;
using Zeraxis.Engine;

namespace Zeraxis.Integration.Tests;

public class BatchPublicationTests
{
    private static Gtri Setup(InMemoryEngine db, string table, long seed = 0)
    {
        db.CreateTable(table, ("Amount", ValueKind.Int64, Resolution.Sum));
        return db.Insert(table, "K", ("Amount", seed));
    }

    private static BatchInput InputFor(string table, Gtri id, long? n, string key = "k") =>
        new(table, "row", "Amount", n, id, ContributionKey: key);

    [Fact]
    public void OneCommitAcrossTablesWithNewRowsAndOverflowIsolation()
    {
        using var db = new InMemoryEngine();
        var a = Setup(db, "A");
        var b = Setup(db, "B", long.MaxValue);
        var batch = new Batch("Transfer", "day");
        db.DefineScope(batch.Scope, new BatchTarget("A", "Amount", a),
            new BatchTarget("A", "Amount"), new BatchTarget("B", "Amount", b));
        var pin = db.Current;
        BatchInput[] Values(long amount) =>
            [InputFor("A", a, 15), new("A", "extra", "Amount", 5L, NewKey: "new"), InputFor("B", b, amount)];
        var failed = db.StageBatch(batch, Values(1));
        Assert.False(db.PromoteAttempt(failed.Id).Success);
        Assert.Equal(AttemptStatus.Failed, db.GetAttempt(failed.Id).Status);
        Assert.Same(pin, db.Current);
        Assert.Null(db.Current.Find("A", "new"));
        Assert.Empty(pin.Batches);
        var staged = db.StageBatch(new("Transfer", "day"), Values(-1));
        var validated = db.ValidateAttempt(staged.Id);
        Assert.Same(pin, db.Current);
        var result = db.PromoteAttempt(staged.Id);
        Assert.True(result.Success);
        Assert.Same(pin, db.Current.Parent);
        Assert.Equal(pin.Id.Value + 1, result.NewSnapshotId.Value);
        Assert.Equal(15L, db.Current.Read(a, "Amount").Value);
        Assert.Equal(long.MaxValue - 1, db.Current.Read(b, "Amount").Value);
        var newId = db.Current.Find("A", "new")!.Value;
        Assert.True(newId.Value > b.Value + 1); // failed candidate consumed a reservation
        Assert.Equal(5L, db.Current.Read(newId, "Amount").Value);
        Assert.Equal(2, validated.Changes.Length);
        Assert.All(db.GetAttempt(staged.Id).Changes, r => Assert.Equal(result.NewSnapshotId, r.Published));
        var after = db.Current;
        var again = db.StageBatch(new("Transfer", "day"), Values(1));
        Assert.False(db.PromoteAttempt(again.Id).Success);
        Assert.Same(after, db.Current);
        Assert.Equal(staged.Id, after.Batches[batch.Scope].ExecutionId);
    }

    [Fact]
    public void ReplacementFoldsFinalInputsOnceAcrossOriginalRevisions()
    {
        using var db = new InMemoryEngine();
        var id = Setup(db, "T");
        db.DefineScope(new("S", "x"), new BatchTarget("T", "Amount", id));
        void Load(params BatchInput[] values) =>
            Assert.True(db.PromoteAttempt(db.StageBatch(new("S", "x"), values).Id).Success);
        Load(InputFor("T", id, 0));
        Load(InputFor("T", id, 0), InputFor("T", id, 1, "later"));
        long folds = db.Current.Diagnostics.FoldCount;
        // Applying the older amendment first in isolation would overflow.
        Load(InputFor("T", id, long.MaxValue), InputFor("T", id, -1, "later"));
        Assert.Equal(long.MaxValue - 1, db.Current.Read(id, "Amount").Value);
        Assert.Equal(folds + 1, db.Current.Diagnostics.FoldCount);
    }

    [Fact]
    public void LineageIsPinnedCyclesFailAndSupersessionInvalidatesTransitively()
    {
        using var db = new InMemoryEngine();
        var id = Setup(db, "T");
        foreach (string name in new[] { "Raw", "Clean", "Report", "Other" })
            db.DefineScope(new(name, "day"), new BatchTarget("T", "Amount", id));
        PromotionResult Load(string name, long n, params Guid[] parents)
        {
            var batch = new Batch(name, "day")
            {
                PipelineVersion = "2.1", Watermark = $"v{n}", InputSnapshots = [db.Current.Id],
                Dependencies = [.. parents]
            };
            return db.PromoteAttempt(db.StageBatch(batch, [InputFor("T", id, n)]).Id);
        }
        var raw = Load("Raw", 1).ExecutionId!.Value;
        var clean = Load("Clean", 2, raw).ExecutionId!.Value;
        var report = Load("Report", 3, clean).ExecutionId!.Value;
        var pin = db.Current;
        Assert.False(Load("Raw", 99, report).Success);
        Assert.False(Load("Other", 99, Guid.NewGuid()).Success);
        Assert.Same(pin, db.Current);
        var next = Load("Raw", 4).ExecutionId!.Value;
        Assert.True(db.Current.Batches[new("Clean", "day")].Stale);
        Assert.True(db.Current.Batches[new("Report", "day")].Stale);
        Assert.False(pin.Batches[new("Report", "day")].Stale);
        Assert.False(Load("Other", 5, clean).Success);
        Assert.False(Load("Clean", 6, raw).Success);
        Assert.Equal(9L, db.Current.Read(id, "Amount").Value);
        var refreshed = Load("Clean", 5, next).ExecutionId!.Value;
        Assert.True(Load("Report", 6, refreshed).Success);
        Assert.False(db.Current.Batches[new("Report", "day")].Stale);
        var metadata = db.GetAttempt(refreshed).Batch;
        Assert.Equal(next, Assert.Single(metadata.Dependencies));
        Assert.Equal("2.1", metadata.PipelineVersion);
        Assert.Equal("v5", metadata.Watermark);
        Assert.Equal(db.GetAttempt(refreshed).Base, Assert.Single(metadata.InputSnapshots));
        var unknown = new Batch("Other", "day") { InputSnapshots = [new(long.MaxValue)] };
        Assert.False(db.PromoteAttempt(db.StageBatch(unknown, []).Id).Success);
    }

    [Fact]
    public async Task ConcurrentRetriesHaveOnlyOnePublication()
    {
        using var db = new InMemoryEngine();
        var id = Setup(db, "T");
        var batch = new Batch("Load", "1");
        db.DefineScope(batch.Scope, new BatchTarget("T", "Amount", id));
        var pin = db.Current;
        var candidates = Enumerable.Range(0, 8)
            .Select(_ => db.ValidateAttempt(db.StageBatch(batch, [InputFor("T", id, 10)]).Id)).ToArray();
        var results = await Task.WhenAll(candidates.Select(c => Task.Run(() => db.PromoteAttempt(c.Id))));
        Assert.Single(results.Distinct());
        Assert.True(results[0].Success);
        Assert.Same(pin, db.Current.Parent);
        Assert.Equal(10L, db.Current.Read(id, "Amount").Value);
        var attempts = db.Attempts(batch.Scope);
        Assert.Single(attempts, a => a.Status == AttemptStatus.Promoted);
        Assert.Equal(7, attempts.Count(a => a.Status == AttemptStatus.Replayed));
    }

    [Theory]
    [InlineData(41)]
    [InlineData(521)]
    [InlineData(903)]
    public void SeededReplacementMatchesIndependentOwnedSetOracle(int seed)
    {
        using var db = new InMemoryEngine();
        var id = Setup(db, "T", 7);
        var random = new Random(seed);
        var totals = new long[3];
        for (int i = 0; i < totals.Length; i++)
            db.DefineScope(new("Daily", i.ToString()), new BatchTarget("T", "Amount", id));
        var pins = new List<(GoldSnapshot Pin, long Expected)>();
        for (int step = 0; step < 120; step++)
        {
            int index = random.Next(totals.Length);
            var batch = new Batch("Daily", index.ToString());
            var values = Enumerable.Range(0, 7).Where(_ => random.Next(3) != 0)
                .Select(k => InputFor("T", id, random.Next(5) == 0 ? null : random.Next(-40, 41), k.ToString()))
                .ToArray();
            var pin = db.Current;
            pins.Add((pin, 7 + totals.Sum()));
            var candidate = db.ValidateAttempt(db.StageBatch(batch, values).Id);
            Assert.Equal(AttemptStatus.Validated, candidate.Status);
            Assert.Same(pin, db.Current);
            if (random.Next(5) == 0)
            {
                db.RejectAttempt(candidate.Id, "test", "reject");
                Assert.Same(pin, db.Current);
            }
            else
            {
                var result = db.PromoteAttempt(candidate.Id);
                Assert.True(result.Success);
                totals[index] = values.Sum(x => (long?)x.Value ?? 0L);
                Assert.Equal(result, db.PromoteAttempt(db.StageBatch(batch, values.Reverse()).Id));
                Assert.Equal(result.NewSnapshotId, db.Current.Id);
            }
            Assert.Equal(7 + totals.Sum(), db.Current.Read(id, "Amount").Value);
        }
        foreach (var (pin, expected) in pins) Assert.Equal(expected, pin.Read(id, "Amount").Value);
    }
    [Fact]
    public void DirectCorrectionInvalidatesExactDeclaredInputsOnlyAfterApproval()
    {
        using var db = new InMemoryEngine();
        var id = Setup(db, "T", 10);
        var source = db.Append(Input.Add(id, "Amount", 3));
        db.DefineScope(new("Extract", "A"), new BatchTarget("T", "Amount", id));
        db.DefineScope(new("Report", "A"), new BatchTarget("T", "Amount", id));
        Batch Extract(int w) => new("Extract", "A") { InputRevisions = [new(source, new(w))] };
        var first = db.StageBatch(Extract(0), [InputFor("T", id, 6)]);
        Assert.True(db.PromoteAttempt(first.Id).Success);
        Assert.NotNull(db.GetAttempt(first.Id).ValidatedAt);
        var report = new Batch("Report", "A") { Dependencies = [first.Id] };
        Assert.True(db.PromoteAttempt(db.StageBatch(report, [InputFor("T", id, 12)]).Id).Success);
        var pin = db.Current;
        var rejected = db.StageAmendment(source, new(0), Input.Add(id, "Amount", 4));
        db.Reject(rejected, "qa");
        Assert.Same(pin, db.Current);
        var approved = db.StageAmendment(source, new(0), Input.Add(id, "Amount", 7));
        db.Approve(approved, "qa");
        Assert.All(pin.Batches.Values, output => Assert.False(output.Stale));
        Assert.All(db.Current.Batches.Values, output => Assert.True(output.Stale));
        Assert.False(db.PromoteAttempt(db.StageBatch(Extract(0), []).Id).Success);
        Assert.True(db.PromoteAttempt(db.StageBatch(Extract(2), [InputFor("T", id, 14)]).Id).Success);
        Assert.False(db.Current.Batches[first.Batch.Scope].Stale);
        Assert.True(db.Current.Batches[report.Scope].Stale);
    }

    [Fact]
    public void ExplicitGrantsDoNotAllowRebindingAnExistingSource()
    {
        using var db = new InMemoryEngine();
        var a = Setup(db, "T");
        var b = db.Insert("T", "other");
        db.DefineScope(new("Load", "A"), new BatchTarget("T", "Amount", a), new BatchTarget("T", "Amount", b));
        Assert.True(db.PromoteAttempt(db.StageBatch(new("Load", "A"), [InputFor("T", a, 5)]).Id).Success);
        var pin = db.Current;
        var changed = db.StageBatch(new("Load", "A"), [InputFor("T", b, 20)]);
        Assert.False(db.PromoteAttempt(changed.Id).Success);
        Assert.Same(pin, db.Current);
    }
}
