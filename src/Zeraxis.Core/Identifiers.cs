using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Zeraxis.Core;

/// <summary>
/// Globally unique Table Record Identifier (GTRI). Immutable, never reused, zero is invalid.
/// All records across all tables share this namespace within one database.
/// </summary>
public readonly record struct Gtri(ulong Value) : IComparable<Gtri>
{
    public static readonly Gtri Invalid = new(0);

    public bool IsValid => Value != 0;

    public static Gtri From(ulong value)
    {
        if (value == 0) throw new ArgumentException("Zero is not a valid GTRI", nameof(value));
        return new Gtri(value);
    }

    public int CompareTo(Gtri other) => Value.CompareTo(other.Value);

    public override string ToString() => $"GTRI[{Value}]";
}

/// <summary>
/// Stable column identity within a table (not mutable ordinal).
/// </summary>
public readonly record struct ColumnId(uint Value)
{
    public static readonly ColumnId Invalid = new(0);
    public bool IsValid => Value != 0;
    public static ColumnId From(uint value) => value == 0 ? throw new ArgumentException("Invalid ColumnId") : new(value);
}

/// <summary>
/// Logical revision identity (Z axis).
/// </summary>
public readonly record struct RevisionId(long Value)
{
    public static readonly RevisionId Invalid = new(-1);
    // Positive or zero for valid revisions; negative reserved.
}

/// <summary>
/// Amendment within a revision (W axis). W0 = original, W1+ = corrections.
/// </summary>
public readonly record struct Amendment(int Value)
{
    public static readonly Amendment Original = new(0);
    public bool IsOriginal => Value == 0;
}

/// <summary>
/// Commit / publication order, distinct from logical Z.
/// </summary>
public readonly record struct CommitId(long Value)
{
    public static readonly CommitId Invalid = new(-1);
    public static CommitId From(long value) => value < 0 ? throw new ArgumentException("Invalid CommitId") : new(value);
}

/// <summary>
/// Immutable gold snapshot identifier.
/// </summary>
public readonly record struct GoldSnapshotId(long Value)
{
    public static readonly GoldSnapshotId Invalid = new(-1);
    public static GoldSnapshotId From(long value) => value < 0 ? throw new ArgumentException("Invalid GoldSnapshotId") : new(value);
}

/// <summary>
/// Cell address in XY plane: record + column.
/// </summary>
public readonly record struct CellAddress(Gtri Record, ColumnId Column);

/// <summary>
/// Full history coordinate.
/// </summary>
public readonly record struct HistoryAddress(CellAddress Cell, RevisionId Revision, Amendment Amendment);
