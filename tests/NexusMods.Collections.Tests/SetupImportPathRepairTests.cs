using System.Text.Json;
using FluentAssertions;
using NexusMods.Sdk.Games;
using NexusMods.Collections.Portability;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.MnemonicDB.Abstractions.ValueSerializers;
using NexusMods.Native.Packaging;
using NexusMods.Abstractions.Loadouts;

namespace NexusMods.Collections.Tests;

/// <summary>
/// A setup exported from a machine where a name is a legal file name (Linux allows <c>?</c>) can carry characters
/// Windows refuses in file names. Importing one as-is makes applying the loadout on Windows fail when it creates
/// those files, so the import plan (Rust, <c>import.rs</c>) renames such target paths on Windows. These tests check
/// that the importer's request reaches the planner as intended; the rename rules are tested in Rust.
/// </summary>
public class SetupImportPathRepairTests
{
    /// <summary>
    /// A real <c>LoadoutItemWithTargetPath/TargetPath</c> value from a <c>.lpd</c> setup exported from Linux:
    /// <c>red4ext/plugins/ArchiveXL/ArchiveXL.log?</c>.
    /// </summary>
    private const string RealBadValueBase64 = "wwAAAAAAAAJR4XJlZDRleHQvcGx1Z2lucy9BcmNoaXZlWEwvQXJjaGl2ZVhMLmxvZz8=";

    private const ushort TargetPathAttributeId = 7;

    private static ImportPlan PlanWithRealPath(bool windowsFileNames)
    {
        var bad = Convert.FromBase64String(RealBadValueBase64);
        var owner = BitConverter.ToUInt64(bad, 0);
        var manifest = JsonSerializer.Serialize(new
        {
            formatVersion = LoadoutPackage.CurrentFormatVersion,
            loadoutEntity = 1,
            attributes = new[] { new { name = LoadoutItemWithTargetPath.TargetPath.Id.Id, tag = (byte)ValueTag.Tuple3_Ref_UShort_Utf8I } },
            entities = new object[]
            {
                new { id = 1, datoms = Array.Empty<object>() },
                new { id = 20, datoms = new[] { new { a = 0, v = RealBadValueBase64 } } },
            },
        });

        return NativeSetupImport.Plan(
            manifest,
            LoadoutPackage.CurrentFormatVersion,
            [new ImportAttribute(LoadoutItemWithTargetPath.TargetPath.Id.Id, TargetPathAttributeId, (byte)ValueTag.Tuple3_Ref_UShort_Utf8I)],
            [],
            [new ImportExternalId(owner, 1234)],
            LoadoutImporter.SpecialAttributes,
            windowsFileNames,
            [LocationId.Game.Value],
            CancellationToken.None);
    }

    private static (EntityId EntityId, ushort LocationId, string Path) PlannedPath(ImportPlan plan)
    {
        var datom = plan.Records.Single(r => r.Id == 20).Datoms.Single(d => d.A == TargetPathAttributeId);
        return Tuple3_Ref_UShort_Utf8I_Serializer.Read(datom.V);
    }

    [Fact]
    public void OnWindows_TheRealPathFromALinuxSetupIsRenamed()
    {
        var (_, originalLocation, originalPath) = Tuple3_Ref_UShort_Utf8I_Serializer.Read(Convert.FromBase64String(RealBadValueBase64));
        originalPath.Should().Be("red4ext/plugins/ArchiveXL/ArchiveXL.log?");

        var plan = PlanWithRealPath(windowsFileNames: true);

        var (entityId, locationId, path) = PlannedPath(plan);
        path.Should().Be("red4ext/plugins/ArchiveXL/ArchiveXL.log_");
        locationId.Should().Be(originalLocation);
        entityId.Value.Should().Be(1234UL, "the record id inside the value is still translated");
        plan.Warnings.Should().ContainSingle(w => w.Contains("ArchiveXL.log?") && w.Contains("ArchiveXL.log_"));
    }

    [Fact]
    public void ElsewhereThePathIsKept()
    {
        var plan = PlanWithRealPath(windowsFileNames: false);

        PlannedPath(plan).Path.Should().Be("red4ext/plugins/ArchiveXL/ArchiveXL.log?");
        plan.Warnings.Should().NotContain(w => w.StartsWith("Renamed"));
    }
}
