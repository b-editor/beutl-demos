using System.Collections;
using System.Reflection;
using Beutl.Api.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.StartupTasks;
using Beutl.ViewModels;

namespace Beutl.LandingAssets;

// A project, open in the editor. It is closed without saving.
internal sealed class OpenedProject : IAsyncDisposable
{
    private readonly MainViewModel _main;
    private readonly ProjectService _projects;
    private readonly EditorService _editors;

    private OpenedProject(MainViewModel main)
    {
        _main = main;
        _projects = Internals.Property<ProjectService>(main, "ProjectService");
        _editors = Internals.Property<EditorService>(main, "EditorService");
    }

    public Scene Scene { get; private set; } = null!;

    public EditViewModel Editor { get; private set; } = null!;

    public ProjectService Projects => _projects;

    public EditorService Editors => _editors;

    public string File { get; private set; } = null!;

    /// <summary>The fonts of the machine, and those in the folder of the project.</summary>
    public FontManager Fonts => _projects.ProjectFonts!;

    public static async Task<OpenedProject> OpenAsync(Job job, IReadOnlyDictionary<string, string> names)
    {
        MainViewModel main = LandingApp.Instance.CreateMainViewModel();
        var extensions = Internals.Property<ExtensionProvider>(main, "ExtensionProvider");
        Internals.Method(typeof(ExtensionProvider), "AddExtensions").Invoke(extensions, [0, LoadPrimitiveExtensionTask.PrimitiveExtensions]);
        foreach (ViewExtension extension in LoadPrimitiveExtensionTask.PrimitiveExtensions.OfType<ViewExtension>())
            main.ContextCommandManager!.Register(extension);

        var opened = new OpenedProject(main);
        opened.File = job.Project;
        await opened._projects.OpenProject(job.Project);
        Project project = opened._projects.CurrentProject.Value ?? throw new FileNotFoundException("The project did not open.", job.Project);
        opened.Scene = project.Items.OfType<Scene>().Single();
        opened._editors.ActivateTabItem(opened.Scene);
        CaptureWindow.Settle();
        opened.Editor = (EditViewModel)opened._editors.SelectedTabItem.Value!.Context.Value!;
        opened.Selected = job.Element is null ? null : opened.Scene.Children
            .Where(element => element.Name.Value == job.Element)
            // Several elements can have the name: the one on screen at that time comes first.
            .OrderByDescending(element => element.Range.Contains(MediaTime.FromSeconds(job.At)))
            .FirstOrDefault() ?? throw new InvalidOperationException($"No element is called {job.Element}.");
        opened._follow = [.. opened.Scene.Children.Where(element => job.Follow?.Contains(element.Name.Value) == true)];
        opened.Rename(names);
        return opened;
    }

    public Element? Selected { get; private set; }

    private Element[] _follow = [];

    /// <summary>The element of Job.Follow that began last, or the first one before any has begun. Of several, the one on the lowest layer.</summary>
    public Element? ToFollow(MediaTime time)
        => _follow.Where(element => element.Range.Contains(time)).OrderByDescending(element => element.Start.Value).ThenBy(element => element.ZIndex.Value).FirstOrDefault()
            ?? _follow.OrderBy(element => element.Start.Value).ThenBy(element => element.ZIndex.Value).FirstOrDefault();

    /// <summary>The first object of a type below an element that fits.</summary>
    public static T Find<T>(Element element, Func<T, bool>? fits = null) where T : class
        => Below([element]).OfType<T>().FirstOrDefault(fits ?? (_ => true))
            ?? throw new InvalidOperationException($"{element.Name.Value} has no {typeof(T).Name} that fits.");

    public async ValueTask DisposeAsync()
    {
        MethodInfo close = Internals.Method(typeof(EditorService), "CloseTabItem", typeof(EditorTabItem), typeof(bool));
        foreach (EditorTabItem tab in _editors.TabItems.ToArray())
            await (ValueTask)close.Invoke(_editors, [tab, false])!;
        await (Task)Internals.Method(typeof(ProjectService), "CloseProjectAsync").Invoke(_projects, [CancellationToken.None])!;
        _main.Dispose();
        CaptureWindow.Settle();
    }

    // A name can be another one in a single project: "lyric/影" is a letter of the lyrics, and elsewhere it is a shadow.
    private void Rename(IReadOnlyDictionary<string, string> names)
    {
        string work = Path.GetFileNameWithoutExtension(File);
        foreach (CoreObject item in Below(Scene.Children).OfType<CoreObject>().ToArray())
        {
            if (item.Name.Value is { } name
                && (names.TryGetValue($"{work}/{name}", out string? translated) || names.TryGetValue(name, out translated)))
                item.Name.Value = translated;
        }
    }

    // Everything that the objects are made of: children, values of properties, animations and nodes.
    private static IEnumerable<object> Below(IEnumerable<object> roots)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<object>(roots);
        while (queue.TryDequeue(out object? item))
        {
            if (!seen.Add(item)) continue;
            yield return item;
            if (item is EngineObject engine)
            {
                foreach (object property in engine.Properties)
                {
                    Enqueue(Member(property, "CurrentValue"));
                    Enqueue(Member(property, "Value"));
                    Enqueue(Member(property, "Animation"));
                }
            }
            if (item is IEnumerable list and not string)
                foreach (object? child in list) Enqueue(child);
            if (item is GraphModel graph)
                foreach (object node in graph.Nodes) Enqueue(node);
            if (item is IHierarchical parent)
                foreach (object child in parent.HierarchicalChildren) Enqueue(child);
        }

        void Enqueue(object? value)
        {
            if (value is not null and not string && !value.GetType().IsValueType)
                queue.Enqueue(value);
        }

        static object? Member(object property, string name)
        {
            try
            {
                return property.GetType().GetProperties().FirstOrDefault(member => member.Name == name)?.GetValue(property);
            }
            catch (TargetInvocationException)
            {
                // Some properties have no value of their own.
                return null;
            }
        }
    }
}
