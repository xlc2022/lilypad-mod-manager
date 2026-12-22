using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.GuidedInstallers;
using NexusMods.Abstractions.GuidedInstallers.ValueObjects;
using NexusMods.Games.FOMOD.UI;
using NexusMods.Hashing.xxHash3;
using NexusMods.Sdk.Jobs;
using NexusMods.Sdk.Resources;

namespace NexusMods.UI.Tests;

public class GuidedInstallerUiTests(IServiceProvider provider) : AUiTest(provider)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static Option CreateOption(string name, OptionType type = OptionType.Available, bool isSelected = false, Hash? image = null) => new()
    {
        Id = OptionId.From(Guid.NewGuid()),
        Name = name,
        Type = type,
        IsSelected = isSelected,
        Image = image is { } hash ? new OptionImage(new OptionImage.ImageStoredFile(hash)) : null,
    };

    private static GuidedInstallationStep CreateStep(params Option[] options) => new()
    {
        Id = StepId.From(Guid.NewGuid()),
        Name = "Step",
        HasNextStep = true,
        Groups =
        [
            new OptionGroup
            {
                Id = GroupId.From(Guid.NewGuid()),
                Name = "Group",
                Type = OptionGroupType.Any,
                Options = options,
            },
        ],
    };

    [Fact]
    public async Task ClosingTheWindowCancelsTheOpenStep()
    {
        using var ui = new GuidedInstallerUi(Provider);
        await ui.SetupInstaller("Mod", CancellationToken.None).WaitAsync(Timeout);

        var choice = ui.RequestUserChoice(CreateStep(CreateOption("a")), Percent.Zero, CancellationToken.None);
        await OnUi(() => ui.Window!.Close());
        (await choice.WaitAsync(Timeout)).IsCancelInstallation.Should().BeTrue();
    }

    [Fact]
    public async Task ClosingTheWindowBetweenStepsCancelsTheNextStep()
    {
        using var ui = new GuidedInstallerUi(Provider);
        await ui.SetupInstaller("Mod", CancellationToken.None).WaitAsync(Timeout);

        var firstChoice = ui.RequestUserChoice(CreateStep(CreateOption("a")), Percent.Zero, CancellationToken.None);
        await OnUi(() =>
        {
            ui.Window!.ViewModel!.ActiveStepViewModel!.TaskCompletionSource!.SetResult(new UserChoice(new UserChoice.GoToNextStep([])));
            ui.Window!.Close();
        });
        (await firstChoice.WaitAsync(Timeout)).IsGoToNextStep.Should().BeTrue();

        var secondChoice = ui.RequestUserChoice(CreateStep(CreateOption("a")), Percent.Zero, CancellationToken.None);
        (await secondChoice.WaitAsync(Timeout)).IsCancelInstallation.Should().BeTrue();
    }

    [Fact]
    public async Task CancellingTheInstallationEndsTheWait()
    {
        using var ui = new GuidedInstallerUi(Provider);
        await ui.SetupInstaller("Mod", CancellationToken.None).WaitAsync(Timeout);

        using var cts = new CancellationTokenSource();
        var choice = ui.RequestUserChoice(CreateStep(CreateOption("a")), Percent.Zero, cts.Token);
        await cts.CancelAsync();

        var act = () => choice.WaitAsync(Timeout);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(OptionType.Available, true, true)]
    [InlineData(OptionType.PreSelected, false, false)]
    [InlineData(OptionType.Required, false, true)]
    [InlineData(OptionType.Disabled, true, false)]
    public void TicksTheSelectedOptions(OptionType type, bool isSelected, bool expected)
    {
        var step = CreateStep(CreateOption("a", type, isSelected));
        new GuidedInstallerGroupViewModel(step.Groups[0]).Options.Single().IsChecked.Should().Be(expected);
    }

    [Fact]
    public async Task DropsTheImageOfAnOptionThatIsNoLongerHighlighted()
    {
        var images = new ManualImageLoader();
        var services = new ServiceCollection()
            .AddLogging()
            .AddKeyedSingleton<IResourceLoader<Uri, Bitmap>>("GuidedInstallerRemoteImagePipelineKey", new NoRemoteImages())
            .AddKeyedSingleton<IResourceLoader<Hash, Bitmap>>("GuidedInstallerFileImagePipelineKey", images);
        await using var imageProvider = services.BuildServiceProvider();

        var step = CreateStep(CreateOption("slow", image: Hash.From(1)), CreateOption("no image"), CreateOption("fast", image: Hash.From(2)));
        var viewModel = await OnUi(() => Task.FromResult(new GuidedInstallerStepViewModel(imageProvider)));
        IDisposable? activation = null;
        await OnUi(() =>
        {
            activation = viewModel.Activator.Activate();
            // highlights the first option
            viewModel.InstallationStep = step;
        });
        await images.WaitForRequest(Hash.From(1)).WaitAsync(Timeout);

        await Highlight(1);
        images.Complete(Hash.From(1));
        await Task.Delay(500);
        (await GetImage()).Should().BeNull();

        await Highlight(2);
        await images.WaitForRequest(Hash.From(2)).WaitAsync(Timeout);
        var image = images.Complete(Hash.From(2));
        await EventuallyOnUi(() => viewModel.HighlightedOptionImage.Should().BeSameAs(image));

        await OnUi(() => activation!.Dispose());
        return;

        Task Highlight(int option) => OnUi(() =>
        {
            var group = viewModel.Groups.Single();
            group.HighlightedOption = group.Options.Single(x => x.Option.Id == step.Groups[0].Options[option].Id);
        });

        Task<IImage?> GetImage() => OnUi(() => Task.FromResult(viewModel.HighlightedOptionImage));
    }

    private class NoRemoteImages : IResourceLoader<Uri, Bitmap>
    {
        public ValueTask<Resource<Bitmap>> LoadResourceAsync(Uri resourceIdentifier, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>
    /// Finishes loading an image when the test says so.
    /// </summary>
    private class ManualImageLoader : IResourceLoader<Hash, Bitmap>
    {
        private readonly Dictionary<Hash, (TaskCompletionSource Requested, TaskCompletionSource<Resource<Bitmap>> Result)> _images = new()
        {
            [Hash.From(1)] = (new TaskCompletionSource(), new TaskCompletionSource<Resource<Bitmap>>()),
            [Hash.From(2)] = (new TaskCompletionSource(), new TaskCompletionSource<Resource<Bitmap>>()),
        };

        public Task WaitForRequest(Hash hash) => _images[hash].Requested.Task;

        public Bitmap Complete(Hash hash)
        {
            var bitmap = new WriteableBitmap(new PixelSize(4, 4), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            _images[hash].Result.SetResult(new Resource<Bitmap> { Data = bitmap });
            return bitmap;
        }

        public async ValueTask<Resource<Bitmap>> LoadResourceAsync(Hash resourceIdentifier, CancellationToken cancellationToken)
        {
            _images[resourceIdentifier].Requested.TrySetResult();
            return await _images[resourceIdentifier].Result.Task;
        }
    }
}
