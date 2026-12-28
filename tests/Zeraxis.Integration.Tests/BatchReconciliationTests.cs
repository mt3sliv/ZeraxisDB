using Zeraxis.Core;
using Zeraxis.Engine;

namespace Zeraxis.Integration.Tests;

public class BatchReconciliationTests
{
    private static InMemoryEngine Database()
    {
        var db = new InMemoryEngine();
        foreach (var table in new[] { "Customers", "Orders" })
            db.CreateTable(table, ("Balance", ValueKind.Int64, Resolution.Sum),
                ("Name", ValueKind.Text, Resolution.Latest));
        return db;
    }

    private static BatchInput Amount(Gtri id, long? value, string key = "x") =>
        new("Customers", "source", "Balance", value, id, ContributionKey: key);

    private static Batch CreateScope(InMemoryEngine db, Gtri id, string key)
    {
        var batch = new Batch("Daily", key);
        db.DefineScope(batch.Scope, new BatchTarget("Customers", "Balance", id),
            new BatchTarget("Customers", "Name", id));
        return batch;
    }

    private static BatchExecution Run(InMemoryEngine db, Batch batch, params BatchInput[] inputs)
    {
        var staged = db.StageBatch(batch, inputs, "loader");
        var outcome = db.PromoteAttempt(staged.Id, "approver");
        Assert.True(outcome.Success, outcome.Message);
        return db.GetAttempt(staged.Id);
    }

    [Fact]
    public void FrozenRequestReorderedRetryAndContentConflicts()
    {
        using var db = Database();
        var id = db.Insert("Customers", "A");
        var batch = CreateScope(db, id, "Monday");
        var inputs = new[] { Amount(id, 10), Amount(id, 20, "y") };
        var pin = db.Current;
        var first = db.StageBatch(batch, inputs, "loader");
        inputs[0] = Amount(id, 999);
        Assert.Equal(AttemptStatus.Staged, first.Status);
        var validated = db.ValidateAttempt(first.Id);
        Assert.Equal(AttemptStatus.Validated, validated.Status);
        Assert.Equal(2, validated.Added);
        Assert.Same(pin, db.Current);
        Assert.Null(db.GetGoldBalance(id));
        var result = db.PromoteAttempt(first.Id, "reviewer");
        Assert.True(result.Success);
        Assert.Equal(30L, db.GetGoldBalance(id));
        var audit = db.GetAttempt(first.Id);
        Assert.Equal("reviewer", audit.DecisionActor);
        Assert.Equal("loader", audit.Author);
        Assert.Equal(pin.Id, audit.Base);
        Assert.Equal(db.Current.Commit, result.Commit);
        Assert.Equal(1, audit.SourceRows);
        Assert.Equal(2, audit.InputCount);
        Assert.NotNull(audit.DecidedAt);
        Assert.Equal(first.Id, Assert.Single(audit.Changes).ExecutionId);
        db.Append(Input.Add(id, "Balance", 5));
        var later = db.Current;
        var retry = db.StageBatch(batch, [Amount(id, 20, "y"), Amount(id, 10)]);
        Assert.Equal(AttemptStatus.Replayed, retry.Status);
        Assert.Equal(result, db.PromoteAttempt(retry.Id));
        Assert.Equal(result, db.PromoteAttempt(first.Id));
        Assert.Equal(first.InputDigest, retry.InputDigest);
        Assert.NotEqual(first.Id, retry.Id);
        Assert.Equal(2, retry.Number);
        Assert.False(db.PromoteAttempt(db.StageBatch(batch, inputs).Id).Success);
        var other = new Batch("Daily", "Monday", batch.IdempotencyKey) { Watermark = "different" };
        Assert.Equal(AttemptStatus.Failed, db.StageBatch(other, [Amount(id, 10), Amount(id, 20, "y")]).Status);
        Assert.Same(later, db.Current);
        Assert.Equal(35L, db.GetGoldBalance(id));
        Assert.Equal(4, db.Attempts(batch.Scope).Length);
    }

    [Fact]
    public void ReplacementAmendsOnlyOwnedInputsAndPreservesLaterWork()
    {
        using var db = Database();
        var id = db.Insert("Customers", "A", ("Balance", 100L));
        var first = CreateScope(db, id, "A");
        var second = CreateScope(db, id, "B");
        BatchInput Name(string name) => new("Customers", "source", "Name", name, id);
        var original = Run(db, first, Amount(id, 20), Amount(id, 30, "drop"), Name("before"));
        var z = Assert.Single(original.Changes).Id;
        Run(db, second, Amount(id, 25), Name("later"));
        var pin = db.Current;
        Assert.Equal(175L, db.GetGoldBalance(id));
        var rerun = Run(db, new("Daily", "A"), Name("corrected"), Amount(id, 25), Amount(id, 5, "new"));
        Assert.Equal((1, 2, 1), (rerun.Added, rerun.Updated, rerun.Retracted));
        Assert.Equal(155L, db.GetGoldBalance(id));
        Assert.Equal("later", db.GetGoldName(id));
        Assert.Equal(175L, db.GetGoldBalance(id, pin.Id));
        Assert.Equal(150L, pin.ReadAt(id, "Balance", z).Value);
        Assert.Equal(125L, db.Current.ReadAt(id, "Balance", z).Value);
        Assert.Equal("corrected", db.Current.ReadAt(id, "Name", z).Value);
        Assert.Equal(original.Id, db.Current.Batches[first.Scope].Supersedes);
        Assert.Equal(new Amendment(1), db.Current.Accepted(z).Amendment);
        Assert.Equal(3, db.Inspect(z, Amendment.Original).Inputs.Length);
        Assert.Throws<InvalidOperationException>(() => db.StageAmendment(z, new(1), Input.Add(id, "Balance", 9)));

        var unchanged = Run(db, new("Daily", "A"), Amount(id, 5, "new"), Name("corrected"), Amount(id, 25));
        Assert.Empty(unchanged.Changes);
        var empty = Run(db, new("Daily", "A"));
        Assert.Equal(3, empty.Retracted);
        Assert.Equal(2, empty.Changes.Length);
        Assert.Equal(125L, db.GetGoldBalance(id));
        Assert.Equal("later", db.GetGoldName(id));
        Run(db, new("Daily", "A"), Amount(id, null));
        Assert.Equal(z, db.Current.Batches[first.Scope].Outputs[Amount(id, null).Key].Revision);
        Assert.Equal(125L, db.GetGoldBalance(id));
        Run(db, new("Daily", "A"), Amount(id, 7));
        Assert.Equal(132L, db.GetGoldBalance(id));
    }

    [Fact]
    public void NewRowsUseStableSourceIdentityAndNeverRebindOnKeyReuse()
    {
        using var db = Database();
        var initial = new Batch("Import", "one");
        db.DefineScope(initial.Scope, new BatchTarget("Customers", "Balance"), new BatchTarget("Customers", "Name"));
        BatchInput New(string source, string key, long value) =>
            new("Customers", source, "Balance", value, NewKey: key);
        var first = New("src1", "K", 5);
        Run(db, initial, first, new("Customers", "src1", "Name", "Ada", NewKey: "K"));
        var id = db.Current.Find("Customers", "K")!.Value;
        db.ChangeKey(id, "moved");
        Run(db, new("Import", "one"), New("src2", "K", 20), first with { Value = 7L });
        var second = db.Current.Find("Customers", "K")!.Value;
        Assert.NotEqual(id, second);
        Assert.Equal(id, db.Current.Find("Customers", "moved"));
        Assert.Equal(7L, db.GetGoldBalance(id));
        Assert.Equal(CellStatus.Absent, db.Current.Read(id, "Name").Status);
        db.Delete(id);
        var replacement = db.Insert("Customers", "moved", ("Balance", 150L));
        var pin = db.Current;
        var retry = db.StageBatch(new("Import", "one"), [first]);
        Assert.False(db.PromoteAttempt(retry.Id).Success);
        Assert.Same(pin, db.Current);
        Assert.Equal(150L, db.GetGoldBalance(replacement));
        Assert.Equal(20L, db.GetGoldBalance(second));
    }

    [Fact]
    public void RejectionStaleBaseAndFailedValidationCannotLeakIntoNextParent()
    {
        using var db = Database();
        var id = db.Insert("Customers", "A");
        var initial = CreateScope(db, id, "A");
        var z = Run(db, initial, Amount(id, 10)).Changes[0].Id;
        var pin = db.Current;
        var staged = db.StageBatch(new("Daily", "A"), [Amount(id, 25)]);
        var candidate = db.ValidateAttempt(staged.Id);
        Assert.Equal(AttemptStatus.Validated, candidate.Status);
        db.RejectAttempt(staged.Id, "qa", "incorrect source");
        Assert.Equal(Decision.Rejected, db.Inspect(z, new(1)).Status);
        Assert.False(db.PromoteAttempt(staged.Id).Success);
        Assert.Same(pin, db.Current);
        var stale = db.StageBatch(new("Daily", "A"), [Amount(id, 90)]);
        db.ValidateAttempt(stale.Id);
        db.Append(Input.Add(id, "Balance", 2));
        Assert.False(db.PromoteAttempt(stale.Id).Success);
        Assert.Equal(AttemptStatus.Failed, db.GetAttempt(stale.Id).Status);
        var next = Run(db, new("Daily", "A"), Amount(id, 30));
        var w = Assert.Single(next.Changes);
        Assert.Equal(new Amendment(3), w.Amendment);
        Assert.Equal(Amendment.Original, w.Parent);
        Assert.Equal(32L, db.GetGoldBalance(id));
        Assert.Equal(10L, db.GetGoldBalance(id, pin.Id));
    }

    [Fact]
    public void UndeclaredDuplicateReboundAndInvalidInputsFailClosed()
    {
        using var db = Database();
        var id = db.Insert("Customers", "A");
        var other = db.Insert("Customers", "B");
        var batch = CreateScope(db, id, "A");
        Assert.Throws<InvalidOperationException>(() => db.DefineScope(batch.Scope, new BatchTarget("Customers", "Name", other)));
        var pin = db.Current;
        foreach (BatchInput[] inputs in new BatchInput[][]
                 {
                     [Amount(other, 1)], [Amount(id, 1), Amount(id, 2)],
                     [Amount(id, 1) with { Value = "bad" }], [Amount(id, 1) with { NewKey = "x" }]
                 })
        {
            var attempt = db.StageBatch(new("Daily", "A"), inputs);
            Assert.False(db.PromoteAttempt(attempt.Id).Success);
            Assert.Equal(AttemptStatus.Failed, db.GetAttempt(attempt.Id).Status);
        }
        Assert.False(db.PromoteAttempt(db.StageBatch(new("Unknown", "A"), []).Id).Success);
        Assert.Same(pin, db.Current);
        var abandoned = db.StageBatch(batch, [Amount(id, 11)]);
        Assert.Equal(AttemptStatus.Abandoned, db.AbandonAttempt(abandoned.Id, "loader", "cancel").Status);
        Assert.False(db.PromoteAttempt(abandoned.Id).Success);
        Assert.Throws<InvalidOperationException>(() => db.RejectAttempt(abandoned.Id, "qa", "late"));
    }
}
