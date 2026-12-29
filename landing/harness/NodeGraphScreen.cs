using System.Diagnostics;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.NodeGraphTab.Views;
using Beutl.Editor.Services;
using Beutl.Media.Source;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using BitmapView = Beutl.Controls.BitmapView;

namespace Beutl.LandingAssets;

// The node graph of an effect, without the grid of its tab: on the page the nodes lie over the film that they make.
internal sealed class NodeGraphScreen
{
    private readonly GraphModel _graph;
    private readonly CaptureWindow _window;
    private readonly IEditorClock _clock;
    private readonly Job _job;
    private readonly PreviewNode[] _previews;

    private NodeGraphScreen(GraphModel graph, CaptureWindow window, IEditorClock clock, Job job)
    {
        (_graph, _window, _clock, _job) = (graph, window, clock, job);
        _previews = [.. graph.Nodes.OfType<PreviewNode>()];
    }

    public static async Task CaptureAsync(EditViewModel editor, Element element, IEditorClock clock, Job job)
    {
        GraphModel graph = OpenedProject.Find<NodeGraphFilterEffect>(element).Model.Value!;
        foreach ((GraphNode node, double[] place) in graph.Nodes.Zip(job.Places ?? []))
        {
            node.Position.Value = (place[0], place[1]);
            node.EditorSize.Value = new NodeEditorSize(place[2]);
        }
        using var model = new NodeGraphViewModel(graph, editor);
        using var window = new CaptureWindow(new NodeGraphView { DataContext = model }, job.Width, job.Height);
        window.All<NodeGraphBackground>().Single().IsVisible = false;
        await Task.Delay(1000);
        var screen = new NodeGraphScreen(graph, window, clock, job);
        if (job.Film)
            await screen.SavePicturesAsync();
        else
            await screen.SaveAsync();
    }

    private async Task SaveAsync()
    {
        var pictures = new Ref<Media.Bitmap>[_previews.Length];
        await ForEachPreviewAsync(async index =>
        {
            await _window.WaitUntilStableAsync();
            pictures[index] = TakeFrame(index);
        });
        await _window.WaitUntilStableAsync();
        for (int index = 0; index < pictures.Length; index++)
            Monitor(index).Value = pictures[index];
        await _window.SaveAsync(_job.Output);
    }

    // What the previews show in every frame of the film.
    private async Task SavePicturesAsync()
    {
        Directory.CreateDirectory(_job.Output);
        await ForEachPreviewAsync(async index =>
        {
            BitmapView? view = null;
            for (int frame = 0; frame / _job.FrameRate < _job.To; frame++)
            {
                Ref<Media.Bitmap>? last = Monitor(index).Value, taken;
                _clock.Seek(MediaTime.FromSeconds(frame / _job.FrameRate));
                // On a busy machine the picture comes late, and would be missing or be the one of the last frame.
                var time = Stopwatch.StartNew();
                do
                {
                    if (time.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("A preview was not drawn.");
                    CaptureWindow.Settle();
                    await Task.Delay(50);
                }
                while (frame > 0 && Monitor(index).Value == last);
                do
                {
                    await Task.Delay(100);
                    await _window.WaitUntilDrawnAsync();
                    Monitor(index).Value = taken = TakeFrame(index);
                    CaptureWindow.Settle();
                    view ??= _window.All<GraphNodeView>().Single(node => (node.DataContext as GraphNodeViewModel)?.GraphNode == _previews[index])
                        .GetVisualDescendants().OfType<BitmapView>().Single();
                    // The height of the view changes by a pixel as the footage moves, but a film needs pictures of one size.
                    int width = (int)Math.Round(view.Bounds.Width * 2);
                    var size = new PixelSize(width, width * 9 / 16);
                    using var picture = new RenderTargetBitmap(size, new Vector(192, 192));
                    picture.Render(view);
                    picture.Save(Path.Combine(_job.Output, $"{index}-{frame:000}.png"));
                }
                while (Monitor(index).Value != taken);
            }
        });
    }

    // The footage is larger than the frame, and moves in it. What is outside is not drawn, and would be a margin around the picture.
    private Ref<Media.Bitmap> TakeFrame(int index)
    {
        Media.Bitmap picture = Monitor(index).Value?.Value ?? throw new InvalidOperationException("A preview is empty.");
        int[] columns = [.. Enumerable.Range(0, picture.Width).Where(x => IsDrawn(x, picture.Height / 2))];
        int[] rows = [.. Enumerable.Range(0, picture.Height).Where(y => IsDrawn(picture.Width / 2, y))];
        if (columns.Length == 0) throw new InvalidOperationException("A preview is empty.");
        return Ref<Media.Bitmap>.Create(picture.ExtractSubset(new(columns[0], rows[0], columns.Length, rows.Length)));

        // Four halves for every pixel, and the last is how opaque it is.
        bool IsDrawn(int x, int y) => (float)picture.GetRow<Half>(y)[x * 4 + 3] > .5f;
    }

    // In this Beutl a preview shows a pass only if it is the last one before the output of the graph, and is empty for the
    // passes before it. So the input of each preview is the output of the graph for as long as its picture is taken.
    private async Task ForEachPreviewAsync(Func<int, Task> take)
    {
        IInputPort output = _graph.Nodes.OfType<OutputNode>().Single().Items.OfType<IInputPort>().Single();
        IOutputPort whole = SourceOf(output);
        for (int index = 0; index < _previews.Length; index++)
        {
            Connect(SourceOf(_previews[index].Input));
            await take(index);
        }
        Connect(whole);

        void Connect(IOutputPort source)
        {
            _graph.Disconnect(output.Connection.Value.Value!);
            _graph.Connect(output, source);
        }

        static IOutputPort SourceOf(IInputPort input) => (IOutputPort)input.Connection.Value.Value!.Output.Value.Value!;
    }

    private NodeMonitor<Ref<Media.Bitmap>?> Monitor(int index) => _previews[index].Items.OfType<NodeMonitor<Ref<Media.Bitmap>?>>().Single();
}
