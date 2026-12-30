using System.Diagnostics;
using System.Runtime.InteropServices;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;

namespace Beutl.LandingAssets;

internal static class FilmRenderer
{
    /// <summary>Renders the scene as Beutl exports it: every frame as an MP4 (film), or the frame at one time as a PNG (still).</summary>
    public static async Task RenderAsync(OpenedProject project, Job job)
    {
        Scene scene = project.Scene;
        if (job.Only is { } only)
        {
            foreach (Element element in scene.Children)
                element.IsEnabled.Value = only.Contains(element.Name.Value);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(job.Output)!);
        SceneRenderer renderer = await RenderThread.Dispatcher.InvokeAsync(
            () => ExportRendererFactory.Create(scene, project.Fonts, LandingApp.Instance.Decoders, job.RenderScale));
        try
        {
            if (job.Kind == "still")
            {
                await RenderThread.Dispatcher.InvokeAsync(() =>
                {
                    using Bitmap frame = Render(renderer, MediaTime.FromSeconds(job.At));
                    frame.Save(job.Output + ".png", EncodedImageFormat.Png);
                });
                return;
            }

            Rational rate = scene.FrameRate.Value;
            long frames = scene.Duration.Value.ToFrame(rate, MidpointRounding.AwayFromZero);
            using Process ffmpeg = Encode(job.Output + ".mp4", scene, rate, job.RenderScale);
            for (long number = 0; number < frames; number++)
            {
                MediaTime time = MediaTime.FromFrames(number, rate);
                await WriteAsync(ffmpeg, renderer, time);
            }
            await FinishAsync(ffmpeg);
        }
        finally
        {
            await RenderThread.Dispatcher.InvokeAsync(renderer.Dispose);
        }
    }

    /// <summary>A frame of the scene. Call it on the render thread.</summary>
    public static Bitmap Render(SceneRenderer renderer, MediaTime time)
    {
        renderer.Render(renderer.Compositor.EvaluateGraphics(time));
        using Bitmap frame = renderer.Snapshot();
        return frame.Convert(BitmapColorType.Bgra8888, colorSpace: BitmapColorSpace.Srgb);
    }

    public static async Task WriteAsync(Process ffmpeg, SceneRenderer renderer, MediaTime time)
    {
        byte[] pixels = await RenderThread.Dispatcher.InvokeAsync(() =>
        {
            using Bitmap frame = Render(renderer, time);
            return MemoryMarshal.AsBytes(frame.GetPixelSpan()).ToArray();
        });
        await ffmpeg.StandardInput.BaseStream.WriteAsync(pixels);
    }

    public static async Task FinishAsync(Process ffmpeg)
    {
        ffmpeg.StandardInput.Close();
        await ffmpeg.WaitForExitAsync();
        if (ffmpeg.ExitCode != 0)
            throw new InvalidOperationException("FFmpeg could not encode the film.");
    }

    // Close to lossless, and still a file that Beutl can open: the reel is cut from these films.
    public static Process Encode(string output, Scene scene, Rational rate, float scale)
    {
        PixelSize size = scene.FrameSize.Value;
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("BEUTL_DEMO_FFMPEG") ?? "ffmpeg") { RedirectStandardInput = true };
        foreach (string argument in new[]
        {
            "-hide_banner", "-loglevel", "error", "-y", "-f", "rawvideo", "-pixel_format", "bgra",
            "-video_size", $"{size.Width * scale}x{size.Height * scale}", "-framerate", $"{rate.Numerator}/{rate.Denominator}", "-i", "pipe:0",
            // The frames are sRGB. Both the filter and the encoder have to know, or the file does not say so.
            "-vf", $"scale={size.Width}:{size.Height}:flags=lanczos:in_range=pc:out_range=tv:out_color_matrix=bt709,"
                + "setparams=range=tv:color_primaries=bt709:color_trc=iec61966-2-1:colorspace=bt709",
            "-c:v", "libx264", "-preset", "fast", "-crf", "10", "-pix_fmt", "yuv420p",
            "-color_range", "tv", "-color_primaries", "bt709", "-color_trc", "iec61966-2-1", "-colorspace", "bt709",
            "-movflags", "+faststart", output,
        }) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("FFmpeg did not start.");
    }
}
