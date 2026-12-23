using System.Reactive;
using System.Xml;
using Bannerlord.ModuleManager;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Sdk.Resources;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk.FileStore;

namespace NexusMods.Games.MountAndBlade2Bannerlord;

internal static class Pipelines
{
    public const string ManifestPipelineKey = nameof(ManifestPipelineKey);

    public static IServiceCollection AddPipelines(this IServiceCollection serviceCollection)
    {
        return serviceCollection.AddKeyedSingleton<IResourceLoader<Hash, ModuleInfoExtended>>(
            serviceKey: ManifestPipelineKey,
            implementationFactory: static (serviceProvider, _) => CreateManifestPipeline(
                fileStore: serviceProvider.GetRequiredService<IFileStore>(),
                connection: serviceProvider.GetRequiredService<IConnection>()
            )
        );
    }

    public static IResourceLoader<Hash, ModuleInfoExtended> GetManifestPipeline(IServiceProvider serviceProvider)
    {
        return serviceProvider.GetRequiredKeyedService<IResourceLoader<Hash, ModuleInfoExtended>>(serviceKey: ManifestPipelineKey);
    }

    private static IResourceLoader<Hash, ModuleInfoExtended> CreateManifestPipeline(IFileStore fileStore, IConnection connection)
    {
        var pipeline = new FileStoreStreamLoader(fileStore)
            .ThenDo(Unit.Default, static (_, _, resource, _) =>
            {
                var doc = new XmlDocument();
                doc.Load(resource.Data);
                var data = ModuleInfoExtended.FromXml(doc);
                return ValueTask.FromResult(resource.WithData(data));
            })
            .StoreInMemory(
                keySelector: static hash => hash,
                keyComparer: EqualityComparer<Hash>.Default,
                shouldDeleteKey: (tuple, _) => ValueTask.FromResult(connection.Db.Datoms(LoadoutFile.Hash, tuple.Item1).Count == 0)
            );

        return pipeline;
    }
}
