using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using NexusMods.Abstractions.Steam;
using QRCoder;

namespace NexusMods.App.UI.Steam;

/// <summary>
/// Shows the Steam sign-in QR code in a small window, to scan with the Steam mobile app.
/// </summary>
/// <remarks>
/// Steam hides the code (cancels its token) when it is replaced or the sign-in ends. Closing the window
/// cancels the sign-in that <see cref="BeginSignIn"/> registered.
/// </remarks>
public class SteamQrCodeAuthHandler : IAuthInterventionHandler
{
    private CancellationTokenSource? _signIn;
    private Window? _window;

    /// <summary>
    /// Registers the sign-in that closing the window cancels.
    /// </summary>
    public void BeginSignIn(CancellationTokenSource signIn) => _signIn = signIn;

    /// <summary>
    /// Registers <paramref name="signIn"/> with the app's QR code window, if that is the handler in use.
    /// </summary>
    public static void BeginSignIn(IServiceProvider serviceProvider, CancellationTokenSource signIn)
    {
        (serviceProvider.GetService(typeof(IAuthInterventionHandler)) as SteamQrCodeAuthHandler)?.BeginSignIn(signIn);
    }

    public void ShowQRCode(Uri uri, CancellationToken token)
    {
        var png = CreatePng(uri);
        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested) return;

            var generation = ++_generation;
            var window = _window ??= CreateWindow();
            ((Image)window.Tag!).Source = new Bitmap(new MemoryStream(png));
            if (!window.IsVisible) window.Show();

            // Steam cancels a code right before showing its replacement, so only close if no newer code follows
            token.Register(() => Dispatcher.UIThread.Post(() => DispatcherTimer.RunOnce(() =>
            {
                if (generation != _generation || _window is null) return;
                CloseWithoutCancelling(_window);
            }, TimeSpan.FromSeconds(1))));
        });
    }

    private int _generation;

    private static byte[] CreatePng(Uri uri)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(uri.ToString(), QRCodeGenerator.ECCLevel.L);
        return new PngByteQRCode(data).GetGraphic(8);
    }

    private Window CreateWindow()
    {
        var image = new Image { Width = 280, Height = 280, Margin = new Thickness(0, 16) };
        AutomationProperties.SetName(image, SteamAccountText.QrImageName);

        // Escape and this button cancel the sign-in, like closing the window does
        var cancelButton = new Button
        {
            Content = SteamAccountText.QrCancel,
            IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };

        var window = new Window
        {
            Title = SteamAccountText.QrWindowTitle,
            Width = 400,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Tag = image,
            Content = new StackPanel
            {
                Margin = new Thickness(24),
                Children =
                {
                    new TextBlock
                    {
                        Text = SteamAccountText.QrHeading,
                        FontSize = 16,
                        FontWeight = FontWeight.SemiBold,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new TextBlock
                    {
                        Text = SteamAccountText.Purpose,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 8, 0, 0),
                    },
                    new TextBlock
                    {
                        Text = SteamAccountText.SharedByAllGames,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 8, 0, 0),
                    },
                    new Border
                    {
                        Background = Brushes.White,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 16),
                        Child = image,
                    },
                    new TextBlock
                    {
                        Text = SteamAccountText.QrCancelHint,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    cancelButton,
                },
            },
        };

        cancelButton.Click += (_, _) => window.Close();

        window.Closed += (_, _) =>
        {
            _window = null;
            if (_closingWithoutCancelling) return;
            try
            {
                _signIn?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // the sign-in already ended
            }
        };

        return window;
    }

    private bool _closingWithoutCancelling;

    private void CloseWithoutCancelling(Window window)
    {
        _closingWithoutCancelling = true;
        try
        {
            window.Close();
        }
        finally
        {
            _closingWithoutCancelling = false;
        }
    }
}
