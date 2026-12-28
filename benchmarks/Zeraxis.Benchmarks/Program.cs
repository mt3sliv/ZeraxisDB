using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Zeraxis.Core;
using Zeraxis.Engine;
using Zeraxis.Sql;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.WriteLine($"{RuntimeInformation.OSDescription} {RuntimeInformation.FrameworkDescription} {RuntimeInformation.ProcessArchitecture} CPUs={Environment.ProcessorCount}");
Console.WriteLine("operation samples ops/s p50_us p95_us p99_us bytes/op");
if (args.Contains("--relations"))
{
    var root = Directory.CreateTempSubdirectory("zeraxis-rel-bench-");
    try
    {
        using var db = new PersistentDatabase(root.FullName);
        var sql = new SqlExecutor(db);
        sql.ExecuteScript("""
            CREATE TABLE P(Id INT PRIMARY KEY, Total INT);
            CREATE TABLE F(Id INT PRIMARY KEY, Owner INT CONSTRAINT Buyer REFERENCES P(Id), Amount INT);
            ALTER TABLE P ALTER COLUMN Total DERIVED FROM SUM(F.Amount) VIA Buyer;
            """);
        var ids = Enumerable.Range(1, 16).Select(i => db.Insert("P", i.ToString())).ToArray();
        var rows = Enumerable.Range(0, 128).Select(i => db.Insert("F", i.ToString(),
            ("Owner", (long)(1+i%16)), ("Amount", 1L))).ToArray();
        long Size() => root.GetFiles().Sum(f => f.Length);
        foreach (int width in new[] {1,128})
        {
            long amount = 1;
            void Update()
            {
                amount++;
                db.Append(rows.Take(width).Select(id => Input.Assign(id, "Amount", amount)).ToArray());
                if (db.Current.RefreshedValues != Math.Min(width,16)) throw new InvalidDataException();
            }
            Update();
            long initial = Size();
            Measure($"publish{width}", 24, Update);
            Console.WriteLine($"storage={Size()} amplification={(double)(Size()-initial)/(24*width*8):F2} workingSet={Environment.WorkingSet}");
            var pin = db.Current;
            foreach (var id in ids)
                if (pin.Read(id,"Total") != pin.Recompute(id,"Total")) throw new InvalidDataException();
            Measure($"full{width}", 24, () => pin.Recompute(ids[0],"Total"));
            Measure($"read{width}", 10000, () => pin.Read(ids[0],"Total"));
        }
    }
    finally { root.Delete(true); }
    return;
}
foreach (int depth in new[] { 32, 256 })
foreach (bool persist in new[] { false, true })
{
    var root = Directory.CreateTempSubdirectory("zeraxis-bench-");
    try
    {
        Console.WriteLine($"depth={depth} persist={persist}");
        long Size() => root.GetFiles().Sum(f => f.Length);
        var ids = new Gtri[8];
        using (var db = new PersistentDatabase(root.FullName, persistCheckpoints: persist))
        {
            db.CreateTable("T", ("V", ValueKind.Int64, Resolution.Sum));
            for (int i = 0; i < ids.Length; i++) ids[i] = db.Insert("T", i.ToString());
            var inputs = ids.Select(id => Input.Add(id, "V", 1)).ToArray();
            for (int i = 0; i < 8; i++) db.Append(inputs);
            var initial = Size();
            Measure("append", depth - 8, () => db.Append(inputs));
            Console.WriteLine($"storage={Size()} amplification={(double)(Size()-initial)/((depth-8)*8*8):F2}");
        }
        void Open()
        {
            using var temp = new PersistentDatabase(root.FullName);
            if (!Equals(temp.Current.Read(ids[0],"V").Value, (long)depth)) throw new InvalidDataException();
        }
        Open();
        Measure("open", 12, Open);
        using var live = new PersistentDatabase(root.FullName, persistCheckpoints: persist);
        var sql = new SqlExecutor(live);
        var pin = live.Current;
        var z = new RevisionId(8+depth-2);
        if (pin.Replay(ids[0], "V", z) != pin.ReadAt(ids[0], "V", z)) throw new InvalidDataException();
        void Current()
        {
            if ((long)sql.Execute("SELECT SUM(V) FROM T").Rows[0][0] != 8L*depth) throw new InvalidDataException();
        }
        for (int i = 0; i < 20; i++) { Current(); pin.ReadAt(ids[0], "V", z); pin.Replay(ids[0], "V", z); }
        var before = pin.Diagnostics.FoldCount;
        Measure("sql", 500, Current);
        if (pin.Diagnostics.FoldCount != before) throw new InvalidDataException("Current scan folded history.");
        Measure("prefix", 1000, () => pin.ReadAt(ids[0], "V", z));
        Measure("full", 1000, () => pin.Replay(ids[0], "V", z));
        foreach (int width in new[] { 1, 8 })
        {
            long value = 10;
            void Correct()
            {
                var at = new RevisionId(8 + depth / 2);
                var edits = ids.Take(width).Select(id => Input.Add(id, "V", value)).ToArray();
                live.Approve(live.StageAmendment(at, live.Current.Accepted(at).Amendment, edits), "bench");
                value++;
            }
            Correct();
            Measure($"correct{width}", 20, Correct);
            foreach (var id in ids)
                if (live.Current.ReadAt(id, "V", z) != live.Current.Replay(id, "V", z)) throw new InvalidDataException();
        }
        Console.WriteLine($"loaded={live.RecoveryDiagnostics.PersistedPrefixesLoaded} applied={live.RecoveryDiagnostics.InputsApplied} finalBytes={Size()} workingSet={Environment.WorkingSet}");
    }
    finally { root.Delete(true); }
}

static void Measure(string name, int samples, Action action)
{
    var times = new double[samples];
    long start = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < samples; i++)
    {
        long then = Stopwatch.GetTimestamp();
        action();
        times[i] = Stopwatch.GetElapsedTime(then).TotalMicroseconds;
    }
    long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
    Array.Sort(times);
    double P(double p) => times[(int)Math.Ceiling(p*samples)-1];
    Console.WriteLine($"{name} {samples} {1e6/times.Average():F0} {P(.5):F2} {P(.95):F2} {P(.99):F2} {allocated/samples}");
}
