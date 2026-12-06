using Avalonia;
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
        var window = new Window
        {
            Title = "Sign in to Steam",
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
                        Text = "Scan this code with the Steam mobile app",
                        FontSize = 16,
                        FontWeight = FontWeight.SemiBold,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new TextBlock
                    {
                        Text = "Lilypad asks Steam for the list of files in your version of the game, so it can tell original game files from mods. It doesn't download or change anything in your Steam library.",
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
                },
            },
        };

        window.Closed += (_, _) =>
        {
            _window = null;
            if (_closingWithoutCancelling) return;
            _signIn?.Cancel();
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
