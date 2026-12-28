using Zeraxis.Core;
using Zeraxis.Engine;
using Zeraxis.Sql;

namespace Zeraxis.Integration.Tests;

public sealed partial class RelationTests
{
    [Fact]
    public void BusinessTimeUsesHalfOpenIntervalsAndKnowledge()
    {
        GoldSnapshotId old;
        using (var db = new PersistentDatabase(Db))
        {
            var sql = new SqlExecutor(db);
            sql.ExecuteScript("""
                CREATE TABLE Prices(Id INT PRIMARY KEY, Product TEXT, Starts INT, Ends INT, Rate INT);
                CREATE TABLE Bill(Id INT PRIMARY KEY, Product TEXT NOT NULL REFERENCES Prices(Product)
                    RELATION RESOLVE BUSINESS_TIME(AtDay,Starts,Ends), AtDay INT NOT NULL,
                    Charge INT DERIVED FROM LOOKUP(Prices.Rate));
                CREATE TABLE OptionalBill(Id INT PRIMARY KEY, Product TEXT REFERENCES Prices(Product)
                    RELATION RESOLVE BUSINESS_TIME(AtDay,Starts,Ends), AtDay INT);
                INSERT INTO Prices VALUES(1,'A',10,20,7),(2,'A',20,NULL,9);
                INSERT INTO Bill VALUES(1,'A',19),(2,'A',20);
                INSERT INTO OptionalBill VALUES(1,'A',9);
                """);
            old = db.Current.Id;
            Assert.Throws<SqlException>(() => sql.Execute("INSERT INTO Prices VALUES(3,'A',19,21,11)"));
            Assert.Throws<SqlException>(() => sql.Execute("INSERT INTO Prices VALUES(3,'B',3,3,11)"));
            Assert.Throws<SqlException>(() => sql.Execute("INSERT INTO Bill VALUES(3,'A',9)"));
            Assert.Throws<SqlException>(() => sql.Execute("UPDATE Prices SET Ends=18 WHERE Id=1"));
            Assert.Equal(old, db.Current.Id);
            db.Approve(db.StageAmendment(new(0),default,Input.Assign(new(1),"Rate",8L)), "review");
        }
        using var disk = new PersistentDatabase(Db);
        var query = new SqlExecutor(disk);
        var values = query.Execute("SELECT Charge, RELATED_VALUE(Product,'Rate') FROM Bill ORDER BY Id");
        Assert.Equal(new object[]{8L,8L}, values.Rows[0].ItemArray);
        Assert.Equal(new object[]{9L,9L}, values.Rows[1].ItemArray);
        Assert.Equal(7L, disk.GetSnapshot(old).Read(new(3),"Charge").Value);
        Assert.Contains(disk.Current.Lineage(new(3),"Charge"), edge => edge.Record == new Gtri(1) && edge.Column == "Ends");
        Assert.Null(disk.Current.Related(new(5),"FK_OptionalBill_Product"));
        query.Execute("UPDATE Bill SET AtDay=21 WHERE Id=1");
        Assert.Equal(9L,disk.Current.Read(new(3),"Charge").Value);
        query.Execute("UPDATE OptionalBill SET AtDay=15");
        Assert.Throws<SqlException>(() => query.Execute("DELETE FROM Prices WHERE Id=1"));
        query.Execute("UPDATE OptionalBill SET AtDay=NULL");
        query.Execute("DELETE FROM Prices WHERE Id=1");
    }

    [Fact]
    public void ReusedKeyCannotCaptureRetractedLink()
    {
        GoldSnapshotId original;
        using (var db = new PersistentDatabase(Db))
        {
            var sql = new SqlExecutor(db);
            sql.ExecuteScript("""
                CREATE TABLE P(Id BIGINT PRIMARY KEY, N TEXT);
                CREATE TABLE F(Id BIGINT PRIMARY KEY, Ref BIGINT REFERENCES P(Id));
                INSERT INTO P VALUES(1,'old'),(2,'other');
                INSERT INTO F VALUES(5,1);
                """);
            original = db.Current.Id;
            sql.ExecuteScript("""
                UPDATE F SET Ref=2;
                DELETE FROM P WHERE Id=1;
                INSERT INTO P VALUES(1,'replacement');
                """);
        }
        using var disk = new PersistentDatabase(Db);
        var current = disk.Current;
        var candidate = disk.StageAmendment(new(3), default, Input.Retract(new(3),"Ref"));
        Assert.Throws<InvalidOperationException>(() => disk.Approve(candidate,"bad"));
        Assert.Same(current,disk.Current);
        Assert.Equal(new Gtri(1),disk.GetSnapshot(original).Related(new(3),"FK_F_Ref")!.Record);
        Assert.Equal(new Gtri(1),current.Related(new(3),"FK_F_Ref",new(2))!.Record);
        Assert.Equal(new Gtri(2),current.Related(new(3),"FK_F_Ref")!.Record);
    }

    [Fact]
    public void CycleOverflowInvalidDefinitionsAndVersionedChanges()
    {
        GoldSnapshotId first;
        using (var db = new PersistentDatabase(Db))
        {
            var sql = new SqlExecutor(db);
            sql.ExecuteScript(Orders);
            first = db.Current.Id;
            Assert.Throws<SqlException>(() => sql.Execute("ALTER TABLE Orders ALTER COLUMN Total DERIVED FROM LOOKUP(Customers.Lifetime) VIA Buyer"));
            Assert.Throws<SqlException>(() => sql.Execute("ALTER TABLE Orders ALTER COLUMN Total DERIVED FROM (Amount + Customer) VERSION 1"));
            Assert.Throws<SqlException>(() => sql.Execute("ALTER TABLE Orders ALTER COLUMN Total DERIVED FROM SUM(Customers.Lifetime) VIA Buyer"));
            Assert.Throws<SqlException>(() => sql.Execute("UPDATE Orders SET Qty=9223372036854775807 WHERE Id=10"));
            Assert.Throws<SqlException>(() => sql.Execute("UPDATE Orders SET Amount=9223372036854775807 WHERE Id=10"));
            Assert.Equal(first,db.Current.Id);
            sql.Execute("ALTER TABLE Orders ALTER COLUMN Total DERIVED FROM (Amount + Qty) VERSION 2");
            sql.Execute("ALTER TABLE Orders RENAME COLUMN Amount TO Net");
            sql.Execute("ALTER TABLE Orders RENAME COLUMN Customer TO CustomerId");
            Assert.Equal(402L,db.Current.Read(new(1),"Lifetime").Value);
        }
        using var reopened = new PersistentDatabase(Db);
        Assert.Equal(400L,reopened.GetSnapshot(first).Read(new(1),"Lifetime").Value);
        Assert.Equal(402L,reopened.Current.Read(new(1),"Lifetime").Value);
        Assert.Equal(2,reopened.Current.Provenance(new(4),"Total")!.Version);
        Assert.Equal(1,reopened.GetSnapshot(first).Provenance(new(4),"Total")!.Version);
        Assert.Equal("CustomerId",reopened.Current.ForeignKeys.Single().Columns.Single());
        Assert.Equal("Net",reopened.Current.Derivations.Single(d=>d.Column=="Total").Input);
    }

    [Fact]
    public void NativeBatchBindsTheWholeCandidateAndSurfacesStaleInputs()
    {
        Guid validated;
        var scope = new BatchScope("import","day");
        var report = new BatchScope("report","day");
        BatchInput[] Rows(long parent) => [
            new("AChild","c","Parent",parent,NewKey:"100"),
            new("AChild","c","N",5L,NewKey:"100"),
            new("ZParent","p","Label","hi",NewKey:"1")];
        using (var db = new PersistentDatabase(Db))
        {
            var sql = new SqlExecutor(db);
            sql.ExecuteScript("""
                CREATE TABLE ZParent(Id BIGINT PRIMARY KEY, Label TEXT, Total BIGINT);
                CREATE TABLE AChild(Id BIGINT PRIMARY KEY, Parent BIGINT NOT NULL REFERENCES ZParent(Id),
                    N BIGINT, Extra BIGINT, Amount BIGINT DERIVED FROM (N + Extra));
                ALTER TABLE ZParent ALTER COLUMN Total DERIVED FROM SUM(AChild.Amount);
                """);
            db.DefineScope(scope,new BatchTarget("AChild","Parent"),new BatchTarget("AChild","N"),new BatchTarget("ZParent","Label"));
            var before = db.Current;
            var bad = db.StageBatch(new("import","day"),Rows(9));
            Assert.False(db.PromoteAttempt(bad.Id).Success);
            Assert.Same(before,db.Current);
            Assert.Empty(db.Current.Relationships);
            validated = db.StageBatch(new("import","day"),Rows(1)).Id;
            Assert.Equal(AttemptStatus.Validated,db.ValidateAttempt(validated).Status);
        }
        Gtri parentId, child;
        GoldSnapshotId pinned;
        using (var db = new PersistentDatabase(Db))
        {
            Assert.True(db.PromoteAttempt(validated).Success);
            parentId = db.Current.Find("ZParent","1")!.Value;
            child = db.Current.Find("AChild","100")!.Value;
            Assert.Equal(parentId,db.Current.Related(child,"FK_AChild_Parent")!.Record);
            db.DefineScope(report,new BatchTarget("AChild","Extra",child));
            var batch = new Batch("report","day"){Dependencies=[validated]};
            Assert.True(db.PromoteAttempt(db.StageBatch(batch,[new("AChild","e","Extra",10L,child)]).Id).Success);
            pinned = db.Current.Id;
            Assert.Equal(15L,db.Current.Read(parentId,"Total").Value);
            Assert.False(db.Current.IsStale(parentId,"Total"));
            var next = Rows(1);
            next[1] = next[1] with { Value=8L };
            Assert.True(db.PromoteAttempt(db.StageBatch(new("import","day"),next).Id).Success);
            Assert.True(db.Current.IsStale(parentId,"Total"));
        }
        using var reopened = new PersistentDatabase(Db);
        Assert.False(reopened.GetSnapshot(pinned).IsStale(parentId,"Total"));
        Assert.True(reopened.Current.IsStale(parentId,"Total"));
        Assert.Equal(18L,reopened.Current.Read(parentId,"Total").Value);
        var q = new SqlExecutor(reopened);
        Assert.True((bool)q.Execute("SELECT Stale FROM SYSTEM_DERIVED_VALUES WHERE COLUMN_NAME='Total'").Rows[0][0]);
        Assert.Equal(2L,q.Execute("SELECT COUNT(*) FROM SYSTEM_DEPENDENCIES WHERE COLUMN_NAME='Total'").Rows[0][0]);
        var refresh = new Batch("report","day"){Dependencies=[reopened.Current.Batches[scope].ExecutionId]};
        Assert.True(reopened.PromoteAttempt(reopened.StageBatch(refresh,[new("AChild","e","Extra",11L,child)]).Id).Success);
        Assert.False(reopened.Current.IsStale(parentId,"Total"));
        Assert.Equal(19L,reopened.Current.Read(parentId,"Total").Value);
    }
}
