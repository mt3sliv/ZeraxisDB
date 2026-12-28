using System.Collections.Immutable;
using System.Text;
using Zeraxis.Core;
using Zeraxis.Storage;

namespace Zeraxis.Engine;

// Explicit version-one wire primitives. Values are never CLR object graphs.
internal sealed class StateWriter(Stream stream) : BinaryWriter(stream, new UTF8Encoding(false, true))
{
    public void Text(string value)
    {
        if (value.Length > StateReader.MaxString) throw new InvalidDataException("String too long.");
        var bytes = StateReader.Utf8.GetBytes(value);
        if (bytes.Length > StateReader.MaxString) throw new InvalidDataException("String too long.");
        Write(bytes.Length);
        Write(bytes);
    }

    public void Optional(string? text)
    {
        Write(text != null);
        if (text != null) Text(text);
    }

    public void Identifier(Guid value) => Write(value.ToByteArray());
    public void MaybeId(Guid? id)
    {
        Write(id.HasValue);
        if (id.HasValue) Identifier(id.Value);
    }

    public void Scalar(object? value)
    {
        switch (value)
        {
            case null: Write((byte)0); break;
            case long n: Write((byte)1); Write(n); break;
            case string s: Write((byte)2); Text(s); break;
            default: throw new InvalidDataException("Unsupported scalar.");
        }
    }

    public void Count(int count)
    {
        if ((uint)count > StateReader.MaxCount) throw new InvalidDataException("Collection too large.");
        Write(count);
    }

    public void Items<T>(IReadOnlyCollection<T> items, Action<T> write)
    {
        Count(items.Count);
        foreach (var item in items) write(item);
    }

    public void RevisionData(Revision revision)
    {
        Write(revision.Id.Value);
        Write(revision.Amendment.Value);
        Write(revision.Parent?.Value ?? -1);
        Write(revision.Base.Value);
        Write((byte)revision.Status);
        Text(revision.Actor);
        Write(revision.Published?.Value ?? -1);
        MaybeId(revision.ExecutionId);
        Write(revision.Lifecycle != null);
        if (revision.Lifecycle is { } change)
        {
            Write(change.Record.Value);
            Text(change.Table);
            Text(change.Key);
            Write((byte)change.Action);
        }
        Items(revision.Inputs, input =>
        {
            Write(input.Record.Value);
            Text(input.Column);
            Write((byte)input.Operation);
            Scalar(input.Value);
            Write(input.Ordinal);
        });
    }

    public void Scope(BatchScope scope)
    {
        Text(scope.Name);
        Text(scope.BusinessKey);
    }

    public void Publication(BatchPublication publication)
    {
        Identifier(publication.ExecutionId);
        Write(publication.Snapshot.Value);
        MaybeId(publication.Supersedes);
        Write(publication.Stale);
        Items(publication.Dependencies, Identifier);
        Count(publication.Outputs.Count);
        foreach (var (key, item) in publication.Outputs)
        {
            Text(key.Table);
            Text(key.SourceKey);
            Text(key.Column);
            Text(key.ContributionKey);
            Write(item.Record.Value);
            Write(item.Revision.Value);
            Write(item.Ordinal);
            Text(item.Fingerprint);
            Write(item.Present);
            Optional(item.InitialKey);
        }
    }

    public void Execution(BatchExecution run)
    {
        var batch = run.Batch;
        Identifier(run.Id);
        Write(run.Number);
        Scope(batch.Scope);
        Identifier(batch.IdempotencyKey);
        Text(batch.PipelineVersion);
        Optional(batch.Watermark);
        Items(batch.InputSnapshots, id => Write(id.Value));
        Items(batch.InputRevisions, source => { Write(source.Revision.Value); Write(source.Amendment.Value); });
        Items(batch.Dependencies, Identifier);
        Write(run.Base.Value);
        Text(run.Author);
        Write(run.StagedAt.UtcTicks);
        Text(run.InputDigest);
        Text(run.OutputDigest);
        Write(run.SourceRows);
        Write(run.InputCount);
        Write((byte)run.Status);
        Items(run.Changes, RevisionData);
        Write(run.Added);
        Write(run.Updated);
        Write(run.Retracted);
        Write(run.ValidatedAt?.UtcTicks ?? -1);
        Optional(run.DecisionActor);
        Write(run.DecidedAt?.UtcTicks ?? -1);
        Optional(run.Diagnostic);
        Write(run.Result != null);
        if (run.Result is { } result)
        {
            Write(result.NewSnapshotId.Value);
            Identifier(result.ExecutionId!.Value);
            Write(result.Commit!.Value.Value);
        }
    }

    internal static Block Encode(BlockKey key, Action<StateWriter> encode)
    {
        using var ms = new MemoryStream();
        using var writer = new StateWriter(ms);
        encode(writer);
        if (ms.Length > DatabaseFiles.MaxBlock) throw new InvalidDataException("Block too large.");
        return new(key, ms.ToArray());
    }
}

internal sealed class StateReader(byte[] data) : BinaryReader(new MemoryStream(data, false))
{
    internal const int MaxString = 8 * 1024 * 1024, MaxCount = 1_000_000;
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    public static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("Invalid database structure.");
    }

    public void End() => Require(BaseStream.Position == BaseStream.Length);
    public bool Flag() => ReadByte() switch { 0 => false, 1 => true, _ => throw new InvalidDataException("Invalid flag.") };
    public int NonNegative()
    {
        int value = ReadInt32();
        Require(value >= 0);
        return value;
    }

    public int Count()
    {
        int count = NonNegative();
        Require(count <= MaxCount && count <= BaseStream.Length - BaseStream.Position);
        return count;
    }

    public string Text()
    {
        int length = ReadInt32();
        Require(length is >= 0 and <= MaxString && length <= BaseStream.Length - BaseStream.Position);
        return Utf8.GetString(ReadBytes(length));
    }

    public string? Optional() => Flag() ? Text() : null;
    public Guid Identifier()
    {
        Span<byte> bytes = stackalloc byte[16];
        BaseStream.ReadExactly(bytes);
        var value = new Guid(bytes);
        Require(value != Guid.Empty);
        return value;
    }

    public Guid? MaybeId() => Flag() ? Identifier() : null;
    public T Tag<T>() where T : struct, Enum
    {
        var value = (T)Enum.ToObject(typeof(T), ReadByte());
        Require(Enum.IsDefined(value));
        return value;
    }

    public object? Scalar() => ReadByte() switch
    {
        0 => null, 1 => ReadInt64(), 2 => Text(), _ => throw new InvalidDataException("Unknown scalar.")
    };

    public ImmutableArray<T> Items<T>(Func<T> read)
    {
        var items = ImmutableArray.CreateBuilder<T>();
        for (int n = Count(); n > 0; n--) items.Add(read());
        return items.ToImmutable();
    }

    public Revision RevisionData()
    {
        long z = ReadInt64();
        int w = NonNegative(), parent = ReadInt32();
        var before = GoldSnapshotId.From(ReadInt64());
        var decision = Tag<Decision>();
        string actor = Text();
        long published = ReadInt64();
        Require(z >= 0 && (w == 0 ? parent == -1 : parent >= 0 && parent < w) &&
            (decision == Decision.Approved ? published == checked(before.Value + 1) : published == -1));
        Guid? execution = MaybeId();
        RowChange? change = Flag() ? new(Gtri.From(ReadUInt64()), Text(), Text(), Tag<RowAction>()) : null;
        var inputs = Items(() => new Input(Gtri.From(ReadUInt64()), Text(), Tag<ContributionOperation>(), Scalar(), NonNegative()));
        return new(new(z), new(w), parent < 0 ? null : new(parent), inputs, before, decision, actor,
            published < 0 ? null : new(published), change, execution);
    }

    public BatchScope Scope() => new(Text(), Text());
    public BatchPublication Publication()
    {
        var execution = Identifier();
        var snapshot = GoldSnapshotId.From(ReadInt64());
        var previous = MaybeId();
        bool stale = Flag();
        var dependencies = Items(Identifier);
        var outputs = ImmutableDictionary.CreateBuilder<OutputKey, OwnedInput>();
        for (int i = Count(); i > 0; i--)
        {
            var key = new OutputKey(Text(), Text(), Text(), Text());
            outputs.Add(key, new(Gtri.From(ReadUInt64()), new(ReadInt64()), NonNegative(), Text(), Flag(), Optional()));
        }
        return new(execution, snapshot, previous, outputs.ToImmutable(), dependencies, stale);
    }

    private DateTimeOffset? Time()
    {
        long ticks = ReadInt64();
        return ticks == -1 ? null : new(ticks, TimeSpan.Zero);
    }

    public BatchExecution Execution()
    {
        var id = Identifier();
        int number = NonNegative();
        var scope = Scope();
        var batch = new Batch(scope.Name, scope.BusinessKey, Identifier())
        {
            PipelineVersion = Text(), Watermark = Optional(),
            InputSnapshots = Items(() => GoldSnapshotId.From(ReadInt64())),
            InputRevisions = Items(() => new RevisionInput(new(ReadInt64()), new(NonNegative()))),
            Dependencies = Items(Identifier)
        };
        var run = new BatchExecution(id, number, batch, GoldSnapshotId.From(ReadInt64()), Text(),
            new(ReadInt64(), TimeSpan.Zero), Text(), Text(), NonNegative(), NonNegative(), Tag<AttemptStatus>())
        {
            Changes = Items(RevisionData), Added = NonNegative(), Updated = NonNegative(), Retracted = NonNegative(),
            ValidatedAt = Time(), DecisionActor = Optional(), DecidedAt = Time(), Diagnostic = Optional(),
            Result = Flag() ? new PromotionResult(GoldSnapshotId.From(ReadInt64()), true, null)
                { ExecutionId = Identifier(), Commit = CommitId.From(ReadInt64()) } : null
        };
        Require((run.Status is AttemptStatus.Promoted or AttemptStatus.Replayed) == (run.Result != null));
        return run;
    }
}
