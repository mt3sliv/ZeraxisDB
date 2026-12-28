using Zeraxis.Core;

namespace Zeraxis.Storage;

/// <summary>
/// v1 immutable snapshot manifest. Points to all roots needed for a consistent gold view.
/// Written atomically as the last step of a commit.
/// Old manifests are retained until no longer referenced by pinned readers or retention policy.
/// </summary>
public class Manifest
{
    public GoldSnapshotId Id { get; }
    public CommitId CommitId { get; }
    public GoldSnapshotId? ParentId { get; }
    public ulong CatalogRootPage { get; }
    public ulong GoldRootPage { get; } // root of gold page tree or list
    public ulong IndexRootPage { get; }
    public ulong ResolverStateRootPage { get; }
    public ulong ZIndexRootPage { get; } // for history lookup
    public ulong WIndexRootPage { get; }
    public ulong GtriDirectoryRootPage { get; }

    public Manifest(GoldSnapshotId id, CommitId commitId, GoldSnapshotId? parentId, ulong catalogRoot, ulong goldRoot, ulong indexRoot, ulong resolverRoot, ulong zIndexRoot, ulong wIndexRoot, ulong gtriDirRoot)
    {
        Id = id;
        CommitId = commitId;
        ParentId = parentId;
        CatalogRootPage = catalogRoot;
        GoldRootPage = goldRoot;
        IndexRootPage = indexRoot;
        ResolverStateRootPage = resolverRoot;
        ZIndexRootPage = zIndexRoot;
        WIndexRootPage = wIndexRoot;
        GtriDirectoryRootPage = gtriDirRoot;
    }

    // In real v1, this would be serialized to a binary page with checksum.
    // For prototype, we can use JSON or a simple binary writer.
    public byte[] ToBinary()
    {
        // Simple binary serialization for v1 manifest (expand with full spec later)
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);
        writer.Write(Id.Value);
        writer.Write(CommitId.Value);
        writer.Write(ParentId?.Value ?? -1);
        writer.Write(CatalogRootPage);
        writer.Write(GoldRootPage);
        writer.Write(IndexRootPage);
        writer.Write(ResolverStateRootPage);
        writer.Write(ZIndexRootPage);
        writer.Write(WIndexRootPage);
        writer.Write(GtriDirectoryRootPage);
        return ms.ToArray();
    }

    public static Manifest FromBinary(byte[] data)
    {
        using var ms = new MemoryStream(data);
        using var reader = new BinaryReader(ms);
        var id = GoldSnapshotId.From(reader.ReadInt64());
        var commit = CommitId.From(reader.ReadInt64());
        var parent = reader.ReadInt64();
        var catalog = reader.ReadUInt64();
        var gold = reader.ReadUInt64();
        var index = reader.ReadUInt64();
        var resolver = reader.ReadUInt64();
        var zIndex = reader.ReadUInt64();
        var wIndex = reader.ReadUInt64();
        var gtriDir = reader.ReadUInt64();

        return new Manifest(id, commit, parent < 0 ? null : GoldSnapshotId.From(parent), catalog, gold, index, resolver, zIndex, wIndex, gtriDir);
    }
}
