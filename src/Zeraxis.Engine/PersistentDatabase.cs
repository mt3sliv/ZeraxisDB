using System.Runtime.CompilerServices;
using Zeraxis.Core;
using Zeraxis.Resolvers;
using Zeraxis.Storage;

[assembly: InternalsVisibleTo("Zeraxis.Integration.Tests")]

namespace Zeraxis.Engine;

public sealed class PersistentDatabase : InMemoryEngine
{
    public PersistentDatabase(string directory, StorageOptions? options = null, ResolverRegistry? registry = null,
        bool persistCheckpoints = false)
        : this(directory, options, false, false, registry) { PersistCheckpoints = persistCheckpoints; }

    internal PersistentDatabase(string directory, StorageOptions? options, bool existingOnly, bool fallback, ResolverRegistry? registry = null)
        : base(registry ?? new ResolverRegistry())
    {
        Attach(directory, options, existingOnly, fallback);
    }

    public static PersistentDatabase OpenLastValid(string directory, ResolverRegistry? registry = null) => new(directory, null, true, true, registry);
    public bool IsReadOnly => ReadOnly;
    public string? RecoveryWarning => Files.Warning;
    public Guid DatabaseId => Files.Id;
    public StorageOptions Layout => Files.Options;
    public long DurableSequence => GetSequence();

    /// <summary>Publish new physical locations for live groups while retaining every prior root.</summary>
    public void RelocateGoldPages() => Relocate();
}

public partial class InMemoryEngine
{
    public bool PersistCheckpoints { get; private protected set; }
    private DatabaseFiles? _files;
    private bool _faulted;
    private GoldSnapshot? _written;
    private readonly Dictionary<(RevisionId, Amendment), Revision> _writtenAudit = new();
    private readonly Dictionary<Guid, BatchExecution> _writtenRuns = new();
    private protected bool ReadOnly { get; private set; }
    internal DatabaseFiles Files => _files ?? throw new InvalidOperationException("No durable store.");

    private void CheckOpen()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_faulted) throw new IOException("Storage outcome uncertain. Dispose and reopen before continuing.");
    }

    private void CheckWriter()
    {
        CheckOpen();
        if (ReadOnly) throw new InvalidOperationException("Read-only recovery view.");
    }

    private protected long GetSequence()
    {
        lock (_gate) { CheckOpen(); return Files.Sequence; }
    }

    private protected void Attach(string directory, StorageOptions? options, bool existingOnly, bool fallback)
    {
        _files = new DatabaseFiles(directory, options, existingOnly, readOnly: fallback);
        try
        {
            ReadOnly = fallback;
            _files.Recover(RestoreFrame, fallback);
            _highWater = _files.Reserved;
            _written = Current;
            foreach (var pair in _audit) _writtenAudit.Add(pair.Key, pair.Value);
            foreach (var pair in _executions) _writtenRuns.Add(pair.Key, pair.Value);
        }
        catch
        {
            _files.Dispose();
            throw;
        }
    }

    private Gtri NextGtri()
    {
        CheckWriter();
        if (_reservationOwner is { } owner)
        {
            lock (owner._gate) return owner.NextGtri();
        }
        var id = Gtri.From(checked(++_highWater));
        if (_files != null)
        {
            try { _files.Reserve(_highWater); }
            catch { _faulted = true; throw; }
        }
        return id;
    }

    // Called under the writer gate. No reader can acquire the tentative root until
    // the decision is flushed. If I/O fails, only already-pinned views remain usable.
    private void Persist(bool relocate = false)
    {
        if (_files == null) return;
        CheckWriter();
        try
        {
            var view = Current;
            _files.Commit(new(view.Id.Value, _lastColumn, _highWater,
                Capture(view, _written, _files.Options, relocate, false)), relocate);
            _written = view;
        }
        catch (Exception ex)
        {
            _faulted = true;
            throw new IOException("Commit interrupted. Reopen to determine the durable result.", ex);
        }
    }

    private protected void Relocate()
    {
        lock (_gate)
        {
            CheckWriter();
            _snapshots.Add(new GoldSnapshot(Current));
            Persist(true);
        }
    }

    public static PersistentDatabase LoadFromDirectory(string directory, ResolverRegistry? registry = null) => new(directory, null, true, false, registry);

    /// <summary>Export a separate database into a new or empty directory. Never replace another database.</summary>
    public void SaveToDirectory(string directory)
    {
        lock (_gate)
        {
            CheckOpen();
            using var copy = new DatabaseFiles(directory, _files?.Options, createOnly: true);
            copy.Recover(_ => throw new InvalidDataException("Expected an empty database."), false);
            copy.Reserve(_highWater);
            foreach (var view in _snapshots)
                copy.Commit(new(view.Id.Value, _lastColumn, _highWater,
                    Capture(view, view.Parent, copy.Options, false, true)), false);
            copy.CompleteExport();
        }
    }
}
