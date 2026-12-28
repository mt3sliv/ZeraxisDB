using System.Collections.Immutable;
using Zeraxis.Core;

namespace Zeraxis.Engine;

public partial class InMemoryEngine
{
    private InMemoryEngine? _reservationOwner;
    internal GoldSnapshot? TransactionBase { get; private set; }

    // Session-only DML branch. Immutable roots and audit entries are shared.
    // Allocate all identities from the real writer even for a later rollback.
    internal InMemoryEngine BeginWrites(GoldSnapshot basis) => OnBase(basis, () =>
    {
        var branch = new InMemoryEngine(_registry) { _reservationOwner = _reservationOwner ?? this, TransactionBase = TransactionBase ?? basis };
        branch._snapshots.Clear();
        branch._snapshots.AddRange(_snapshots);
        foreach (var pair in _audit) branch._audit.Add(pair.Key, pair.Value);
        return branch;
    });

    internal InMemoryEngine RestoreWrites(GoldSnapshot saved)
    {
        if (_reservationOwner == null || GetSnapshot(saved.Id) != saved)
            throw new InvalidOperationException("Invalid private snapshot.");
        var branch = new InMemoryEngine(_registry) { _reservationOwner = _reservationOwner, TransactionBase = TransactionBase };
        branch._snapshots.Clear();
        branch._snapshots.AddRange(_snapshots.Take(checked((int)saved.Id.Value + 1)));
        foreach (var pair in _audit)
            if (pair.Value.Published?.Value <= saved.Id.Value) branch._audit.Add(pair.Key, pair.Value);
        return branch;
    }

    internal GoldSnapshotId CommitWrites(GoldSnapshot basis, InMemoryEngine branch, string actor)
    {
        var end = branch.Current;
        if (end == basis) return basis.Id;
        return OnBase(basis, () =>
        {
            if (end.Tables != basis.Tables || branch.GetSnapshot(basis.Id) != basis)
                throw new InvalidOperationException("Incompatible transaction branch.");
            var revisions = end.Heads.Values.Skip(basis.Heads.Count)
                .Select(r => r with { Base = basis.Id, Published = null, Status = Decision.Pending })
                .ToImmutableArray();
            Install(Prepare(basis, revisions), revisions, actor);
            Persist();
            return Current.Id;
        });
    }
}
