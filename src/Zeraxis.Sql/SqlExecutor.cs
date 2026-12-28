using System.Data;
using Zeraxis.Engine;

namespace Zeraxis.Sql;

/// <summary>One embedded SQL session. All statements use the supplied engine and its publication path.</summary>
public sealed class SqlExecutor
{
    private readonly InMemoryEngine _db;
    private readonly string _actor;
    private readonly object _session = new();
    private BatchBuffer? _batch;
    private InMemoryEngine? _branch;
    private GoldSnapshot? _base;
    private bool _failed;
    private readonly List<(string Name, GoldSnapshot View)> _points = [];
    private readonly Dictionary<string, Select> _views = new(StringComparer.OrdinalIgnoreCase);

    public SqlExecutor(InMemoryEngine db, string actor = "embedded")
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        _actor = actor;
    }

    public DataTable Execute(string sql, IReadOnlyDictionary<string, object?>? parameters = null)
        => Run(sql, parameters, false)[0];

    public IReadOnlyList<DataTable> ExecuteScript(string sql, IReadOnlyDictionary<string, object?>? parameters = null)
        => Run(sql, parameters, true);

    private DataTable[] Run(string sql, IReadOnlyDictionary<string, object?>? parameters, bool script)
    {
        lock (_session)
        {
            try
            {
                var parser = new SqlParser(sql);
                if (!script) return [ExecuteStatement(parser.Parse(), parameters)];
                var statements = parser.Script();
                return statements.Select(statement => ExecuteStatement(statement, parameters)).ToArray();
            }
            catch
            {
                // A bad row must never turn a replacement into a partial submission.
                if (_batch != null) _batch.Aborted = true;
                if (_branch != null) _failed = true;
                throw;
            }
        }
    }

    private DataTable ExecuteStatement(Statement statement, IReadOnlyDictionary<string, object?>? parameters)
    {
        var bindings = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (parameters != null)
            foreach (var (key, value) in parameters)
                if (!bindings.TryAdd(key.StartsWith('@') ? key[1..] : key, value))
                    throw new SqlException("Duplicate parameter", statement.Start);

        var engine = _branch ?? _db;
        var plan = new Plan(engine, engine.Current, bindings) { Views = _views };
        if (_failed && statement is not (Control { Kind: "TX_ROLLBACK" } or Savepoint { Action: "RESTORE" }))
            throw new SqlException("Transaction failed. Use ROLLBACK", statement.Start);
        if (_branch != null && statement is not (Select or Write or Savepoint or Control { Kind: "TX_COMMIT" or "TX_ROLLBACK" }))
            throw new SqlException("Transaction accepts queries and row writes only", statement.Start);
        if (_batch?.Aborted == true && statement is not Control { Kind: "ROLLBACK" })
            throw new SqlException("Failed batch. Use ROLLBACK BATCH", statement.Start);
        if (_batch != null && statement is not (Select or Write { Kind: "CONTRIBUTE" }
                or Control { Kind: "COMMIT" or "ROLLBACK" }))
            throw new SqlException("Complete the open batch before other writes", statement.Start);
        try
        {
            if (statement is TemporaryView temp)
            {
                var name = temp.Name.Value;
                if (temp.Body == null)
                {
                    if (!_views.Remove(name)) throw new SqlException("No such temporary view", temp.Name);
                    return plan.Receipt("DROPPED");
                }
                if (_views.ContainsKey(name) || name.StartsWith("SYSTEM_", StringComparison.OrdinalIgnoreCase)
                    || engine.Current.Tables.Keys.Contains(name, StringComparer.OrdinalIgnoreCase))
                    throw new SqlException("Reserved or duplicate view", temp.Name);
                plan.Describe(temp.Body);
                _views.Add(name, temp.Body);
                return plan.Receipt("CREATED");
            }
            if (statement is Savepoint point)
            {
                if (_branch == null) throw new SqlException("SAVEPOINT requires BEGIN", point.Start);
                if (point.Action == "SAVEPOINT") _points.Add((point.Name.Value, _branch.Current));
                else
                {
                    int index = _points.FindLastIndex(p => StringComparer.OrdinalIgnoreCase.Equals(p.Name, point.Name.Value));
                    if (index < 0) throw new SqlException("Unknown savepoint", point.Name);
                    if (point.Action == "RESTORE")
                    {
                        var restored = _branch.RestoreWrites(_points[index].View);
                        _branch.Dispose();
                        _branch = restored;
                        _failed = false;
                        index++;
                    }
                    _points.RemoveRange(index, _points.Count - index);
                }
                return plan.Receipt(point.Action, snapshot: _base!.Id);
            }
            if (statement is Create createTable && _views.ContainsKey(createTable.Table.Value))
                throw new SqlException("Name already used by a temporary view", createTable.Table);
            if (statement is Control tx && tx.Kind.StartsWith("TX_", StringComparison.Ordinal))
            {
                if (tx.Kind == "TX_BEGIN")
                {
                    _base = _db.Current;
                    _branch = _db.BeginWrites(_base);
                    return plan.Receipt("BEGIN", snapshot: _base.Id);
                }
                if (_branch == null) throw new SqlException("No active transaction", tx.Start);
                var receiptId = tx.Kind == "TX_COMMIT" ? _db.CommitWrites(_base!, _branch, _actor) : _base!.Id;
                _branch.Dispose();
                _branch = null;
                _points.Clear();
                _base = null;
                _failed = false;
                return plan.Receipt(tx.Kind[3..], snapshot: receiptId);
            }
            var result = statement switch
            {
                Select query => plan.Query(query),
                Create create => plan.CreateTable(create),
                Alter alter => plan.AlterTable(alter),
                ChangeRules rules => plan.ApplyRules(rules),
                Write write => plan.Mutate(write, _batch, _actor),
                Control control => plan.Command(control, ref _batch, _actor),
                _ => throw new SqlException("Unsupported statement", statement.Start)
            };
            if (_branch != null && statement is Write)
            {
                result.Rows[0]["STATUS"] = "PENDING";
                result.Rows[0]["SYSTEM_SNAPSHOT"] = DBNull.Value;
            }
            return result;
        }
        catch (Exception ex) when (ex is InvalidCastException or NotSupportedException or ArgumentException or InvalidOperationException or ArithmeticException
            or FormatException or KeyNotFoundException)
        {
            string message = ex switch
            {
                OverflowException => "Numeric overflow",
                DivideByZeroException => "Division by zero",
                KeyNotFoundException => "Unknown key or execution ID",
                ArgumentException when ex.Message.Contains("same key", StringComparison.OrdinalIgnoreCase)
                    => "Duplicate key",
                _ => ex.Message
            };
            throw new SqlException(message, statement.Start, ex);
        }
    }
}
