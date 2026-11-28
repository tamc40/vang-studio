using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace GPUVoiceWpf;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string? capturePath = Environment.GetEnvironmentVariable("GPUVOICE_CAPTURE_PATH");
        if (string.IsNullOrWhiteSpace(capturePath)) return;

        Dispatcher.BeginInvoke(() =>
        {
            Window? window = Current.MainWindow;
            if (window is null) { Shutdown(-1); return; }
            if (double.TryParse(Environment.GetEnvironmentVariable("GPUVOICE_CAPTURE_WIDTH"), out double requestedWidth))
                window.Width = Math.Max(window.MinWidth, requestedWidth);
            if (double.TryParse(Environment.GetEnvironmentVariable("GPUVOICE_CAPTURE_HEIGHT"), out double requestedHeight))
                window.Height = Math.Max(window.MinHeight, requestedHeight);
            if (window is GPUVoiceWpf.MainWindow main && int.TryParse(Environment.GetEnvironmentVariable("GPUVOICE_CAPTURE_TAB"), out int tabIndex))
                main.RightTabs.SelectedIndex = Math.Clamp(tabIndex, 0, main.RightTabs.Items.Count - 1);
            window.UpdateLayout();
            int width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
            int height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(capturePath))!);
            using FileStream stream = File.Create(capturePath);
            encoder.Save(stream);
            Shutdown();
        }, DispatcherPriority.ApplicationIdle);
    }
}
