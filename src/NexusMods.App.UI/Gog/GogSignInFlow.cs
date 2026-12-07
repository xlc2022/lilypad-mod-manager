using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.GOG;
using NexusMods.App.UI.Controls.MarkdownRenderer;
using NexusMods.App.UI.Dialog;
using NexusMods.App.UI.Dialog.Enums;
using NexusMods.UI.Sdk.Dialog;
using NexusMods.UI.Sdk.Dialog.Enums;

namespace NexusMods.App.UI.Gog;

/// <summary>
/// Signs in to GOG from the UI. The sign-in itself happens in the browser; meanwhile a small window that doesn't
/// block the app says so and offers to cancel. Used by the top bar and My Games.
/// </summary>
public class GogSignInFlow
{
    /// <summary>
    /// How long the app waits for the browser. <see cref="GogAccountText.WaitingBody"/> and
    /// <see cref="GogAccountText.TimedOutBody"/> name this time.
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    private static readonly ButtonDefinitionId SignInEnded = ButtonDefinitionId.From("gog-sign-in-ended");

    private readonly IGogAccount _account;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger _logger;
    private readonly Func<IDialog, DialogWindowType, Task<StandardDialogResult>> _showDialog;
    private readonly TimeSpan _timeout;

    /// <param name="account">The GOG sign-in.</param>
    /// <param name="serviceProvider">Supplies the Markdown renderer for the dialogs.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="showDialog">Shows a dialog; in the app, <c>IWindowManager.ShowDialog</c>.</param>
    /// <param name="timeout">How long to wait for the browser, <see cref="DefaultTimeout"/> when null.</param>
    public GogSignInFlow(
        IGogAccount account,
        IServiceProvider serviceProvider,
        ILogger logger,
        Func<IDialog, DialogWindowType, Task<StandardDialogResult>> showDialog,
        TimeSpan? timeout = null)
    {
        _account = account;
        _serviceProvider = serviceProvider;
        _logger = logger;
        _showDialog = showDialog;
        _timeout = timeout ?? DefaultTimeout;
    }

    /// <summary>
    /// Signs in, offering to try again when it fails or takes too long.
    /// </summary>
    /// <returns>The new state, or null when the user isn't signed in afterwards (cancelled, or gave up after a failure).</returns>
    public async Task<GogAccountState?> SignIn()
    {
        while (true)
        {
            string title;
            string markdown;

            using var timeout = new CancellationTokenSource(_timeout);
            using var cancelledByUser = new CancellationTokenSource();
            using var signIn = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancelledByUser.Token);

            var waitingDialog = ShowWaitingDialog(cancelledByUser);

            try
            {
                _logger.LogInformation("Signing in to GOG");
                return await Task.Run(async () => await _account.SignInAsync(signIn.Token));
            }
            catch (OperationCanceledException) when (cancelledByUser.IsCancellationRequested)
            {
                return null;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                _logger.LogWarning("The GOG sign-in wasn't finished in the browser within {Timeout}", _timeout);
                (title, markdown) = (GogAccountText.TimedOutTitle, GogAccountText.TimedOutBody);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (GogAccountException e)
            {
                _logger.LogWarning(e, "Failed to sign in to GOG");
                (title, markdown) = (GogAccountText.SignInFailedTitle, GogAccountText.SignInFailedMarkdown(e.Message));
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Unexpected error while signing in to GOG");
                (title, markdown) = (GogAccountText.SignInFailedTitle, GogAccountText.SignInFailedMarkdown(reason: null));
            }
            finally
            {
                waitingDialog.Close();
            }

            var tryAgain = await ShowDialog(
                title,
                markdown,
                new DialogButtonDefinition(GogAccountText.Close, ButtonDefinitionId.Close, ButtonAction.Reject),
                new DialogButtonDefinition(GogAccountText.TryAgain, ButtonDefinitionId.Accept, ButtonAction.Accept, ButtonStyling.Primary)
            );
            if (tryAgain != ButtonDefinitionId.Accept) return null;
        }
    }

    /// <summary>
    /// Shows a dialog with Markdown text and returns the button the user chose.
    /// </summary>
    public async Task<ButtonDefinitionId> ShowDialog(string title, string markdown, params DialogButtonDefinition[] buttons)
    {
        var markdownVm = _serviceProvider.GetRequiredService<IMarkdownRendererViewModel>();
        markdownVm.Contents = markdown;

        var dialog = DialogFactory.CreateStandardDialog(
            title: title,
            new StandardDialogParameters { Markdown = markdownVm },
            buttonDefinitions: buttons
        );

        return (await _showDialog(dialog, DialogWindowType.Modal)).ButtonId;
    }

    private WaitingDialog ShowWaitingDialog(CancellationTokenSource cancelledByUser)
    {
        // Escape, the button and closing the window all cancel the sign-in
        var viewModel = new DialogViewModel(
            GogAccountText.WaitingTitle,
            [new DialogButtonDefinition(GogAccountText.WaitingCancel, ButtonDefinitionId.Cancel, ButtonAction.Reject)],
            new DialogStandardContentViewModel(new StandardDialogParameters
            {
                Heading = GogAccountText.WaitingHeading,
                Text = GogAccountText.WaitingBody,
            }),
            DialogWindowSize.Medium,
            showChrome: true
        );

        var waiting = new WaitingDialog(viewModel);

        try
        {
            // not awaited: the window must not block the app, or the sign-in
            _ = _showDialog(new Dialog.Dialog(viewModel), DialogWindowType.Modeless).ContinueWith(shown =>
            {
                if (waiting.IsClosedBySignIn) return;
                if (shown.IsFaulted) _logger.LogWarning(shown.Exception, "Failed to show the GOG sign-in window");

                try
                {
                    // the window is gone, by the user's choice or by a failure: without it there is no way to cancel
                    cancelledByUser.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // the sign-in already ended
                }
            }, TaskScheduler.Default);
        }
        catch (Exception e)
        {
            // the sign-in still works without the window, and still ends after the time-out
            _logger.LogWarning(e, "Failed to show the GOG sign-in window");
        }

        return waiting;
    }

    private sealed class WaitingDialog(DialogViewModel viewModel)
    {
        public volatile bool IsClosedBySignIn;

        public void Close()
        {
            IsClosedBySignIn = true;
            // pressing a button closes the window
            if (Dispatcher.UIThread.CheckAccess()) viewModel.ButtonPressCommand.Execute(SignInEnded);
            else Dispatcher.UIThread.Post(() => viewModel.ButtonPressCommand.Execute(SignInEnded));
        }
    }
}
