using System.Text;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Backend;
using NexusMods.CrossPlatform;
using NexusMods.Games.Generic;
using NexusMods.Games.TestFramework;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using NexusMods.StandardGameLocators.TestHelpers;
using Xunit.Abstractions;

namespace NexusMods.Games.MountAndBlade2Bannerlord.Tests;

public abstract class ABannerlordTest<TTest>(ITestOutputHelper helper) : AIsolatedGameTest<TTest, Bannerlord>(helper)
{
    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        return base.AddServices(services)
            .AddOSInterop()
            .AddRuntimeDependencies()
            .AddGenericGameSupport()
            .AddUniversalGameLocator<Bannerlord>(new Version("1.2.11"))
            .AddMountAndBlade2Bannerlord();
    }

    protected static string SubModule(string id, string version = "v1.0.0", string category = "Singleplayer", string? type = null, params string[] dependsOn)
    {
        var dependencies = string.Concat(dependsOn.Select(dependency => $"""<DependedModule Id="{dependency}" />"""));
        var moduleType = type is null ? "" : $"""<ModuleType value="{type}"/>""";
        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Module>
              <Name value="{id}"/><Id value="{id}"/><Version value="{version}"/>{moduleType}
              <ModuleCategory value="{category}"/>
              <DependedModules>{dependencies}</DependedModules>
              <SubModules/><Xmls/>
            </Module>
            """;
    }

    /// <summary>
    /// Puts a module the game came with into the game folder.
    /// </summary>
    protected async Task WriteGameModule(string id, string version = "v1.2.11", string category = "Singleplayer", string type = "Official")
    {
        var file = GameInstallation.Locations.ToAbsolutePath(new GamePath(LocationId.Game, $"Modules/{id}/SubModule.xml"));
        file.Parent.CreateDirectory();
        await file.WriteAllTextAsync(SubModule(id, version, category, type));
    }

    protected async Task<LoadoutItemGroup.ReadOnly> InstallModule(LoadoutId loadoutId, string id, params (string Path, string Contents)[] files)
    {
        var contents = files.ToDictionary(file => RelativePath.FromUnsanitizedInput(file.Path), file => Encoding.UTF8.GetBytes(file.Contents));
        await using var archive = await CreateTestArchive(contents);
        var library = await RegisterLocalArchive(archive.Path);
        var result = await LoadoutManager.InstallItem(library.AsLibraryFile().AsLibraryItem(), loadoutId);
        return result.LoadoutItemGroup!.Value;
    }

    protected Task<LoadoutItemGroup.ReadOnly> InstallModule(LoadoutId loadoutId, string id, params string[] dependsOn)
        => InstallModule(loadoutId, id, ($"{id}/SubModule.xml", SubModule(id, dependsOn: dependsOn)));
}
