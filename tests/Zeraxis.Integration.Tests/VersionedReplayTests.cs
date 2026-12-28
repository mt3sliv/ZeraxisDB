using Zeraxis.Core;
using Zeraxis.Engine;
using Zeraxis.Resolvers;
using Zeraxis.Sql;

namespace Zeraxis.Integration.Tests;

public sealed class VersionedReplayTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("zeraxis-replay-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private sealed record OrderedState(long? Total) : IImmutableResolverState;
    private sealed class Ordered(long factor) : ITemporalResolver<long, OrderedState, long?>, IResolverCheckpointCodec
    {
        public byte[] Encode(IImmutableResolverState state)
        {
            var data = new byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(data, ((OrderedState)state).Total ?? long.MinValue);
            return data;
        }
        public IImmutableResolverState Decode(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length != 8) throw new InvalidDataException();
            var value = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(bytes);
            return new OrderedState(value == long.MinValue ? null : value);
        }
        public OrderedState Initialize() => new((long?)null);
        public OrderedState Apply(OrderedState state, Contribution<long> input) =>
            !input.IsPresent || input.IsNull ? state : input.Payload == -999
                ? throw new ArithmeticException("Rejected input")
                : new(checked(((state.Total ?? 0) * factor + input.Payload) % 1000003));
        public long? GetGold(OrderedState state, GoldSnapshotId snapshot) => state.Total;
        public bool TryCorrect(OrderedState state, Contribution<long> before, Contribution<long> after,
            out OrderedState result) => throw new InvalidOperationException("Ordered replay required.");
    }

    internal static ResolverRegistry Registry(bool includeFirst = true, bool includeSecond = true)
    {
        var registry = new ResolverRegistry();
        if (includeFirst) registry.RegisterCustom("ordered", new Ordered(3), "1.1", "factor=3");
        if (includeSecond) registry.RegisterCustom("ordered", new Ordered(7), "2.0", "factor=7");
        return registry;
    }

    [Fact]
    public void OldAndNewDefinitionsRequiredAndPinnedAcrossExportAndReopen()
    {
        var path = Path.Combine(_root, "db");
        var copy = Path.Combine(_root, "copy");
        GoldSnapshot old;
        GoldSnapshotId migrated;
        Gtri id;
        using (var db = new PersistentDatabase(path, registry: Registry(), persistCheckpoints: true))
        {
            db.CreateResolvedTable("T", new ColumnDefinition("V", ValueKind.Int64, "ordered", "1.1"));
            id = db.Insert("T", "x", ("V", 1L));
            for (int i = 2; i <= 32; ++i) db.Append(Input.Add(id, "V", i));
            old = db.Current;
            var definition = db.AlterColumn("T", "V", new("Score", ValueKind.Int64, "ORDERED", "2.0"));
            migrated = db.Current.Id;
            Assert.Equal(old.Tables["T"].Columns["V"].Id, definition.Id);
            Assert.Equal(migrated, db.Current.SchemaVersion);
            db.Approve(db.StageAmendment(new(15), default, Input.Add(id, "Score", 42)), "review");
            db.RelocateGoldPages();
            db.SaveToDirectory(copy);
        }
        var requirements = DatabaseRequirements.Inspect(path);
        Assert.True(requirements.UsesCheckpoints);
        Assert.Equal(5, requirements.MinimumPhase);
        Assert.Equal(2, requirements.CustomResolvers.Count);
        Assert.All(requirements.CustomResolvers, r => Assert.True(r.CheckpointCodec));
        Assert.Contains("1.1", Assert.Throws<NotSupportedException>(() =>
            new PersistentDatabase(path, registry: Registry(false))).Message);
        Assert.Contains("2.0", Assert.Throws<NotSupportedException>(() =>
            PersistentDatabase.OpenLastValid(path, Registry(true, false))).Message);
        var wrong = Registry(true, false);
        wrong.RegisterCustom("ordered", new Ordered(8), "2.0", "factor=8");
        Assert.Contains("Options", Assert.Throws<NotSupportedException>(() =>
            new PersistentDatabase(path, registry: wrong)).Message);
        foreach (var folder in new[] { path, copy })
        {
            using var db = InMemoryEngine.LoadFromDirectory(folder, Registry());
            var prior = db.GetSnapshot(old.Id);
            var view = db.Current;
            Assert.Equal(migrated, view.SchemaVersion);
            Assert.Equal(old.Read(id, "V"), prior.Read(id, "V"));
            Assert.True(db.RecoveryDiagnostics.CheckpointHits > 0);
            Assert.True(db.RecoveryDiagnostics.PersistedPrefixesLoaded >= 8);
            Assert.Equal(0, view.Diagnostics.FoldCount);
            long first = 0, second = 0, amended = 0;
            for (int i = 1; i <= 32; ++i)
            {
                first = (first * 3 + i) % 1000003;
                second = (second * 7 + i) % 1000003;
                amended = (amended * 7 + (i == 16 ? 42 : i)) % 1000003;
                var z = new RevisionId(i - 1);
                Assert.Equal(first, prior.ReadAt(id, "V", z).Value);
                Assert.Equal(second, db.GetSnapshot(migrated).ReadAt(id, "Score", z).Value);
                Assert.Equal(amended, view.ReadAt(id, "Score", z).Value);
                Assert.Equal(view.Replay(id, "Score", z), view.ReadAt(id, "Score", z));
            }
            var sql = new SqlExecutor(db);
            var args = new Dictionary<string, object?> { ["pin"] = old.Id };
            Assert.Equal(first, sql.Execute("SELECT V FROM T AT SNAPSHOT @pin", args).Rows[0][0]);
            Assert.Equal("1.1", sql.Execute("SELECT VERSION FROM SYSTEM_COLUMNS AT SNAPSHOT @pin", args).Rows[0][0]);
            Assert.Equal("2.0", sql.Execute("SELECT VERSION FROM SYSTEM_COLUMNS").Rows[0][0]);
            Assert.Equal("ORDERED", sql.Execute("SELECT RESOLVER FROM SYSTEM_COLUMNS").Rows[0][0]);
            Assert.Equal(33L, sql.Execute("SELECT COUNT(*) FROM HISTORY(T,'Score')").Rows[0][0]);
            Assert.Equal(16L, sql.Execute("SELECT CONTRIBUTION_AT(Score,REVISION=>15,AMENDMENT=>0) FROM T").Rows[0][0]);
            Assert.Equal(amended, sql.Execute("SELECT Score FROM T").Rows[0][0]);
            Assert.Throws<ArithmeticException>(() => db.Append(Input.Add(id, "Score", -999)));
            Assert.Same(view, db.Current);
        }
    }

    [Fact]
    public void SqlProjectsDecimalAveragesAndRawInputsAfterReopen()
    {
        using (var db = new PersistentDatabase(_root))
        {
            var sql = new SqlExecutor(db);
            sql.Execute("""
                CREATE TABLE T (Id BIGINT PRIMARY KEY, MeanValue BIGINT RESOLVE AVG,
                    N BIGINT NOT NULL RESOLVE COUNT, LowValue BIGINT RESOLVE MIN,
                    HighValue BIGINT RESOLVE MAX, Initial TEXT RESOLVE FIRST)
                """);
            sql.Execute("INSERT INTO T (Id,MeanValue,LowValue,HighValue,Initial) VALUES(1,1,1,1,NULL)");
            Assert.Equal(0L, sql.Execute("SELECT N FROM T").Rows[0][0]);
            sql.Execute("CONTRIBUTE INTO T (Id,MeanValue,N,LowValue,HighValue,Initial) VALUES(1,4,9,4,4,'one')");
            sql.Execute("CONTRIBUTE INTO T (Id,MeanValue,N,LowValue,HighValue,Initial) VALUES(1,NULL,NULL,-8,2,'two')");
        }
        using var reopened = new PersistentDatabase(_root);
        var query = new SqlExecutor(reopened);
        var row = query.Execute("""
            SELECT MeanValue, N, LowValue, HighValue, Initial,
                VALUE_AT(MeanValue,REVISION=>0) AS M,
                CONTRIBUTION_AT(MeanValue,REVISION=>1,AMENDMENT=>0) AS Original FROM T
            """).Rows[0];
        Assert.Equal(new object?[] { 2.5m, 1L, -8L, 4L, "one", 1m, 4L }, row.ItemArray);
        Assert.Equal(5L, query.Execute("SELECT SUM(MeanValue) FROM HISTORY(T,'MeanValue')").Rows[0][0]);
    }

    [Fact]
    public void RetypeRenameAndFailedMigrationKeepHistoricalSchemaAndAudit()
    {
        GoldSnapshotId pin;
        Gtri id;
        using (var db = new PersistentDatabase(_root))
        {
            var sql = new SqlExecutor(db);
            sql.Execute("CREATE TABLE T (Id BIGINT PRIMARY KEY, V TEXT NOT NULL, Other TEXT)");
            sql.Execute("INSERT INTO T (Id,V,Other) VALUES(1,'12','012')");
            sql.Execute("UPDATE T SET V='14' WHERE Id=1");
            id = db.Current.Find("T", "1")!.Value;
            pin = db.Current.Id;
            var sequence = db.DurableSequence;
            Assert.Throws<ArgumentException>(() => db.AlterColumn("T", "Other", new("Other", ValueKind.Int64)));
            Assert.Throws<InvalidOperationException>(() => db.AlterColumn("T", "V", new("V", ValueKind.Int64, "SUM", "9")));
            Assert.Equal(sequence, db.DurableSequence);
            db.AlterColumn("T", "V", new("Amount", ValueKind.Int64, "SUM"));
            Assert.Equal(26L, db.Current.Read(id, "Amount").Value);
            sql.Execute("CONTRIBUTE INTO T (Id,Amount) VALUES(1,7)");
        }
        using var reopened = new PersistentDatabase(_root);
        var query = new SqlExecutor(reopened);
        Assert.Equal("14", reopened.GetSnapshot(pin).Read(id, "V").Value);
        Assert.Equal(33L, reopened.Current.Read(id, "Amount").Value);
        Assert.Equal(12L, reopened.Current.ReadAt(id, "Amount", new(0)).Value);
        Assert.Equal("12", reopened.Inspect(new(0), default).Inputs.Single(i => i.Column == "V").Value);
        Assert.Equal(33L, query.Execute("SELECT SUM(Amount) FROM HISTORY(T,'Amount')").Rows[0][0]);
        var parameters = new Dictionary<string, object?> { ["p"] = pin };
        Assert.Equal("14", query.Execute("SELECT V FROM T AT SNAPSHOT @p", parameters).Rows[0][0]);
        Assert.Throws<SqlException>(() => query.Execute("SELECT Amount FROM T AT SNAPSHOT @p", parameters));
        parameters["now"] = reopened.Current.Id;
        Assert.Equal(1L, query.Execute("SELECT COUNT(*) FROM CHANGES(T,@p,@now)", parameters).Rows[0][0]);
    }

    [Fact]
    public void OverflowDuringRebuildLeavesPriorResolverWritable()
    {
        using (var db = new PersistentDatabase(_root))
        {
            db.CreateTable("T", ("V", ValueKind.Int64, Resolution.Max));
            var id = db.Insert("T", "k", ("V", long.MaxValue));
            db.Append(Input.Add(id, "V", 1));
            var before = db.Current;
            Assert.Throws<OverflowException>(() => db.AlterColumn("T", "V", new("V", ValueKind.Int64, "AVG")));
            Assert.Same(before, db.Current);
            db.Append(Input.Add(id, "V", 2));
        }
        using var reopened = new PersistentDatabase(_root);
        Assert.Equal(Resolution.Max, reopened.Current.Tables["T"].Columns["V"].Resolver);
        Assert.Equal(long.MaxValue, reopened.Current.Read(new(1), "V").Value);
    }

    [Fact]
    public void ValidatedAttemptCannotCrossSchemaPublicationAndRerunRetainsOwnership()
    {
        var batch = new Batch("Income", "Day");
        var target = new Gtri(1);
        Guid stale;
        using (var db = new PersistentDatabase(_root))
        {
            db.CreateTable("T", ("V", ValueKind.Int64, Resolution.Sum));
            db.Insert("T", "k", ("V", 10L));
            db.DefineScope(batch.Scope, new BatchTarget("T", "V", target));
            var first = db.StageBatch(batch, [new BatchInput("T", "source", "V", 20L, target)]);
            Assert.True(db.PromoteAttempt(first.Id).Success);
            stale = db.StageBatch(new Batch("Income", "Day"), [new BatchInput("T", "source", "V", 30L, target)]).Id;
            Assert.Equal(AttemptStatus.Validated, db.ValidateAttempt(stale).Status);
            Assert.Throws<InvalidOperationException>(() => db.AlterColumn("T", "V", new("Renamed", ValueKind.Int64)));
            db.AlterColumn("T", "V", new("V", ValueKind.Int64, "AVG"));
        }
        using (var db = new PersistentDatabase(_root))
        {
            Assert.False(db.PromoteAttempt(stale).Success);
            Assert.Equal(15m, db.Current.Read(target, "V").Value);
            var fresh = db.StageBatch(new Batch("Income", "Day"), [new BatchInput("T", "source", "V", 30L, target)]);
            Assert.True(db.PromoteAttempt(fresh.Id).Success);
        }
        using var final = new PersistentDatabase(_root);
        Assert.Equal(20m, final.Current.Read(target, "V").Value);
        Assert.Equal(2, final.Current.EffectiveHistory(target, "V").Count());
    }

    [Fact]
    public void HistoricalInputsAndCancellationGuardSchemaChanges()
    {
        using var db = new PersistentDatabase(_root);
        db.CreateTable("T", ("V", ValueKind.Text));
        var id = db.Insert("T", "k", ("V", "invalid"));
        db.Approve(db.StageAmendment(new(0), default, Input.Assign(id, "V", "5")), "approval");
        var old = db.Current;
        Assert.Throws<ArgumentException>(() => db.AlterColumn("T", "V", new("V", ValueKind.Int64)));
        Assert.Throws<OperationCanceledException>(() =>
            db.AlterColumn("T", "V", new("V", ValueKind.Text, "FIRST"), new CancellationToken(true)));
        Assert.Same(old, db.Current);
        Assert.Equal("5", db.Current.Read(id, "V").Value);
    }

    [Fact]
    public void LegacyResolverRenameRebindsHistoryEvenWhenGoldBytesAreIdentical()
    {
        GoldSnapshotId original;
        using (var db = new PersistentDatabase(_root))
        {
            db.CreateTable("T", ("Old", ValueKind.Int64));
            db.Insert("T", "k", ("Old", 42L));
            original = db.Current.Id;
            db.AlterColumn("T", "Old", new("Renamed", ValueKind.Int64));
        }
        using (var db = new PersistentDatabase(_root))
        {
            Assert.NotEqual(original, db.Current.SchemaVersion);
            Assert.Equal(42L, new SqlExecutor(db).Execute("SELECT Renamed FROM HISTORY(T,'Renamed')").Rows[0][0]);
            db.Approve(db.StageAmendment(new(0), default, Input.Assign(new(1), "Renamed", 43L)), "approval");
        }
        using var reopened = new PersistentDatabase(_root);
        Assert.Equal(42L, reopened.GetSnapshot(original).Read(new(1), "Old").Value);
        Assert.Equal(43L, reopened.Current.ReadAt(new(1), "Renamed", new(0)).Value);
    }

    [Theory]
    [InlineData(317)]
    [InlineData(912)]
    public void EveryAggregateMatchesIndependentOrderedFoldAfterEachCorrection(int seed)
    {
        string[] names = ["Sum", "Avg", "Count", "Min", "Max", "First", "Ordered"];
        var random = new Random(seed);
        var data = new SortedDictionary<(int Z, int Ordinal), long?>();
        Gtri id;
        using (var db = new PersistentDatabase(_root, registry: Registry(), persistCheckpoints: true))
        {
            db.CreateResolvedTable("T", names.Select(n => new ColumnDefinition(n, ValueKind.Int64,
                n, n == "Ordered" ? "2.0" : "1.0")).ToArray());
            id = db.Insert("T", "x");
            Assert.Equal(0L, db.Current.Read(id, "Count").Value);
            for (int z = 1; z <= 24; ++z)
            {
                data[(z, 0)] = z == 1 ? -500L : random.Next(-30, 31);
                data[(z, 2)] = z == 24 ? 500L : z % 5 == 0 ? null : random.Next(-30, 31);
                db.Append(names.SelectMany(n => new[] { Input.Add(id, n, data[(z, 2)], 2),
                    Input.Add(id, n, data[(z, 0)]) }).ToArray());
            }
        }
        for (int pass = 0; pass < 2; ++pass)
        {
            using var db = new PersistentDatabase(_root, registry: Registry(), persistCheckpoints: true);
            Check(db.Current, 24);
            for (int i = 0; i < 16; ++i)
            {
                var before = db.Current;
                int z = i switch { 0 => 1, 1 => 24, _ => random.Next(1, 25) };
                int ordinal = i % 2 * 2;
                bool remove = i % 4 < 2;
                long? value = i % 4 == 2 ? null : random.Next(-50, 51);
                var pending = db.StageAmendment(new(z), before.Accepted(new(z)).Amendment, names.Select(n =>
                    remove ? Input.Retract(id, n, ordinal) : Input.Add(id, n, value, ordinal)).ToArray());
                db.Approve(pending, "test");
                Check(before, 24);
                if (remove) data.Remove((z, ordinal)); else data[(z, ordinal)] = value;
                Check(db.Current, 24);
                Check(db.Current, random.Next(0, 24));
            }
            var d = db.Current.Diagnostics;
            long start = d.InputsApplied;
            db.Current.ReadAt(id, "Ordered", new(21));
            Assert.InRange(d.InputsApplied - start, 0, 2);
            Assert.True(d.CheckpointHits > 0);
        }

        void Check(GoldSnapshot pin, int z)
        {
            var values = data.Where(p => p.Key.Z <= z && p.Value.HasValue).Select(p => p.Value!.Value).ToArray();
            object?[] expected = [values.Length == 0 ? null : values.Sum(),
                values.Length == 0 ? null : (decimal)values.Sum() / values.Length, (long)values.Length,
                values.Length == 0 ? null : values.Min(), values.Length == 0 ? null : values.Max(),
                values.Length == 0 ? null : values[0], values.Length == 0 ? null :
                    values.Aggregate(0L, (state, input) => (state * 7 + input) % 1000003)];
            for (int i = 0; i < names.Length; ++i)
            {
                var actual = pin.ReadAt(id, names[i], new(z));
                Assert.Equal(expected[i], actual.Value);
                Assert.Equal(pin.Replay(id, names[i], new(z)), actual);
                if (z == 24) Assert.Equal(pin.Read(id, names[i]), actual);
            }
        }
    }
}
