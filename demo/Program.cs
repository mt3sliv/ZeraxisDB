using Zeraxis.Core;
using Zeraxis.Engine;

namespace Zeraxis.Demo;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--inspect", var path])
        {
            var info = DatabaseRequirements.Inspect(path);
            Console.WriteLine($"Reader phase {info.MinimumPhase}, checkpoint extension required: {info.UsesCheckpoints}, extended rules: {info.ExtendedRules}");
            foreach (var resolver in info.CustomResolvers)
                Console.WriteLine($"{resolver.Name} {resolver.Version}, codec required: {resolver.CheckpointCodec}");
            return 0;
        }
        if (args.Length > 0 && args[0] == "--sql") return SqlDemo.ConsoleSession(args);
        string result = RunExample();
        var folder = Directory.CreateTempSubdirectory("zeraxis-sql-");
        try
        {
            var before = SqlDemo.Seed(folder.FullName);
            using var db = InMemoryEngine.LoadFromDirectory(folder.FullName);
            var demo = new SqlDemo(db, before);
            demo.Verify();
            if (!args.Contains("--verify"))
            {
                ApplicationConfiguration.Initialize();
                if (args is ["--verify-ui", var directory]) demo.Show(result, directory);
                else demo.Show(result);
            }
            return 0;
        }
        finally
        {
            folder.Delete(true);
        }
    }
    private static string RunExample()
    {
        using var db = new InMemoryEngine();
        db.CreateTable("Customers", ("Name", ValueKind.Text, Resolution.Latest),
            ("Balance", ValueKind.Int64, Resolution.Sum), ("Absolute", ValueKind.Int64, Resolution.Latest));
        var id = db.Insert("Customers", "C1", ("Name", "Ada"), ("Balance", 100L), ("Absolute", 100L));
        var z = db.Append(Input.Add(id, "Balance", 20), Input.Assign(id, "Absolute", 120L));
        db.Append(Input.Add(id, "Balance", 30), Input.Assign(id, "Absolute", 150L));
        db.Append(Input.Add(id, "Balance", 25), Input.Assign(id, "Absolute", 175L));
        var s1 = db.Current;
        var candidate = db.StageAmendment(z, Amendment.Original,
            Input.Add(id, "Balance", 25), Input.Assign(id, "Absolute", 125L));
        var staged = db.GetGoldBalance(id);
        db.Approve(candidate, "demo");
        var s2 = db.Current;
        var old = s1.ReadAt(id, "Balance", z).Value;
        var corrected = s2.ReadAt(id, "Balance", z).Value;
        var latest = s2.Read(id, "Absolute").Value;
        if (staged != 175 || db.GetGoldBalance(id, s1.Id) != 175 || db.GetGoldBalance(id) != 180 ||
            !Equals(old, 120L) || !Equals(corrected, 125L) || !Equals(latest, 175L))
            throw new InvalidOperationException("Phase 1 example failed.");
        string etl = RunReplacement();
        string disk = VerifyPersistence(db, id, s1.Id);
        return string.Join(Environment.NewLine,
            $"{db.GetGoldName(id)}   {id}   •   In-memory database", "",
            $"Z{z.Value} original input      {s1.Accepted(z).Inputs[0].Value}",
            $"W1 replacement         {s2.Accepted(z).Inputs[0].Value}",
            $"SUM while staged       {staged}", "",
            "                       Pinned     Approved",
            $"SUM at Z1              {old}        {corrected}",
            $"SUM current            {db.GetGoldBalance(id, s1.Id)}        {db.GetGoldBalance(id)}",
            $"LATEST current         {s1.Read(id, "Absolute").Value}        {latest}", "", etl, "", disk);
    }

    private static string RunReplacement()
    {
        using var db = new InMemoryEngine();
        db.CreateTable("Accounts", ("Balance", ValueKind.Int64, Resolution.Sum));
        var id = db.Insert("Accounts", "A", ("Balance", 100L));
        var first = new Batch("Sales", "Monday");
        var later = new Batch("Sales", "Tuesday");
        var target = new BatchTarget("Accounts", "Balance", id);
        db.DefineScope(first.Scope, target);
        db.DefineScope(later.Scope, target);
        BatchInput Sale(string key, long amount) => new("Accounts", key, "Balance", amount, id);
        PromotionResult Run(Batch batch, params BatchInput[] inputs)
        {
            var attempt = db.StageBatch(batch, inputs, "demo");
            var result = db.PromoteAttempt(attempt.Id, "reviewer");
            if (!result.Success) throw new InvalidOperationException(result.Message);
            return result;
        }

        Run(first, Sale("a", 20), Sale("b", 30));
        Run(later, Sale("c", 25));
        var pin = db.Current;
        var rerun = new Batch("Sales", "Monday");
        var result = Run(rerun, Sale("a", 25), Sale("d", 5));
        var audit = db.GetAttempt(result.ExecutionId!.Value);
        var retry = Run(rerun, Sale("d", 5), Sale("a", 25));
        if (db.GetGoldBalance(id, pin.Id) != 175 || db.GetGoldBalance(id) != 155 ||
            (audit.Added, audit.Updated, audit.Retracted) != (1, 1, 1) ||
            retry != result || db.Current.Id != result.NewSnapshotId)
            throw new InvalidOperationException("Phase 2 replacement failed.");

        return string.Join(Environment.NewLine,
            "ETL • Monday replacement with Tuesday retained",
            $"Added {audit.Added}   Changed {audit.Updated}   Retracted {audit.Retracted}",
            $"Before {db.GetGoldBalance(id, pin.Id)}   After {db.GetGoldBalance(id)}",
            $"Retry returned snapshot {retry.NewSnapshotId.Value} without a new publication.");
    }

    private static string VerifyPersistence(InMemoryEngine source, Gtri id, GoldSnapshotId pin)
    {
        var folder = Directory.CreateTempSubdirectory("zeraxis-demo-");
        try
        {
            source.SaveToDirectory(folder.FullName);
            using (var writer = InMemoryEngine.LoadFromDirectory(folder.FullName))
                writer.Append(Input.Add(id, "Balance", 1));
            using var reopened = InMemoryEngine.LoadFromDirectory(folder.FullName);
            long? old = reopened.GetGoldBalance(id, pin);
            long? current = reopened.GetGoldBalance(id);
            if (old != 175 || current != 181 || reopened.Current.Diagnostics.FoldCount != 0)
                throw new InvalidOperationException("Durable reopen failed.");
            return $"Disk • temporary database reopened twice. Pinned {old}, current {current}.";
        }
        finally
        {
            folder.Delete(true);
        }
    }
}
