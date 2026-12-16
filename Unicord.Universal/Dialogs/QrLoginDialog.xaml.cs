using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using DSharpPlus.Entities;
using QRCoder;
using Unicord.Universal.Services;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media.Imaging;

namespace Unicord.Universal.Dialogs
{
    /// <summary>
    /// Shows Discord's login QR code (<see cref="RemoteAuthClient"/>) until the phone confirms it; a code that runs
    /// out is replaced by a new one. Await <see cref="Completion"/>, not ShowAsync: if Discord wants a captcha, this
    /// dialog steps aside for the captcha's (only one ContentDialog can be open) and the login goes on behind it.
    /// </summary>
    public sealed partial class QrLoginDialog : ContentDialog
    {
        private readonly TaskCompletionSource<string> _completion = new TaskCompletionSource<string>();
        private RemoteAuthClient _client;
        private bool _closed;
        private bool _steppingAside;
        private bool _started;

        public QrLoginDialog()
        {
            InitializeComponent();
        }

        /// <summary>The token, or null if the user cancelled or the login failed (after its message was shown).</summary>
        public Task<string> Completion => _completion.Task;

        // Loaded comes again each time the dialog is shown, also when it comes back after a captcha: the login
        // already under way goes on then, and a second one must not start (it would show a new code).
        private void ContentDialog_Loaded(object sender, RoutedEventArgs e)
        {
            if (_started)
                return;
            _started = true;
            _ = StartAsync();
        }

        private void ContentDialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args)
        {
            if (_steppingAside)
                return;

            _closed = true;
            _client?.Cancel();
            _completion.TrySetResult(null);
        }

        private async Task StartAsync()
        {
            while (!_closed)
            {
                ShowWaiting("Getting a code from Discord...");

                var client = _client = new RemoteAuthClient();
                client.CodeReady += code => OnUi(() => ShowCode(code));
                client.Scanned += name => OnUi(() => ShowWaiting(string.IsNullOrEmpty(name)
                    ? "Scanned. Confirm the login on your phone."
                    : $"Scanned by {name}. Confirm the login on your phone."));
                client.SolveCaptcha = SolveCaptchaAsync;

                try
                {
                    var token = await client.RunAsync();
                    _completion.TrySetResult(token);
                    _closed = true;
                    Hide();
                    return;
                }
                catch (TaskCanceledException)
                {
                    // The gateway closed the session (the code ran out): get a new one, unless the dialog closed.
                }
                catch (Exception ex)
                {
                    if (_closed)
                        return;
                    ShowWaiting(ex.Message);
                    Progress.IsActive = false;
                    return;
                }
            }
        }

        /// <summary>Hides this dialog, shows the captcha's, and comes back with the answer.</summary>
        private Task<string> SolveCaptchaAsync(DiscordCaptchaRequest request)
        {
            var result = new TaskCompletionSource<string>();
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
            {
                try
                {
                    _steppingAside = true;
                    Hide();
                    var solution = await EdgeCaptchaDialog.SolveAsync(request);
                    _steppingAside = false;

                    if (!string.IsNullOrWhiteSpace(solution))
                    {
                        ShowWaiting("Logging in...");
                        _ = ShowAsync();
                    }

                    result.TrySetResult(solution);
                }
                catch (Exception ex)
                {
                    _steppingAside = false;
                    result.TrySetException(ex);
                }
            });
            return result.Task;
        }

        private void ShowCode(string text)
        {
            StatusText.Text = "Scan this code with Discord on your phone.";
            Progress.IsActive = false;
            CodeImage.Source = Render(text);
        }

        private void ShowWaiting(string status)
        {
            StatusText.Text = status;
            CodeImage.Source = null;
            Progress.IsActive = true;
        }

        private void OnUi(Action action) =>
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => { if (!_closed) action(); });

        /// <summary>The code as black modules on white, one module = <c>scale</c> pixels, with QRCoder's quiet zone.</summary>
        private static WriteableBitmap Render(string text)
        {
            const int scale = 8;
            using (var generator = new QRCodeGenerator())
            using (var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M))
            {
                var matrix = data.ModuleMatrix;
                var modules = matrix.Count;
                var size = modules * scale;
                var pixels = new byte[size * size * 4];

                for (var y = 0; y < size; y++)
                {
                    var row = matrix[y / scale];
                    for (var x = 0; x < size; x++)
                    {
                        var v = row[x / scale] ? (byte)0 : (byte)255;
                        var i = (y * size + x) * 4;
                        pixels[i] = v;     // B
                        pixels[i + 1] = v; // G
                        pixels[i + 2] = v; // R
                        pixels[i + 3] = 255;
                    }
                }

                var bitmap = new WriteableBitmap(size, size);
                using (var stream = bitmap.PixelBuffer.AsStream())
                    stream.Write(pixels, 0, pixels.Length);
                bitmap.Invalidate();
                return bitmap;
            }
        }
    }
}
