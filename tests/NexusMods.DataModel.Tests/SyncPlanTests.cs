using FluentAssertions;
using NexusMods.Abstractions.Loadouts.Synchronizers.Rules;
using NexusMods.Native;
using NexusMods.Native.Loadouts;
using static NexusMods.Abstractions.Loadouts.Synchronizers.Rules.Actions;
using static NexusMods.Abstractions.Loadouts.Synchronizers.Rules.Signature;

namespace NexusMods.DataModel.Tests;

/// <summary>
/// The synchronizer's decisions, made by the Rust library. The whole rule table is checked by the Rust tests in
/// <c>native/lilypad_core/src/sync_plan.rs</c>; these check that the .NET enums and the native results agree, and that
/// files are matched the way <c>GamePath</c> matches them.
/// </summary>
public class SyncPlanTests
{
    private const ushort Game = 1;
    private const ulong A = 0xFAD01;
    private const ulong B = 0xFAD02;
    private const ulong C = 0xFAD03;

    private static SyncStateFile State(string path, ulong hash, bool archived = true, bool ignored = false) => new(Game, path, hash, archived, ignored);

    private static SyncLoadoutFile Item(string path, ulong hash, SyncItemKind kind = SyncItemKind.Loadout, bool archived = true, bool ignored = false)
        => new(Game, path, hash, kind, archived, ignored);

    private static SyncPlanNode Single(SyncStateFile[] disk, SyncStateFile[] previous, SyncLoadoutFile[] loadout)
    {
        var plan = NativeSyncPlanner.Plan(disk, previous, loadout);
        plan.Nodes.Should().ContainSingle();
        return plan.Nodes[0];
    }

    public static IEnumerable<object[]> Cases()
    {
        // name, disk, previous, loadout, expected signature, expected actions
        yield return ["unchanged", new[] { State("a", A) }, new[] { State("a", A) }, new[] { Item("a", A) },
            DiskExists | PrevExists | LoadoutExists | DiskEqualsPrev | PrevEqualsLoadout | DiskEqualsLoadout | DiskArchived | PrevArchived | LoadoutArchived,
            DoNothing];
        yield return ["new mod file", Array.Empty<SyncStateFile>(), Array.Empty<SyncStateFile>(), new[] { Item("a", A) },
            LoadoutExists | LoadoutArchived, ExtractToDisk];
        yield return ["mod file not in the store", Array.Empty<SyncStateFile>(), Array.Empty<SyncStateFile>(), new[] { Item("a", A, archived: false) },
            LoadoutExists, WarnOfUnableToExtract];
        yield return ["new file on disk", new[] { State("a", A, archived: false) }, Array.Empty<SyncStateFile>(), Array.Empty<SyncLoadoutFile>(),
            DiskExists, BackupFile | IngestFromDisk];
        yield return ["mod removed from loadout", new[] { State("a", A) }, new[] { State("a", A) }, Array.Empty<SyncLoadoutFile>(),
            DiskExists | PrevExists | DiskEqualsPrev | DiskArchived | PrevArchived, DeleteFromDisk];
        yield return ["mod updated", new[] { State("a", A) }, new[] { State("a", A) }, new[] { Item("a", B) },
            DiskExists | PrevExists | LoadoutExists | DiskEqualsPrev | DiskArchived | PrevArchived | LoadoutArchived, DeleteFromDisk | ExtractToDisk];
        yield return ["file deleted by the user", Array.Empty<SyncStateFile>(), new[] { State("a", A) }, new[] { Item("a", A) },
            PrevExists | LoadoutExists | PrevEqualsLoadout | PrevArchived | LoadoutArchived, AddReifiedDelete];
        yield return ["changed everywhere", new[] { State("a", A, archived: false) }, new[] { State("a", B, archived: false) }, new[] { Item("a", C, archived: false) },
            DiskExists | PrevExists | LoadoutExists, WarnOfConflict];
        yield return ["ignored game file", new[] { State("a", A, archived: false, ignored: true) }, new[] { State("a", A, archived: false, ignored: true) }, new[] { Item("a", A, SyncItemKind.Game, archived: false, ignored: true) },
            DiskExists | PrevExists | LoadoutExists | DiskEqualsPrev | PrevEqualsLoadout | DiskEqualsLoadout | PathIsIgnored | IsGameFile, DoNothing];
        yield return ["intrinsic file missing", Array.Empty<SyncStateFile>(), Array.Empty<SyncStateFile>(), new[] { Item("a", A, SyncItemKind.Intrinsic) },
            IsIntrinsicFile, WriteIntrinsic];
        yield return ["intrinsic file edited on disk", new[] { State("a", B) }, new[] { State("a", A) }, new[] { Item("a", 0, SyncItemKind.Intrinsic, archived: false) },
            DiskExists | PrevExists | DiskArchived | PrevArchived | IsIntrinsicFile, AdaptLoadout | WriteIntrinsic];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void DecidesTheExpectedActions(string name, SyncStateFile[] disk, SyncStateFile[] previous, SyncLoadoutFile[] loadout, Signature signature, Actions actions)
    {
        var node = Single(disk, previous, loadout);
        ((Signature)node.Signature).Should().Be(signature, name);
        ((Actions)node.Actions).Should().Be(actions, name);
    }

    [Fact]
    public void PathsMatchIgnoringCaseAndKeepTheirOrder()
    {
        var plan = NativeSyncPlanner.Plan(
            [State("only-disk.txt", C, archived: true), State("Bin/X64/Mod.DLL", A)],
            [State("only-previous.txt", B), State("bin/x64/mod.dll", A)],
            [Item("BIN/x64/mod.dll", A), Item("gone.txt", B, SyncItemKind.Deleted), Item("bin/X64/MOD.dll", B)]);

        plan.Nodes.Should().Equal(
            new SyncPlanNode(1, 1, 0, plan.Nodes[0].Signature, (ushort)DoNothing),
            new SyncPlanNode(-1, 0, -1, plan.Nodes[1].Signature, (ushort)DoNothing),
            new SyncPlanNode(0, -1, -1, plan.Nodes[2].Signature, (ushort)IngestFromDisk));
        plan.Duplicates.Should().Equal(2);
    }

    [Fact]
    public void NonAsciiPathsMatchLikeGamePath()
    {
        var plan = NativeSyncPlanner.Plan([State("Mods/Ärger/ß.txt", A)], [], [Item("mods/ärger/ß.txt", A)]);
        plan.Nodes.Should().ContainSingle().Which.Actions.Should().Be((ushort)DoNothing);
    }

    [Fact]
    public void LoadoutFileWithoutPathIsAnError()
    {
        var act = () => NativeSyncPlanner.Plan([], [], [new SyncLoadoutFile(0, "", A, SyncItemKind.Loadout, true, false)]);
        act.Should().Throw<NativeCallException>().WithMessage("*no valid game path*");
    }
}
