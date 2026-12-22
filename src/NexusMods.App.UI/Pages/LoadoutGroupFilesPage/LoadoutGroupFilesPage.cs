using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Serialization.Attributes;
using NexusMods.App.UI.WorkspaceSystem;

namespace NexusMods.App.UI.Pages.LoadoutGroupFilesPage;

[JsonName("NexusMods.App.UI.Pages.ViewLoadoutGroupFilesPageContext")]
public record LoadoutGroupFilesPageContext : IPageFactoryContext
{
    public required LoadoutItemGroupId[] GroupIds { get; init; }
    
    public required bool IsReadOnly { get; init; }

    // The generated equality compares arrays by reference.
    public virtual bool Equals(LoadoutGroupFilesPageContext? other)
    {
        return other is not null && IsReadOnly == other.IsReadOnly && GroupIds.SequenceEqual(other.GroupIds);
    }

    public override int GetHashCode()
    {
        var hashCode = new HashCode();
        hashCode.Add(IsReadOnly);
        foreach (var groupId in GroupIds) hashCode.Add(groupId);
        return hashCode.ToHashCode();
    }
}

[UsedImplicitly]
public class LoadoutGroupFilesPageFactory : APageFactory<ILoadoutGroupFilesViewModel, LoadoutGroupFilesPageContext>
{
    public LoadoutGroupFilesPageFactory(IServiceProvider serviceProvider) : base(serviceProvider) { }

    public static readonly PageFactoryId StaticId = PageFactoryId.From(Guid.Parse("f11ed47a-c0de-4b0b-8eef-a5513c0d3d4a"));
    public override PageFactoryId Id => StaticId;

    public override ILoadoutGroupFilesViewModel CreateViewModel(LoadoutGroupFilesPageContext context)
    {
        var vm = ServiceProvider.GetRequiredService<ILoadoutGroupFilesViewModel>();
        vm.Context = context;
        return vm;
    }
}
