using Avalonia.Threading;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Abstractions.GOG;
using NexusMods.App.UI.Dialog;
using NexusMods.App.UI.Dialog.Enums;
using NexusMods.App.UI.Gog;
using NexusMods.UI.Sdk.Dialog;

namespace NexusMods.UI.Tests;

public class GogSignInFlowTests(IServiceProvider provider) : AUiTest(provider)
{
    private static readonly GogAccountState SignedIn = new(IsSignedIn: true, UserName: "lily", UserId: 1, NeedsSignIn: false);

    [Fact]
    public async Task SignIn_ReturnsTheStateOnceTheBrowserComesBack()
    {
        var account = new FakeAccount(_ => Task.FromResult(SignedIn));
        var dialogs = new FakeDialogs();

        var state = await CreateFlow(account, dialogs).SignIn();

        state.Should().Be(SignedIn);
        dialogs.Modeless.Should().Be(1, "the window that offers to cancel is shown while waiting");
        dialogs.Modal.Should().Be(0);
    }

    [Fact]
    public async Task SignIn_IsCancelledFromTheWaitingWindow()
    {
        var account = new FakeAccount(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return SignedIn;
        });
        var dialogs = new FakeDialogs { WaitingAnswer = Task.FromResult(new StandardDialogResult { ButtonId = ButtonDefinitionId.Cancel }) };

        var state = await CreateFlow(account, dialogs).SignIn().WaitAsync(TimeSpan.FromSeconds(30));

        state.Should().BeNull();
        dialogs.Modal.Should().Be(0, "cancelling is the user's choice, not a failure");
    }

    [Fact]
    public async Task SignIn_StopsWaitingAfterTheTimeOut()
    {
        var account = new FakeAccount(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return SignedIn;
        });
        var dialogs = new FakeDialogs();

        var state = await CreateFlow(account, dialogs, TimeSpan.FromMilliseconds(100)).SignIn().WaitAsync(TimeSpan.FromSeconds(30));

        state.Should().BeNull();
        dialogs.Modal.Should().Be(1, "the user is told that the sign-in took too long");
    }

    [Fact]
    public async Task SignIn_OffersToTryAgainAfterAFailure()
    {
        var attempts = 0;
        var account = new FakeAccount(_ => ++attempts == 1 ? throw new GogAccountException("GOG is down") : Task.FromResult(SignedIn));
        var dialogs = new FakeDialogs { ModalAnswer = ButtonDefinitionId.Accept };

        var state = await CreateFlow(account, dialogs).SignIn();

        state.Should().Be(SignedIn);
        attempts.Should().Be(2);
        dialogs.Modal.Should().Be(1);
        dialogs.Modeless.Should().Be(2);
    }

    [Fact]
    public async Task SignIn_WorksWhenTheWaitingWindowCantBeShown()
    {
        var account = new FakeAccount(_ => Task.FromResult(SignedIn));
        var dialogs = new FakeDialogs { WaitingThrows = true };

        (await CreateFlow(account, dialogs).SignIn()).Should().Be(SignedIn);
    }

    [Fact]
    public async Task WaitingWindow_ClosesByItselfWhenTheSignInEnds()
    {
        var browser = new TaskCompletionSource<GogAccountState>();
        var account = new FakeAccount(_ => browser.Task);
        var window = new TaskCompletionSource<Task<StandardDialogResult>>();

        var flow = new GogSignInFlow(account, Provider, NullLogger.Instance, (dialog, windowType) =>
        {
            windowType.Should().Be(DialogWindowType.Modeless);
            var shown = dialog.Show(null!, isModal: false);
            window.SetResult(shown);
            return shown;
        });

        Task<GogAccountState?> signIn = null!;
        await Dispatcher.UIThread.InvokeAsync(() => { signIn = flow.SignIn(); });
        var shown = await window.Task.WaitAsync(TimeSpan.FromSeconds(30));
        shown.IsCompleted.Should().BeFalse("the window stays open while the browser is used");

        browser.SetResult(SignedIn);
        (await signIn.WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(SignedIn);
        await shown.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private GogSignInFlow CreateFlow(IGogAccount account, FakeDialogs dialogs, TimeSpan? timeout = null)
    {
        return new GogSignInFlow(account, Provider, NullLogger.Instance, dialogs.Show, timeout);
    }

    private sealed class FakeDialogs
    {
        public int Modal;
        public int Modeless;
        public bool WaitingThrows;
        public ButtonDefinitionId ModalAnswer = ButtonDefinitionId.Close;

        // by default the waiting window stays open
        public Task<StandardDialogResult> WaitingAnswer = new TaskCompletionSource<StandardDialogResult>().Task;

        public Task<StandardDialogResult> Show(IDialog dialog, DialogWindowType windowType)
        {
            if (windowType == DialogWindowType.Modeless)
            {
                Interlocked.Increment(ref Modeless);
                if (WaitingThrows) throw new NotImplementedException();
                return WaitingAnswer;
            }

            Interlocked.Increment(ref Modal);
            return Task.FromResult(new StandardDialogResult { ButtonId = ModalAnswer });
        }
    }

    private sealed class FakeAccount(Func<CancellationToken, Task<GogAccountState>> signIn) : IGogAccount
    {
        public GogAccountState Current => GogAccountState.SignedOut;
        public R3.Observable<GogAccountState> State => R3.Observable.Return(Current);
        public Task<GogAccountState> SignInAsync(CancellationToken cancellationToken = default) => signIn(cancellationToken);
        public Task SignOutAsync() => Task.CompletedTask;
        public void MarkRejected() { }
    }
}
