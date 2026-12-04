using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Beutl.Testing.Headless;
using Beutl.Views;
using SkiaSharp;

namespace Beutl.HeadlessUITests.Demos;

internal static class DemoMacTitleBar
{
    private static readonly SKColor[] TrafficLights = [new(255, 95, 87), new(254, 188, 46), new(40, 200, 64)];

    // Puts AppKit's traffic lights into the room that the app's own title bar keeps for them.
    public static void AddTrafficLights(MainView shell)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("The title bar keeps room for the traffic lights on macOS.");
        Grid title = shell.FindControl<Grid>("Titlebar")!;
        var lights = new Canvas { IsHitTestVisible = false };
        for (int i = 0; i < TrafficLights.Length; i++)
        {
            SKColor color = TrafficLights[i];
            var light = new Ellipse
            {
                Width = 12.75, Height = 12.75, StrokeThickness = 0.75,
                Fill = new SolidColorBrush(Color.FromRgb(color.Red, color.Green, color.Blue)),
                Stroke = new SolidColorBrush(Color.FromArgb(65, 0, 0, 0))
            };
            Canvas.SetLeft(light, 20 + i * 20 - light.Width / 2);
            Canvas.SetTop(light, (title.Height - light.Height) / 2);
            lights.Children.Add(light);
        }
        title.Children.Add(lights);
    }

    public static int Capture(string path, int width, double renderScale = 2)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Capture the production macOS title bar on macOS.");
        // Host just the production title row. Attaching MainView itself would also run app-startup tasks.
        var shell = new MainView();
        var root = (Grid)shell.Content!;
        Grid title = shell.FindControl<Grid>("Titlebar")!;
        Border separator = root.Children.OfType<Border>().Single(c => Grid.GetRow(c) == 1);
        root.Children.Remove(title);
        root.Children.Remove(separator);
        var host = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,1"),
            DataContext = TestShell.MainViewModel,
            Children = { title, separator }
        };
        Assert.That(Application.Current!.TryFindResource("MainWindowBackground", ThemeVariant.Dark, out object? background), Is.True);
        var window = new Window
        {
            Width = width, Height = title.Height + 1, Content = host,
            Background = (IBrush)background!, RequestedThemeVariant = ThemeVariant.Dark
        };
        Beutl.Testing.Headless.ControlHost.ConfigureWindow?.Invoke(window);
        try
        {
            window.Show();
            window.SetRenderScaling(renderScale);
            HeadlessTestHelpers.Render(3);
            using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Title bar did not render.");
            frame.Save(path, PngBitmapEncoderOptions.Default);
            // AppKit's traffic lights are outside Avalonia's headless framebuffer.
            // Everything else, including the breadcrumb and actions, comes from MainView's current XAML.
            using SKBitmap bitmap = SKBitmap.Decode(path);
            using var canvas = new SKCanvas(bitmap);
            canvas.Scale((float)renderScale);
            using var fill = new SKPaint { IsAntialias = true };
            using var border = new SKPaint { Color = new SKColor(0, 0, 0, 65), IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 0.75f };
            for (int i = 0; i < TrafficLights.Length; i++)
            {
                fill.Color = TrafficLights[i];
                canvas.DrawCircle(20 + i * 20, (float)title.Height / 2, 6, fill);
                canvas.DrawCircle(20 + i * 20, (float)title.Height / 2, 6, border);
            }
            using SKData png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(path, png.ToArray());
            return (int)Math.Round(window.ClientSize.Height);
        }
        finally
        {
            window.Close();
            host.DataContext = null;
        }
    }
}
