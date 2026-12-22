using System.Reactive;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Sdk.Resources;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk.FileStore;
using SMAPIManifest = StardewModdingAPI.Toolkit.Serialization.Models.Manifest;

namespace NexusMods.Games.StardewValley;

internal static class Pipelines
{
    public const string ManifestPipelineKey = nameof(ManifestPipelineKey);

    public static IServiceCollection AddPipelines(this IServiceCollection serviceCollection)
    {
        return serviceCollection.AddKeyedSingleton<IResourceLoader<LoadoutFile.ReadOnly, SMAPIManifest>>(
            serviceKey: ManifestPipelineKey,
            implementationFactory: static (serviceProvider, _) => CreateManifestPipeline(
                fileStore: serviceProvider.GetRequiredService<IFileStore>(),
                connection: serviceProvider.GetRequiredService<IConnection>()
            )
        );
    }

    public static IResourceLoader<LoadoutFile.ReadOnly, SMAPIManifest> GetManifestPipeline(IServiceProvider serviceProvider)
    {
        return serviceProvider.GetRequiredKeyedService<IResourceLoader<LoadoutFile.ReadOnly, SMAPIManifest>>(serviceKey: ManifestPipelineKey);
    }

    private static IResourceLoader<LoadoutFile.ReadOnly, SMAPIManifest> CreateManifestPipeline(IFileStore fileStore, IConnection connection)
    {
        var pipeline = new FileStoreStreamLoader(fileStore)
            .ThenDo(Unit.Default, static (_, _, resource, _) =>
            {
                using var streamReader = new StreamReader(stream: resource.Data, encoding: Encoding.UTF8);
                var json = streamReader.ReadToEnd();

                var manifest = Interop.SMAPIJsonHelper.Deserialize<SMAPIManifest>(json);
                ArgumentNullException.ThrowIfNull(manifest);

                return ValueTask.FromResult(resource.WithData(manifest));
            })
            .StoreInMemory<LoadoutFile.ReadOnly, Hash, SMAPIManifest>(
                selector: static manifest => manifest.Hash,
                keyComparer: EqualityComparer<Hash>.Default,
                shouldDeleteKey: (tuple, _) => ValueTask.FromResult(!LoadoutFile.Load(connection.Db, tuple.Item2.Id).IsValid())
            );

        return pipeline;
    }
}
