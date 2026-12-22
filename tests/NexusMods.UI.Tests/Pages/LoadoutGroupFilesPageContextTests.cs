using FluentAssertions;
using NexusMods.Abstractions.Loadouts;
using NexusMods.App.UI.Pages.LoadoutGroupFilesPage;
using NexusMods.MnemonicDB.Abstractions;

namespace NexusMods.UI.Tests.Pages;

public class LoadoutGroupFilesPageContextTests
{
    private static LoadoutGroupFilesPageContext Create(bool isReadOnly, params ulong[] groupIds) => new()
    {
        GroupIds = groupIds.Select(id => LoadoutItemGroupId.From(EntityId.From(id))).ToArray(),
        IsReadOnly = isReadOnly,
    };

    [Fact]
    public void ContextsForTheSameGroupsAreEqual()
    {
        Create(false, 1, 2).Should().Be(Create(false, 1, 2));
        Create(false, 1, 2).GetHashCode().Should().Be(Create(false, 1, 2).GetHashCode());

        Create(false, 1, 2).Should().NotBe(Create(true, 1, 2));
        Create(false, 1, 2).Should().NotBe(Create(false, 1, 3));
        Create(false, 1, 2).Should().NotBe(Create(false, 1));
    }
}
