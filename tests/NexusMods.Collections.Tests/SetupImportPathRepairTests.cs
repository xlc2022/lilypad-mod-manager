using System.Buffers;
using FluentAssertions;
using NexusMods.Collections.Portability;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.MnemonicDB.Abstractions.ValueSerializers;
using NexusMods.Native.Packaging;

namespace NexusMods.Collections.Tests;

/// <summary>
/// A setup exported from a machine where a name is a legal filename (Linux allows <c>?</c>) can carry
/// characters Windows refuses in filenames. Importing one as-is makes the synchronizer fail the whole
/// apply with an <see cref="IOException"/> when it tries to create those files. The importer repairs
/// such target paths at the boundary instead.
/// </summary>
public class SetupImportPathRepairTests
{
    /// <summary>
    /// A real <c>LoadoutItemWithTargetPath/TargetPath</c> value from a <c>.lpd</c> setup exported from Linux:
    /// <c>red4ext/plugins/ArchiveXL/ArchiveXL.log?</c>, a red4ext plugin log the game folder carried a trailing
    /// question mark for.
    /// </summary>
    private const string RealBadValueBase64 = "wwAAAAAAAAJR4XJlZDRleHQvcGx1Z2lucy9BcmNoaXZlWEwvQXJjaGl2ZVhMLmxvZz8=";

    private const ushort TargetPathAttributeId = 7;

    private static byte[] Serialize(string path)
    {
        var writer = new ArrayBufferWriter<byte>();
        Tuple3_Ref_UShort_Utf8I_Serializer.Write((default(EntityId), (ushort)57681, path), writer);
        return writer.WrittenSpan.ToArray();
    }

    private static (EntityId EntityId, ushort LocationId, string Path) Deserialize(byte[] value)
        => Tuple3_Ref_UShort_Utf8I_Serializer.Read(value);

    [Fact]
    public void RepairTargetPath_RepairsARealPathFromALinuxSetup()
    {
        var value = Convert.FromBase64String(RealBadValueBase64);
        var (entityId, locationId, path) = Deserialize(value);
        path.Should().Be("red4ext/plugins/ArchiveXL/ArchiveXL.log?");

        var repaired = LoadoutImporter.RepairTargetPath(value);

        repaired.Should().NotBeNull();
        repaired!.Value.From.Should().Be("red4ext/plugins/ArchiveXL/ArchiveXL.log?");
        repaired.Value.To.Should().Be("red4ext/plugins/ArchiveXL/ArchiveXL.log_");

        var (newEntityId, newLocationId, newPath) = Deserialize(repaired.Value.Value);
        newEntityId.Should().Be(entityId, "the record id inside the value must survive the repair");
        newLocationId.Should().Be(locationId);
        newPath.Should().Be("red4ext/plugins/ArchiveXL/ArchiveXL.log_");
    }

    [Fact]
    public void RepairTargetPath_LeavesAValidPathUntouched()
    {
        var value = Serialize("red4ext/plugins/ArchiveXL/ArchiveXL.dll");

        LoadoutImporter.RepairTargetPath(value).Should().BeNull();
    }

    [Fact]
    public void RepairTargetPath_ReplacesEveryCharacterWindowsRefuses()
    {
        var value = Serialize("r6/config/<a>b:c|d?e*f\"g\u0001h/ok.txt");

        var repaired = LoadoutImporter.RepairTargetPath(value);

        repaired.Should().NotBeNull();
        repaired!.Value.To.Should().Be("r6/config/_a_b_c_d_e_f_g_h/ok.txt");
        Deserialize(repaired.Value.Value).Path.Should().Be("r6/config/_a_b_c_d_e_f_g_h/ok.txt");
    }

    [Fact]
    public void RepairTargetPathsInPlan_RewritesTheBadPathAndLeavesEverythingElse()
    {
        var bad = Convert.FromBase64String(RealBadValueBase64);
        var badDatom = new ImportDatom(TargetPathAttributeId, (byte)ValueTag.Tuple3_Ref_UShort_Utf8I, bad, [new ImportRefSlot(0, 9)]);
        var goodDatom = new ImportDatom(TargetPathAttributeId, (byte)ValueTag.Tuple3_Ref_UShort_Utf8I, Serialize("archive/pc/mod/SomeMod.archive"), null);
        var otherDatom = new ImportDatom(3, (byte)ValueTag.Utf8, "some name"u8.ToArray(), null);

        var plan = new ImportPlan(
        [
            new ImportRecord(1, [badDatom], false),
            new ImportRecord(2, [goodDatom, otherDatom], false),
        ], [], [], []);
        var warnings = new List<string>();

        var repaired = LoadoutImporter.RepairTargetPathsInPlan(plan, TargetPathAttributeId, warnings);

        repaired.Records.Should().HaveCount(2);

        var repairedBad = repaired.Records[0].Datoms[0];
        repairedBad.V.Should().NotBeSameAs(bad, "the value must be a new array, not a mutated one");
        Deserialize(repairedBad.V).Path.Should().Be("red4ext/plugins/ArchiveXL/ArchiveXL.log_");
        repairedBad.Refs.Should().HaveCount(1, "the record id slots must survive the repair");
        repairedBad.Refs![0].Should().Be(new ImportRefSlot(0, 9));

        repaired.Records[1].Should().BeSameAs(plan.Records[1], "records without a bad path are passed through untouched");

        warnings.Should().ContainSingle().Which.Should().Contain("ArchiveXL.log?");
    }

    [Fact]
    public void RepairTargetPathsInPlan_OtherAttributesAreNeverRewritten()
    {
        // The same bytes under a different attribute id are somebody else's value and must not be touched.
        var bad = Convert.FromBase64String(RealBadValueBase64);
        var datom = new ImportDatom(99, (byte)ValueTag.Tuple3_Ref_UShort_Utf8I, bad, null);
        var plan = new ImportPlan([new ImportRecord(1, [datom], false)], [], [], []);
        var warnings = new List<string>();

        var repaired = LoadoutImporter.RepairTargetPathsInPlan(plan, TargetPathAttributeId, warnings);

        repaired.Should().BeSameAs(plan);
        repaired.Records[0].Datoms[0].V.Should().BeSameAs(bad);
        warnings.Should().BeEmpty();
    }
}
