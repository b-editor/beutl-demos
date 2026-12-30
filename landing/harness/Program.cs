using System.Globalization;
using System.Text.Json;
using Avalonia.Headless;
using Beutl.Testing.Headless;

namespace Beutl.LandingAssets;

// Runs the jobs of a request file in one session of the app: screens as SVG, and films as frames for FFmpeg.
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine("Expected a request file.");
            return 1;
        }

        Request request = JsonSerializer.Deserialize<Request>(File.ReadAllText(args[0]), JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("The request file is empty.");
        // The app reads its language when it starts, so a request has one.
        CultureInfo culture = CultureInfo.GetCultureInfo(request.Culture);
        CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.CurrentUICulture = CultureInfo.DefaultThreadCurrentUICulture = culture;

        var failed = new List<string>();
        BeutlHomeIsolation.Begin("beutl-landing-assets");
        try
        {
            await using var session = HeadlessUnitTestSession.StartNew(typeof(LandingApp), AvaloniaTestIsolationLevel.PerAssembly);
            using var timeout = new CancellationTokenSource(TimeSpan.FromHours(2));
            await session.Dispatch(async () =>
            {
                foreach (Job job in request.Jobs)
                {
                    var time = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        await using var project = await OpenedProject.OpenAsync(job, request.Names ?? []);
                        if (job.Kind == "agent")
                            await AgentFilm.RecordAsync(project, job);
                        else if (job.Kind is "film" or "still")
                            await FilmRenderer.RenderAsync(project, job);
                        else
                            await Screens.CaptureAsync(project, job);
                        // scripts/landing_tools/beutl.py reads this line.
                        Console.WriteLine(FormattableString.Invariant($"{request.Culture} {job.Id} {time.Elapsed.TotalSeconds:0.0} s"));
                    }
                    catch (Exception exception)
                    {
                        // The jobs do not depend on each other: one run finds every one that needs a fix.
                        Console.Error.WriteLine($"{request.Culture} {job.Id}: {exception}");
                        failed.Add(job.Id);
                    }
                }
                LandingApp.Instance.Stop();
                return 0;
            }, timeout.Token);
        }
        finally
        {
            BeutlHomeIsolation.End();
        }

        if (failed.Count == 0) return 0;
        Console.Error.WriteLine($"Failed in {request.Culture}: {string.Join(", ", failed)}");
        return 1;
    }
}

/// <param name="Culture">The language of the app.</param>
/// <param name="Names">What elements, 3D objects and nodes are called in this language, by the name in the project.</param>
internal sealed record Request(string Culture, Job[] Jobs, Dictionary<string, string>? Names = null);

internal sealed record Job
{
    public required string Id { get; init; }

    /// <summary>editor, play, drag, properties, library, grading, scope, graph, nodes, agent, film or still.</summary>
    public required string Kind { get; init; }

    public required string Project { get; init; }

    /// <summary>The files to write, without an extension; a folder for play and drag.</summary>
    public required string Output { get; init; }

    /// <summary>The selected element, by the name in the project.</summary>
    public string? Element { get; init; }

    /// <summary>The time of the playhead in seconds.</summary>
    public double At { get; init; }

    public int Width { get; init; } = 1600;

    public int Height { get; init; } = 900;

    /// <summary>The height of the upper row, as a part of the window.</summary>
    public float? Split { get; init; }

    public float TimelineScale { get; init; } = 0.535f;

    /// <summary>0 elements, 1 effects, 2 transitions, 3 audio, 4 easings.</summary>
    public int? LibraryTab { get; init; }

    /// <summary>The heading of a group of properties to open.</summary>
    public string? Expand { get; init; }

    public string? Scope { get; init; }

    /// <summary>For graph: the animation with at least this many keyframes, after skipping some.</summary>
    public int KeyFrames { get; init; } = 2;

    public int Skip { get; init; }

    /// <summary>For play: the last moment and the frames per second.</summary>
    public double To { get; init; }

    public double FrameRate { get; init; }

    /// <summary>For play: the first moment, when it is not the one of the still.</summary>
    public double? From { get; init; }

    /// <summary>For play: of these elements, by the name in the project, the one that began last is the selected one.</summary>
    public string[]? Follow { get; init; }

    /// <summary>For nodes: the left, the top and the width of every node, in the order of the project, in place of its own.</summary>
    public double[][]? Places { get; init; }

    /// <summary>What happens after the still: scroll, grading, equalizer, library or easings.</summary>
    public string? Motion { get; init; }

    /// <summary>For the library: also the frames that its entries play.</summary>
    public bool Pictures { get; init; }

    /// <summary>For drag: the name of the field in this language, how far to go, and pixels per step.</summary>
    public string? Field { get; init; }

    public float Goal { get; init; }

    public double Step { get; init; }

    /// <summary>For agent: the folder with what an agent did to make a teaser, and the sound and the font that it used.</summary>
    public string? Assets { get; init; }

    /// <summary>For agent: what is said, and the names of the elements, in this language.</summary>
    public Dictionary<string, string>? Texts { get; init; }

    /// <summary>For agent and nodes: what the previews show as a film, instead of what is around them.</summary>
    public bool Film { get; init; }

    /// <summary>For film: pixels per unit while rendering. FFmpeg scales the frames back to the size of the scene.</summary>
    public float RenderScale { get; init; } = 1;

    /// <summary>For film and still: only the elements with these names, on a transparent ground.</summary>
    public string[]? Only { get; init; }
}
