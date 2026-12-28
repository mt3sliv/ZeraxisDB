using Zeraxis.Storage;

namespace Zeraxis.Engine;

public sealed record CustomRequirement(string Name, string Version, string Options, bool CheckpointCodec);
public sealed record DatabaseRequirements(int MinimumPhase, bool UsesCheckpoints, bool ExtendedRules,
    IReadOnlyList<CustomRequirement> CustomResolvers)
{
    /// <summary>Read checksummed manifests without executing any registered resolver.
    /// Requires exclusive access. This is a compatibility inventory, not logical recovery.</summary>
    public static DatabaseRequirements Inspect(string directory)
    {
        using var files = new DatabaseFiles(directory, null, existingOnly: true, readOnly: true);
        var custom = new Dictionary<(string, string), CustomRequirement>();
        bool checkpoints = false, extended = false;
        int phase = 3;
        files.Recover(frame =>
        {
            foreach (var (key, bytes) in frame.Blocks)
            {
                using var r = new StateReader(bytes);
                switch (key.Type)
                {
                    case Section.RelationCatalog:
                    case Section.RelationData:
                        phase = 6;
                        break;
                    case Section.TableRules:
                        phase = Math.Max(phase, 4);
                        byte ruleVersion = r.ReadByte();
                        StateReader.Require(ruleVersion is 1 or 2);
                        extended |= ruleVersion == 2;
                        break;
                    case Section.SchemaChange: phase = Math.Max(phase, 5); break;
                    case Section.Checkpoint:
                        checkpoints = true;
                        StateReader.Require(r.ReadByte() == 1 && r.ReadInt64() == frame.Snapshot);
                        var id = (r.Text(), r.Text());
                        if (custom.TryGetValue(id, out var entry)) custom[id] = entry with { CheckpointCodec = true };
                        break;
                    case Section.Catalog:
                        for (int n = r.Count(); n > 0; n--)
                        {
                            r.Text();
                            for (int i = r.Count(); i > 0; i--)
                            {
                                r.ReadUInt32();
                                r.Text();
                                r.Tag<ValueKind>();
                                var resolver = r.Tag<Resolution>();
                                var version = r.Text();
                                if (resolver > Resolution.Sum) phase = Math.Max(phase, 5);
                                if (resolver != Resolution.Custom) continue;
                                var name = r.Text();
                                StateReader.Require(r.ReadInt32() == 1);
                                var options = r.Text();
                                if (custom.TryGetValue((name, version), out var existing))
                                    StateReader.Require(existing.Options == options);
                                else custom.Add((name, version), new(name, version, options, false));
                            }
                        }
                        r.End();
                        break;
                }
            }
        }, false);
        return new(phase, checkpoints, extended, custom.Values.ToArray());
    }
}
