using Avalonia.Threading;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.GuidedInstallers;
using NexusMods.Sdk.Jobs;

namespace NexusMods.Games.FOMOD.UI;

/// <summary>
/// Shows the options window of one installation.
/// </summary>
[UsedImplicitly]
public sealed class GuidedInstallerUi : IGuidedInstaller
{
    private readonly IServiceProvider _serviceProvider;

    // Only used on the UI thread
    private IServiceScope? _currentScope;
    private GuidedInstallerWindow? _window;
    private TaskCompletionSource<UserChoice>? _currentChoice;
    private bool _wasClosed;

    internal GuidedInstallerWindow? Window => _window;

    public GuidedInstallerUi(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    public Task SetupInstaller(string windowName, CancellationToken cancellationToken)
    {
        // NOTE(erri120): We need to wait for the window to be created.
        // Otherwise, the _window field isn't set when we want to request the
        // first user choice.
        return Dispatcher.UIThread.InvokeAsync(() => SetupWindow(windowName)).GetTask().WaitAsync(cancellationToken);
    }

    private void SetupWindow(string windowName)
    {
        _currentScope = _serviceProvider.CreateScope();
        _wasClosed = false;

        var windowViewModel = _currentScope.ServiceProvider.GetRequiredService<IGuidedInstallerWindowViewModel>();
        windowViewModel.WindowName = windowName;

        _window = new GuidedInstallerWindow
        {
            ViewModel = windowViewModel,
        };

        _window.Closed += (_, _) =>
        {
            // The window can be closed while the next step is prepared, when nobody waits for a choice
            _wasClosed = true;
            _currentChoice?.TrySetResult(new UserChoice(new UserChoice.CancelInstallation()));
        };

        _window.Show();
    }

    public void CleanupInstaller()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_window is not null)
            {
                if (_window.ViewModel is not null) _window.ViewModel.ActiveStepViewModel = null;
                _window.Close();
                _window = null;
            }

            _currentScope?.Dispose();
            _currentScope = null;
        });
    }

    public async Task<UserChoice> RequestUserChoice(
        GuidedInstallationStep installationStep,
        Percent progress,
        CancellationToken cancellationToken)
    {
        // The rest of the installation must not run on the UI thread
        var tcs = new TaskCompletionSource<UserChoice>(TaskCreationOptions.RunContinuationsAsynchronously);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_wasClosed)
            {
                tcs.TrySetResult(new UserChoice(new UserChoice.CancelInstallation()));
                return;
            }

            _currentChoice = tcs;
            SetupStep(_currentScope!, _window!, tcs, installationStep, progress);
        }).GetTask().WaitAsync(cancellationToken);

        return await tcs.Task.WaitAsync(cancellationToken);
    }

    private static void SetupStep(
        IServiceScope currentScope,
        GuidedInstallerWindow window,
        TaskCompletionSource<UserChoice> tcs,
        GuidedInstallationStep installationStep,
        Percent progress)
    {
        var viewModel = window.ViewModel!;
        viewModel.ActiveStepViewModel ??= new GuidedInstallerStepViewModel(currentScope.ServiceProvider);

        var activeStepViewModel = viewModel.ActiveStepViewModel;
        activeStepViewModel.ModName = viewModel.WindowName;
        activeStepViewModel.InstallationStep = installationStep;
        activeStepViewModel.TaskCompletionSource = tcs;
        activeStepViewModel.Progress = progress;
    }

    public void Dispose() => CleanupInstaller();
}
