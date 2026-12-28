using Zeraxis.Core;
using Zeraxis.Engine;
using Zeraxis.Sql;

namespace Zeraxis.Integration.Tests;

public sealed partial class RelationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("zeraxis-rel-").FullName;
    public void Dispose() => Directory.Delete(_root, true);
    private string Db => Path.Combine(_root, "db");
    internal const string Orders = """
        CREATE TABLE Customers(Id BIGINT PRIMARY KEY, Name TEXT, Lifetime BIGINT, OrderCount BIGINT);
        CREATE TABLE Orders(Id BIGINT PRIMARY KEY,
          Customer BIGINT NOT NULL CONSTRAINT Buyer REFERENCES Customers(Id),
          Amount BIGINT, Qty BIGINT, Total BIGINT DERIVED FROM (Amount * Qty) MATERIALIZED);
        ALTER TABLE Customers ALTER COLUMN Lifetime DERIVED FROM SUM(Orders.Total) VIA Buyer;
        ALTER TABLE Customers ALTER COLUMN OrderCount DERIVED FROM COUNT(Orders.Total) VIA Buyer;
        INSERT INTO Customers VALUES(1,'Ada'),(2,'Bea'),(3,'Cy');
        INSERT INTO Orders VALUES(10,1,250,1),(11,1,150,1);
        """;

    [Fact]
    public void CorrectMoveRetractDeleteAndExport()
    {
        var copy = Path.Combine(_root, "copy");
        GoldSnapshotId before, after;
        var a = new Gtri(1);
        var b = new Gtri(2);
        var order = new Gtri(4);
        using (var db = new PersistentDatabase(Db))
        {
            var sql = new SqlExecutor(db);
            sql.ExecuteScript(Orders);
            var old = db.Current;
            before = old.Id;
            Assert.Equal(400L, old.Read(a, "Lifetime").Value);
            Assert.Equal(0L, old.Read(b, "OrderCount").Value);
            Assert.Equal(a, old.Related(order, "Buyer")!.Record);
            Assert.Equal(new Gtri[] { order, new(5) }, old.Referencing(a, "Buyer"));
            Assert.Throws<SqlException>(() => sql.Execute("UPDATE Orders SET Total=0 WHERE FALSE"));
            Assert.Throws<ArgumentException>(() => db.Append(Input.Assign(a, "Lifetime", 0L)));
            Assert.Throws<ArgumentException>(() => db.DefineScope(new("x","y"), new BatchTarget("Orders","Total")));
            Assert.Throws<SqlException>(() => sql.Execute("DELETE FROM Customers WHERE Id=1"));
            Assert.Throws<SqlException>(() => sql.Execute("UPDATE Customers SET Id=4 WHERE Id=1"));
            Assert.Throws<SqlException>(() => sql.Execute("UPDATE Orders SET Customer=999"));
            Assert.Throws<SqlException>(() => sql.Execute("INSERT INTO Orders VALUES(55,NULL,1,1)"));
            Assert.Same(old, db.Current);
            var change = db.StageAmendment(new(3), default, Input.Assign(order,"Amount",275L));
            Assert.Equal(400L, db.Current.Read(a, "Lifetime").Value);
            after = db.Approve(change, "review");
            Assert.Equal(425L, db.Current.Read(a, "Lifetime").Value);
            Assert.Equal(400L, old.Read(a, "Lifetime").Value);
            Assert.Equal(3, db.Current.RefreshedValues);
            Assert.Equal(old.Provenance(b,"Lifetime"), db.Current.Provenance(b,"Lifetime"));
            Assert.Equal(275L, db.Current.ReadAt(a,"Lifetime",new(3)).Value);
            Assert.Equal(250L, old.ReadAt(a,"Lifetime",new(3)).Value);
            Assert.Empty(db.Current.EffectiveHistory(a,"Lifetime"));
            Assert.Empty(db.Current.EffectiveHistory(order,"Total"));
            Assert.Contains(db.Current.Lineage(a,"Lifetime"), x => x.Record == order && x.Column == "Total");
            db.RelocateGoldPages();
            db.SaveToDirectory(copy);
        }
        foreach (string path in new[]{Db, copy})
        {
            Assert.Equal(6, DatabaseRequirements.Inspect(path).MinimumPhase);
            using (var db = new PersistentDatabase(path))
            {
                var sql = new SqlExecutor(db);
                var diagnostics = db.Current.Diagnostics;
                long folds = diagnostics.FoldCount;
                Assert.Equal(425L, sql.Execute("SELECT Lifetime FROM Customers WHERE Id=1").Rows[0][0]);
                Assert.Equal(400L, db.GetSnapshot(before).Read(a,"Lifetime").Value);
                Assert.Equal(425L, db.GetSnapshot(after).Read(a,"Lifetime").Value);
                Assert.Equal(2L,sql.Execute("SELECT COUNT(*) FROM SYSTEM_LINKS").Rows[0][0]);
                Assert.Equal(3L,sql.Execute("SELECT COUNT(*) FROM SYSTEM_DERIVATIONS").Rows[0][0]);
                Assert.Equal(folds, diagnostics.FoldCount);
                sql.Execute("UPDATE Orders SET Customer=2 WHERE Id=10");
                Assert.Equal(150L, db.Current.Read(a,"Lifetime").Value);
                Assert.Equal(275L, db.Current.Read(b,"Lifetime").Value);
                Assert.Equal(a, db.Current.Related(order,"Buyer",new(4))!.Record);
                Assert.Equal(b, db.Current.Related(order,"Buyer")!.Record);
                Assert.Equal(425L, db.Current.ReadAt(a,"Lifetime",new(4)).Value);
                var amendment = db.StageAmendment(new(3),db.Current.Accepted(new(3)).Amendment,Input.Retract(order,"Amount"));
                db.Approve(amendment,"review");
                Assert.Equal(CellStatus.Null,db.Current.Read(b,"Lifetime").Status);
                Assert.Equal(0L,db.Current.Read(b,"OrderCount").Value);
                sql.Execute("DELETE FROM Orders WHERE Id=11");
                Assert.Empty(db.Current.Referencing(a,"Buyer"));
                db.Delete(a);
                var fresh = db.Insert("Customers","1",("Name","Different"));
                Assert.NotEqual(a,fresh);
                Assert.Empty(db.Current.Referencing(fresh,"Buyer"));
                Assert.Equal(a,db.GetSnapshot(before).Related(order,"Buyer")!.Record);
            }
            using var final = new PersistentDatabase(path);
            Assert.Equal(425L, final.GetSnapshot(after).Read(a,"Lifetime").Value);
            Assert.Equal(CellStatus.MissingRow, final.Current.Read(a,"Lifetime").Status);
            Assert.Equal(0L,final.Current.Read(b,"OrderCount").Value);
        }

    }

    [Fact]
    public void PolicySeparatesStatementGoldFromKnowledgeAndPinnedTarget()
    {
        GoldSnapshotId pin;
        using (var db = new PersistentDatabase(Db))
        {
            var sql = new SqlExecutor(db);
            sql.ExecuteScript("""
                CREATE TABLE P(Id BIGINT PRIMARY KEY, Price BIGINT);
                CREATE TABLE S(Id BIGINT PRIMARY KEY, AtSale BIGINT REFERENCES P(Id) RELATION RESOLVE PINNED,
                  InView BIGINT REFERENCES P(Id), NowId BIGINT REFERENCES P(Id) RELATION RESOLVE GOLD,
                  Frozen BIGINT DERIVED FROM LOOKUP(P.Price) VIA FK_S_AtSale,
                  CurrentPrice BIGINT DERIVED FROM LOOKUP(P.Price) VIA FK_S_NowId,
                  Floating BIGINT DERIVED FROM LOOKUP(P.Price) VIA FK_S_InView);
                INSERT INTO P VALUES (1,100);
                UPDATE P SET Price=120;
                INSERT INTO S VALUES(2,1,1,1);
                """);
            pin = db.Current.Id;
            sql.Execute("UPDATE P SET Price=175");
            db.Approve(db.StageAmendment(new(1), default,Input.Assign(new(1),"Price",125L)),"review");
        }
        using var disk = new PersistentDatabase(Db);
        var query = new SqlExecutor(disk);
        var row = query.Execute("""
            SELECT RELATED_VALUE(AtSale,'Price') AS fixed, RELATED_VALUE(InView,'Price') AS thenPrice,
            RELATED_VALUE(NowId,'Price') AS currentPrice FROM S AT SNAPSHOT @pin
            """, new Dictionary<string,object?> {["pin"]=pin}).Rows[0];
        Assert.Equal(new object[]{120L,120L,175L}, row.ItemArray);
        Assert.Equal(new object[]{120L,175L},query.Execute("SELECT Frozen,Floating FROM S").Rows[0].ItemArray);
        Assert.Equal(new object[]{120L,125L},query.Execute("SELECT Frozen,Floating FROM S AT REVISION 2").Rows[0].ItemArray);
        Assert.Equal(175L,query.Execute("SELECT CurrentPrice FROM S AT REVISION 2").Rows[0][0]);
        Assert.Throws<SqlException>(() => query.Execute("INSERT INTO S(Id,Frozen) SELECT Id,Price FROM P WHERE Id=999"));
        Assert.Equal(125L,disk.Current.Related(new(2),"FK_S_InView",new(2))!.Read("Price").Value);
    }

    [Fact]
    public void UniqueLinkAndGoldNavigationRespectIdentityAfterReuse()
    {
        GoldSnapshotId pin;
        using (var db = new PersistentDatabase(Db))
        {
            var sql = new SqlExecutor(db);
            sql.ExecuteScript("""
                CREATE TABLE P(Id INT PRIMARY KEY, Label TEXT);
                CREATE TABLE F(Id INT PRIMARY KEY, Owner INT UNIQUE REFERENCES P(Id) RELATION RESOLVE GOLD);
                INSERT INTO P VALUES(1,'original');
                INSERT INTO F VALUES(5,1);
                """);
            pin = db.Current.Id;
            Assert.Throws<SqlException>(() => sql.Execute("INSERT INTO F VALUES(6,1)"));
            sql.ExecuteScript("DELETE FROM F WHERE Id=5; DELETE FROM P WHERE Id=1; INSERT INTO P VALUES(1,'new');");
        }
        using var disk = new PersistentDatabase(Db);
        var old = disk.GetSnapshot(pin);
        Assert.Equal("original",old.Related(new(2),"FK_F_Owner")!.Read("Label").Value);
        Assert.Null(old.Related(new(2),"FK_F_Owner",gold:disk.Current));
        var row = new SqlExecutor(disk).Execute("""
            SELECT RELATED_VALUE(F.Owner,'Label') AS linked, P.Label AS matched
            FROM F AT SNAPSHOT @pin JOIN P ON F.Owner=P.Id
            """,new Dictionary<string,object?> {["pin"]=pin}).Rows[0];
        Assert.True(row.IsNull(0));
        Assert.Equal("new",row[1]);
    }

    [Fact]
    public void CompositeJunctionAndNullableUniqueTargets()
    {
        using (var db = new PersistentDatabase(Db))
        {
            var sql = new SqlExecutor(db);
            sql.ExecuteScript("""
                CREATE TABLE Users(Id BIGINT PRIMARY KEY, Email TEXT UNIQUE);
                CREATE TABLE Projects(Id BIGINT PRIMARY KEY, Tenant TEXT, Code BIGINT, UNIQUE(Tenant,Code));
                CREATE TABLE Membership(Id BIGINT PRIMARY KEY, Owner TEXT REFERENCES Users(Email),
                  Tenant TEXT, Code BIGINT, Role TEXT, CONSTRAINT Member UNIQUE(Owner,Tenant,Code),
                  CONSTRAINT Project FOREIGN KEY (Tenant,Code) REFERENCES Projects(Tenant,Code) ON DELETE RESTRICT);
                INSERT INTO Users VALUES(1,'a'),(2,'b');
                INSERT INTO Projects VALUES(1,'A',4),(2,'B',4);
                INSERT INTO Membership VALUES(1,'a','A',4,'lead'),(2,'b','A',4,'test'),(3,NULL,'B',NULL,'empty');
                """);
            Assert.Throws<SqlException>(() => sql.Execute("INSERT INTO Membership VALUES(4,'a','A',4,'again')"));
            Assert.Throws<SqlException>(() => sql.Execute("UPDATE Projects SET Tenant='B' WHERE Id=1"));
            Assert.Throws<SqlException>(() => sql.Execute("UPDATE Users SET Email='c' WHERE Id=1"));
            Assert.Throws<SqlException>(() => sql.Execute("UPDATE Membership SET Code=5 WHERE Id=1"));
            Assert.Throws<SqlException>(() => sql.Execute("CREATE TABLE Bad(Id INT PRIMARY KEY, V TEXT REFERENCES Projects(Tenant))"));
            Assert.Throws<SqlException>(() => sql.Execute("CREATE TABLE Bad(Id INT PRIMARY KEY, V TEXT REFERENCES Projects(Id))"));
        }
        using var reopened = new PersistentDatabase(Db);
        Assert.Equal(2,reopened.Current.Referencing(new(3),"Project").Length);
        Assert.Null(reopened.Current.Related(new(7),"Project"));
        Assert.Equal(4L,new SqlExecutor(reopened).Execute("SELECT COUNT(*) FROM SYSTEM_LINKS").Rows[0][0]);
    }
}
