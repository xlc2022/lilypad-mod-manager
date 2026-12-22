using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Abstractions.Library.Installers;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.App.UI.Pages;
using NexusMods.App.UI.Pages.LibraryPage;
using NexusMods.Collections;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.Loadouts;
using NSubstitute;

namespace NexusMods.UI.Tests.Pages;

public class InstallModsTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task AModThatFailsDoesNotStopTheOthers()
    {
        var items = await CreateLibraryItems("Broken", "Cancelled", "Good A", "Good B", "Good C");

        var installed = new System.Collections.Concurrent.ConcurrentBag<string>();
        var loadoutManager = Substitute.For<ILoadoutManager>();
        loadoutManager
            .InstallItem(Arg.Any<LibraryItem.ReadOnly>(), Arg.Any<LoadoutId>(), Arg.Any<DynamicData.Kernel.Optional<LoadoutItemGroupId>>(), Arg.Any<ILibraryItemInstaller?>(), Arg.Any<ILibraryItemInstaller?>())
            .Returns(call =>
            {
                var name = call.Arg<LibraryItem.ReadOnly>().Name;
                if (name == "Broken") throw new InvalidDataException("The archive is damaged");
                if (name == "Cancelled") throw new OperationCanceledException();

                installed.Add(name);
                var task = Substitute.For<NexusMods.Sdk.Jobs.IJobTask<IInstallLoadoutItemJob, InstallLoadoutItemJobResult>>();
                task.GetAwaiter().Returns(Task.FromResult(default(InstallLoadoutItemJobResult)).GetAwaiter());
                return task;
            });

        var failures = await LibraryViewModel.InstallAll(
            loadoutManager,
            items,
            LoadoutId.From(EntityId.From(1)),
            LoadoutItemGroupId.From(EntityId.From(2)),
            installer: null,
            NullLogger.Instance,
            CancellationToken.None
        );

        installed.Should().BeEquivalentTo("Good A", "Good B", "Good C");
        failures.Should().Equal(new FailedMod("Broken", "The archive is damaged"));
    }

    [Fact]
    public void TheMessageListsEveryModAndItsReason()
    {
        var message = FailedModsMessage.Format("Not installed:", [new FailedMod("Zebra", "No space left"), new FailedMod("apple", "The archive is damaged")]);

        message.Split(Environment.NewLine).Should().Equal(
            "Not installed:",
            "",
            "• apple: The archive is damaged",
            "• Zebra: No space left"
        );
    }

    private async Task<LibraryItem.ReadOnly[]> CreateLibraryItems(params string[] names)
    {
        using var tx = Connection.BeginTransaction();
        var items = names.Select(name => new LibraryItem.New(tx) { Name = name }).ToArray();
        var result = await tx.Commit();
        return items.Select(item => result.Remap(item)).ToArray();
    }
}
