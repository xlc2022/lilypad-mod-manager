using System.Collections.Frozen;
using System.Text;
using FluentAssertions;
using NexusMods.Abstractions.Diagnostics;

using NexusMods.Abstractions.Loadouts;
using NexusMods.Games.FileHashes.Emitters;
using NexusMods.Games.RedEngine.Cyberpunk2077;
using NexusMods.Games.RedEngine.Cyberpunk2077.Emitters;
using NexusMods.Games.TestFramework;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions.ElementComparers;
using NexusMods.Paths;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.IO;
using NexusMods.Sdk.Loadouts;
using Xunit.Abstractions;

namespace NexusMods.Games.RedEngine.Tests;

public class Cyberpunk2077DiagnosticTests(ITestOutputHelper outputHelper) : ACyberpunkIsolatedGameTest<Cyberpunk2077DiagnosticTests>(outputHelper)
{
    public static string TemplateData(string diagnosticType) =>
        diagnosticType switch
        {
            "Virtual Atelier" => "\n\nprotected cb func RegisterMyStore(event: ref<VirtualShopRegistration>) -> Bool {\n\n",
            "Codeware" => "extends ScriptableService {\n\n",
            _ => "NO DATA",
        };

    /// <summary>
    /// Wrap the types in a theory data source.
    /// </summary>
    public static IEnumerable<object[]> PathBasedDiagnosticArgs 
        => PatternDefinitions.Definitions.Select(t => new object[] { t.DependencyName });

    [Fact]
    public void CyberpunkGameExposesPatternBasedDiagnostics()
    {
        Game.DiagnosticEmitters.Should().ContainSingle(e => e.GetType() == typeof(PatternBasedDependencyEmitter));
    }

    [Fact]
    public async Task AnUnavailableOriginalGameFileWarnsWithoutClaimingApplyIsBlocked()
    {
        var loadout = await CreateLoadout();
        var path = new GamePath(LocationId.Game, "bin/x64/libxess.dll");
        using (var tx = Connection.BeginTransaction())
        {
            _ = new LocalGameFile.New(tx)
            {
                GameId = loadout.InstallationId,
                Path = path.ToGamePathParentTuple(loadout.InstallationId),
                Hash = Hash.From(123),
                Size = Size.From(42),
            };
            await tx.Commit();
        }

        Refresh(ref loadout);
        var tree = (await Synchronizer.BuildSyncTree(loadout)).ToFrozenDictionary();
        var emitter = Game.DiagnosticEmitters.OfType<UndeployableLoadoutDueToMissingGameFiles>().Single();
        var diagnostics = await emitter.Diagnose(loadout, tree, CancellationToken.None).ToArrayAsync();

        var diagnostic = diagnostics.Should().ContainSingle().Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.Summary.Value.Should().Be("Original contents unavailable for {FileCount} game file(s)");
    }

    private async Task<string[]> MissingDependencies(Loadout.ReadOnly loadout)
    {
        var emitter = Game.DiagnosticEmitters.OfType<PatternBasedDependencyEmitter>().Single();
        return await emitter.Diagnose(loadout.Rebase(), CancellationToken.None)
            .OfType<Diagnostic<Diagnostics.MissingModWithKnownNexusUriMessageData>>()
            .Select(diagnostic => diagnostic.MessageData.DependencyName)
            .ToArrayAsync();
    }

    [Fact]
    public async Task AScriptNeedsRedscriptOnly()
    {
        var loadout = await CreateLoadout();
        var contents = "module Test"u8.ToArray();
        using (var tx = Connection.BeginTransaction())
        {
            AddFile(tx, loadout, AddEmptyGroup(tx, loadout, "Script"), new GamePath(LocationId.Game, "r6/scripts/Test/test.reds"), "module Test");
            await FileStore.BackupFiles([new ArchivedFileEntry(new MemoryStreamFactory("test.reds", new MemoryStream(contents)), contents.xxHash3(), Size.FromLong(contents.Length))]);
            await tx.Commit();
        }

        (await MissingDependencies(loadout)).Should().Equal("redscript");
    }

    [Fact]
    public async Task ADeletedFileNeedsNothing()
    {
        var loadout = await CreateLoadout();
        using (var tx = Connection.BeginTransaction())
        {
            var group = AddEmptyGroup(tx, loadout, "External Changes");
            foreach (var path in new[] { "r6/scripts/deleted.reds", "bin/x64/plugins/cyber_engine_tweaks/mods/Foo/init.lua" })
            {
                _ = new DeletedFile.New(tx, out var id)
                {
                    Reason = "Test",
                    LoadoutItemWithTargetPath = new LoadoutItemWithTargetPath.New(tx, id)
                    {
                        TargetPath = new GamePath(LocationId.Game, path).ToGamePathParentTuple(loadout.Id),
                        LoadoutItem = new LoadoutItem.New(tx, id) { Name = path, LoadoutId = loadout, ParentId = group },
                    },
                };
            }

            await tx.Commit();
        }

        var emitter = Game.DiagnosticEmitters.OfType<PatternBasedDependencyEmitter>().Single();
        (await emitter.Diagnose(loadout.Rebase(), CancellationToken.None).ToArrayAsync()).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(PathBasedDiagnosticArgs))]
    public async Task PathBasedDiagnosticEmittersLookAtTheCorrectPaths(string diagnosticName)
    {
        PatternDefinitions.Definitions.Should()
            .ContainSingle(p => p.DependencyName == diagnosticName, "The pattern definitions should contain the diagnostic name");
        
        var pattern = PatternDefinitions.Definitions.First(t => t.DependencyName == diagnosticName);
        
        var emitter = Game.DiagnosticEmitters.OfType<PatternBasedDependencyEmitter>().FirstOrDefault();
        emitter.Should().NotBeNull();

        var loadout = await CreateLoadout();
        
        // Install the dependant but not the dependency
        {
            var filesToBackup = new List<ArchivedFileEntry>();
            using var tx = Connection.BeginTransaction();
            var pluginMod = AddEmptyGroup(tx, loadout, "PluginMod");
            foreach (var searchPattern in pattern.DependantSearchPatterns)
            {
                var relativePath = searchPattern.Path.Path.Join("testFile").WithExtension(searchPattern.Extension);
                var gamePath = new GamePath(searchPattern.Path.LocationId, relativePath);
                var content = TemplateData(pattern.DependencyName);
                var contentArray = Encoding.UTF8.GetBytes(content);
                AddFile(tx, loadout, pluginMod, gamePath, content);
                filesToBackup.Add(new ArchivedFileEntry(new MemoryStreamFactory(gamePath.FileName, new MemoryStream(contentArray)),
                    contentArray.xxHash3(),
                    Size.FromLong(contentArray.Length)));
                    
                AddFile(tx, loadout, pluginMod, gamePath);
            }

            await FileStore.BackupFiles(filesToBackup);
            await tx.Commit();
        }
        
        Refresh(ref loadout);

        (await HasMatchingDiagnostics(loadout)).Should().BeTrue();
        
        // Install the dependency and the diagnostic should disappear
        {
            using var tx = Connection.BeginTransaction();
            var dependencyMod = AddEmptyGroup(tx, loadout, "DependencyMod");
            foreach (var dependencyPath in pattern.DependencyPaths)
            {
                var gamePath = new GamePath(dependencyPath.LocationId, dependencyPath.Path);
                AddFile(tx, loadout, dependencyMod, gamePath);
            }
            await tx.Commit();
        }
        
        Refresh(ref loadout);

        (await HasMatchingDiagnostics(loadout)).Should().BeFalse();

        // Disable the dependency and the diagnostic should reappear
        {
            var dependencyMod = LoadoutItemGroup.Load(Connection.Db, LoadoutItem.FindByLoadout(loadout.Db, loadout).First(m => m.Name == "DependencyMod").Id);
            using var tx = Connection.BeginTransaction();
            tx.Add(dependencyMod, LoadoutItem.Disabled, Null.Instance);
            await tx.Commit();
        }
        
        Refresh(ref loadout);
        
        (await HasMatchingDiagnostics(loadout)).Should().BeTrue();

        return;

        async Task<bool> HasMatchingDiagnostics(Loadout.ReadOnly loadout)
        {
            var found = await emitter
                .Diagnose(loadout, CancellationToken.None)
                .ToListAsync();

            foreach (var itm in found)
            {
                string patternName = itm switch
                {
                    Diagnostic<Diagnostics.MissingModWithKnownNexusUriWithStringSegmentMessageData> urlWithSegment => urlWithSegment.MessageData.DependencyName,
                    Diagnostic<Diagnostics.DisabledGroupDependencyMessageData> disabledDependency => disabledDependency.MessageData.DependencyName,
                    Diagnostic<Diagnostics.MissingModWithKnownNexusUriMessageData> url => url.MessageData.DependencyName,
                    Diagnostic<Diagnostics.DisabledGroupDependencyWithStringSegmentMessageData> disabled => disabled.MessageData.DependencyName,
                    _ => string.Empty,
                };
                    
                if (patternName == pattern.DependencyName)
                    return true;
            }

            return false;
        }
    }
}
