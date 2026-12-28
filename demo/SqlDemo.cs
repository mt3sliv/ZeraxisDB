using System.Data;
using Zeraxis.Core;
using Zeraxis.Engine;
using Zeraxis.Sql;

namespace Zeraxis.Demo;

internal sealed class SqlDemo(PersistentDatabase db, GoldSnapshotId before)
{
    private readonly SqlExecutor _sql = new(db, "demo");
    private readonly Dictionary<string, object?> _parameters = new() { ["previous"] = before };
    private static readonly Dictionary<string, string> Examples = new()
    {
        ["Compare snapshots"] = """
            SELECT a.CustomerId, a.Name, b.Balance AS Previous, a.Balance AS CurrentBalance,
                   a.Balance - b.Balance AS Difference, a.Absolute AS Latest
            FROM Customers AT SNAPSHOT GOLD AS a
            JOIN Customers AT SNAPSHOT @previous AS b ON a.SYSTEM_GTRI = b.SYSTEM_GTRI;
            """,
        ["Balance history"] = """
            SELECT SYSTEM_REVISION, SYSTEM_AMENDMENT, SYSTEM_OPERATION, Balance, SYSTEM_ACTOR
            FROM HISTORY(Customers, 'Balance') ORDER BY SYSTEM_REVISION, SYSTEM_AMENDMENT;
            """,
        ["At revision 1"] = """
            SELECT a.Balance AS BeforeCorrection, b.Balance AS Corrected
            FROM Customers AT REVISION 1 AS KNOWN AT SNAPSHOT @previous AS a
            JOIN Customers AT REVISION 1 AS b ON a.SYSTEM_GTRI = b.SYSTEM_GTRI;
            """,
        ["Batch approvals"] = "SELECT * FROM SYSTEM_BATCHES ORDER BY SYSTEM_SNAPSHOT;",
        ["Current customers"] = "SELECT SYSTEM_GTRI, * FROM Customers ORDER BY CustomerId;"
    };

    internal static GoldSnapshotId Seed(string folder)
    {
        using var store = new PersistentDatabase(folder);
        var sql = new SqlExecutor(store, "demo");
        sql.Execute("""
            CREATE TABLE Customers (CustomerId BIGINT PRIMARY KEY, Name VARCHAR(80) NOT NULL,
                Balance BIGINT RESOLVE SUM MATERIALIZED, Absolute BIGINT RESOLVE LATEST)
            """);
        sql.Execute("INSERT INTO Customers(CustomerId, Name, Balance, Absolute) VALUES(1,'Ada',100,100)");
        var id = store.Current.Find("Customers", "1")!.Value;
        store.DefineScope(new("Sales", "Monday"), new BatchTarget("Customers", "Balance", id),
            new BatchTarget("Customers", "Absolute", id));
        void Replace(long amount, long absolute, long expected)
        {
            sql.Execute("BEGIN BATCH 'Sales' FOR BUSINESS_DATE 'Monday' MODE REPLACE");
            sql.Execute("CONTRIBUTE INTO Customers(CustomerId,Balance,Absolute) VALUES(1,@n,@a) SOURCE KEY 'sale-1'",
                new Dictionary<string, object?> { ["n"] = amount, ["a"] = absolute });
            var attempt = sql.Execute("COMMIT BATCH").Rows[0]["SYSTEM_EXECUTION"];
            var args = new Dictionary<string, object?> { ["id"] = attempt };
            sql.Execute("VALIDATE ATTEMPT @id", args);
            if (store.GetGoldBalance(id) != expected) throw new InvalidOperationException("Unapproved SQL input visible.");
            sql.Execute("PROMOTE ATTEMPT @id TO GOLD", args);
        }

        Replace(20, 120, 100);
        sql.Execute("CONTRIBUTE INTO Customers(CustomerId,Balance) VALUES(1,30)");
        sql.Execute("UPDATE Customers SET Absolute=150 WHERE CustomerId=1");
        sql.Execute("CONTRIBUTE INTO Customers(CustomerId,Balance) VALUES(1,25)");
        sql.Execute("UPDATE Customers SET Absolute=175 WHERE CustomerId=1");
        var pin = store.Current.Id;
        Replace(25, 125, 175);
        return pin;
    }

    internal void Verify()
    {
        DataTable Query(string name) => _sql.Execute(Examples[name], _parameters);
        var comparison = Query("Compare snapshots").Rows[0];
        var history = Query("Balance history");
        var cutoff = Query("At revision 1").Rows[0];
        var id = db.Current.Find("Customers", "1")!.Value;
        if ((long)comparison["Previous"] != 175 || (long)comparison["CurrentBalance"] != 180 ||
            (long)comparison["Difference"] != 5 || (long)comparison["Latest"] != 175 ||
            db.GetGoldBalance(id, before) != 175 || db.GetGoldBalance(id) != 180 ||
            history.Rows.Count != 5 || (long)history.Rows[2]["Balance"] != 25 ||
            (long)cutoff[0] != 120 || (long)cutoff[1] != 125 ||
            Query("Batch approvals").Rows.Count != 2 || Query("Current customers").Rows.Count != 1)
            throw new InvalidOperationException("Reopened SQL results differ from the reference.");
    }

    internal void Show(string checks, string? renderDirectory = null)
    {
        using var form = new Form { Text = "ZeraxisDB • SQL on disk", Width = 1050, Height = 720, MinimumSize = new Size(640, 480) };
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var query = new TabPage("SQL workspace");
        var diagnostics = new TabPage("Engine checks");
        tabs.TabPages.AddRange([query, diagnostics]);
        form.Controls.Add(tabs);
        var selector = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
        var input = new TextBox { Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Both,
            Font = new Font("Consolas", 11), Dock = DockStyle.Top, Height = 165 };
        var run = new Button { Text = "Run statement   •   F5", Dock = DockStyle.Top, Height = 38 };
        var grid = new DataGridView { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, RowHeadersVisible = false, BackgroundColor = SystemColors.Window,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.DisplayedCells };
        var status = new Label { Dock = DockStyle.Bottom, Height = 44, Padding = new Padding(6) };
        var hint = new Label { Text = $"Temporary database • removed on close     |     @previous = snapshot {before.Value}",
            Dock = DockStyle.Top, Padding = new Padding(6), Height = 32 };
        query.Controls.AddRange([grid, status, run, input, selector, hint]);
        var report = new TextBox { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill,
            Font = new Font("Consolas", 11), Text = checks, ScrollBars = ScrollBars.Vertical };
        report.GotFocus += (_, _) => report.Select(0, 0);
        diagnostics.Controls.Add(report);
        void Execute()
        {
            grid.DataSource = null;
            try
            {
                var table = _sql.Execute(input.Text, _parameters);
                grid.DataSource = table;
                status.Text = $"{table.Rows.Count} result row(s)    |    Current snapshot {db.Current.Id.Value}";
            }
            catch (Exception ex) when (ex is SqlException or IOException)
            {
                status.Text = ex.Message;
            }
        }
        selector.Items.AddRange(Examples.Keys.Cast<object>().ToArray());
        selector.SelectedIndexChanged += (_, _) => input.Text = Examples[(string)selector.SelectedItem!].ReplaceLineEndings();
        selector.SelectedIndex = 0;
        run.Click += (_, _) => Execute();
        form.KeyPreview = true;
        form.KeyDown += (_, e) => { if (e.KeyCode == Keys.F5) Execute(); };
        Execute();
        if (renderDirectory == null)
        {
            Application.Run(form);
            return;
        }

        // Exercise the real bound controls without capturing any other window.
        Directory.CreateDirectory(renderDirectory);
        form.ShowInTaskbar = false;
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-10000, -10000);
        form.Show();
        Application.DoEvents();
        void Capture(string name)
        {
            Application.DoEvents();
            using var bitmap = new Bitmap(form.Width, form.Height);
            form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size));
            using var file = File.Open(Path.Combine(renderDirectory, name + ".png"), FileMode.CreateNew);
            bitmap.Save(file, System.Drawing.Imaging.ImageFormat.Png);
        }
        if (grid.Rows.Count != 1 || !Equals(grid.Rows[0].Cells["CurrentBalance"].Value, 180L))
            throw new InvalidOperationException("Initial grid did not bind.");
        Capture("query");
        input.Text = "SELECT BadColumn FROM Customers";
        run.PerformClick();
        if (grid.DataSource != null || string.IsNullOrWhiteSpace(status.Text))
            throw new InvalidOperationException("Query error was not displayed.");
        selector.SelectedIndex = 1;
        run.PerformClick();
        if (grid.Rows.Count != 5) throw new InvalidOperationException("History did not bind.");
        form.Size = new Size(800, 600);
        Capture("history");
        tabs.SelectedTab = diagnostics;
        Capture("checks");
        form.Close();
    }

    internal static int ConsoleSession(string[] args)
    {
        if (args.Length != 2) { Console.Error.WriteLine("Usage: --sql DIRECTORY"); return 2; }
        using var store = new PersistentDatabase(args[1]);
        var sql = new SqlExecutor(store, "cli");
        while (Console.ReadLine() is { } statement)
        {
            if (string.IsNullOrWhiteSpace(statement)) continue;
            try
            {
                var table = sql.Execute(statement);
                Console.WriteLine(string.Join("\t", table.Columns.Cast<DataColumn>().Select(c => c.ColumnName)));
                foreach (DataRow row in table.Rows)
                    Console.WriteLine(string.Join("\t", row.ItemArray.Select(x => x is DBNull ? "NULL" : x?.ToString())));
            }
            catch (SqlException ex) { Console.Error.WriteLine(ex.Message); return 1; }
        }
        return 0;
    }
}
