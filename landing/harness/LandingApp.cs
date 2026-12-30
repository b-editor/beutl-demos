using System.Globalization;
using System.Linq.Expressions;
using System.Reactive.Concurrency;
using System.Reflection;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Markup.Xaml;
using Beutl.Configuration;
using Beutl.Controls.Styling;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Beutl.Services.StartupTasks;
using Beutl.Services.Tutorials;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.Core;
using FluentAvalonia.Styling;
using ReactiveUI.Avalonia.Reactive;

namespace Beutl.LandingAssets;

// Beutl's own App needs a desktop. This one has the same styles (scripts/landing.py makes LandingApp.axaml from App.axaml)
// and the same services, with settings that are never read from or saved to the user's.
public sealed class LandingApp : Application
{
    private readonly ServiceMap _services = new();
    private readonly FileThumbnailService _thumbnails;
    private IDisposable? _themeService;

    public LandingApp()
    {
        Configuration.ViewConfig.UICulture.Value = CultureInfo.CurrentUICulture;
        Configuration.EditorConfig.FrameCacheMaxSize.Value = 1024;
        // A drag must not hide and hold the real pointer of the machine this runs on.
        Configuration.EditorConfig.EnablePointerLockInProperty.Value = false;
        Configuration.TelemetryConfig.Beutl_Application.Value = false;
        Configuration.TelemetryConfig.Beutl_Logging.Value = false;
        Configuration.TelemetryConfig.Beutl_Api_Client.Value = false;
        Configuration.TelemetryConfig.Beutl_PackageManagement.Value = false;

        Decoders = new DecoderRegistry(Configuration.ExtensionConfig);
        Decoders.Register(new Extensions.AVFoundation.Decoding.AVFDecodingExtension().GetDecoderInfo());
        Fonts = new FontManager(Configuration.FontConfig);
        Templates = new ObjectTemplateService(
            new SceneRenderServices(Fonts, Decoders, Configuration.EditorConfig, Configuration.ProxyStoreConfig));
        _thumbnails = new FileThumbnailService(Decoders, Templates);
        // The update controller asks for the runtime when an update starts, which never happens here.
        Type runtime = Internals.Type("Beutl.Services.AppRuntime");
        Delegate findRuntime = Expression.Lambda(typeof(Func<>).MakeGenericType(runtime), Expression.Constant(null, runtime)).Compile();
        object updates = Internals.Create(Internals.Type("Beutl.Services.AppUpdateController"),
            Configuration.UpdateConfig, Notifications, findRuntime);
        object palettes = Internals.Method(
            typeof(Controls.ControlFonts).Assembly.GetType("Beutl.Controls.PropertyEditors.ColorPaletteService", throwOnError: true)!,
            "CreateDefault").Invoke(null, null)!;
        _services
            .Add(Configuration)
            .Add(Fonts)
            .Add(Decoders)
            .Add<INotificationService>(Notifications)
            // Nothing is registered, so nothing is downloaded.
            .Add(new RuntimeComponentManager())
            .Add(updates.GetType(), updates)
            .Add(Library)
            .Add(Templates)
            .Add(_thumbnails)
            .Add<ITutorialService>(new TutorialServiceHandler(Configuration.TutorialConfig))
            .Add(palettes.GetType(), palettes);
        ExtensionContext = new ExtensionContext(_services);
    }

    public static LandingApp Instance => (LandingApp)Current!;

    public GlobalConfiguration Configuration { get; } = new();

    public FontManager Fonts { get; }

    public DecoderRegistry Decoders { get; }

    public INotificationService Notifications { get; } = new NotificationService();

    public LibraryService Library { get; } = new();

    public ObjectTemplateService Templates { get; }

    public IExtensionContext ExtensionContext { get; }

    // HeadlessUnitTestSession finds this method by its name.
    public static AppBuilder BuildAvaloniaApp()
    {
        OpenALPreload.EnsureLoaded();
        return AppBuilder.Configure<LandingApp>()
            .UseReactiveUI(builder => builder.WithMainThreadScheduler(
                (IScheduler)Internals.Type("Beutl.Helpers.UiThreadScheduler").GetProperty("Instance")!.GetValue(null)!))
            .UseSkia()
            .UseUiFonts(CultureInfo.CurrentUICulture)
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        FAUISettings.SetAnimationsEnabledAtAppLevel(false);
        Internals.Method(typeof(App), "RegisterBundledEngineFonts").Invoke(null, [Fonts]);
        Type theme = Internals.Type("Beutl.Services.ThemeService");
        _themeService = (IDisposable)Internals.Create(theme,
            Styles.OfType<FluentAvaloniaTheme>().Single(), Configuration.ViewConfig, ExtensionContext);
        Internals.Method(theme, "Start").Invoke(_themeService, null);
    }

    public override void RegisterServices()
    {
        base.RegisterServices();
        // What the desktop shares with its UI tests: property editors, the library, the nodes and the UI scheduler.
        Internals.Method(typeof(App), "RegisterProcessServices").Invoke(null, [Library, null, null]);
        foreach (var extension in LoadPrimitiveExtensionTask.PrimitiveExtensions)
            extension.Load(ExtensionContext);
    }

    public MainViewModel CreateMainViewModel() => new(_services, string.Empty);

    // A window has no owner to take the services from, so the desktop sets them on each one it opens.
    public void SetHostServices(AvaloniaObject window)
        => Internals.Method(Internals.Type("Beutl.Helpers.HostServices"), "SetFrom").Invoke(null, [window, _services]);

    public void Stop()
    {
        _themeService?.Dispose();
        _thumbnails.Dispose();
        Templates.Dispose();
        Library.Dispose();
    }

    // The handlers that App.axaml names in its menu.
    private void AboutBeutlClicked(object? sender, EventArgs args) { }

    private void OpenSettingsClicked(object? sender, EventArgs args) { }

    private sealed class ServiceMap : IServiceProvider
    {
        private readonly Dictionary<Type, object> _services = [];

        public ServiceMap Add<T>(T service) where T : class => Add(typeof(T), service);

        public ServiceMap Add(Type type, object service)
        {
            _services.Add(type, service);
            return this;
        }

        public object? GetService(Type serviceType) => _services.GetValueOrDefault(serviceType);
    }
}

// Members of the desktop app that are not public. Each lookup names what is missing after an update of Beutl.
internal static class Internals
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    public static Type Type(string name)
        => typeof(App).Assembly.GetType(name) ?? throw new InvalidOperationException($"Beutl no longer has {name}.");

    public static MethodInfo Method(Type type, string name, params Type[] parameters)
        => (parameters.Length == 0 ? type.GetMethod(name, All) : type.GetMethod(name, All, parameters))
            ?? throw new InvalidOperationException($"Beutl no longer has {type.FullName}.{name}.");

    public static T Property<T>(object instance, string name)
        => (T)(instance.GetType().GetProperty(name, All)
            ?? throw new InvalidOperationException($"Beutl no longer has {instance.GetType().FullName}.{name}.")).GetValue(instance)!;

    public static T Field<T>(object instance, string name)
    {
        // A type does not list the private fields of its base types.
        for (Type? type = instance.GetType(); type != null; type = type.BaseType)
        {
            if (type.GetField(name, All | BindingFlags.DeclaredOnly) is { } field)
                return (T)field.GetValue(instance)!;
        }
        throw new InvalidOperationException($"Beutl no longer has {instance.GetType().FullName}.{name}.");
    }

    // A parameter of a primary constructor is kept in a field with a name of its own.
    public static void SetField(object instance, string name, object value)
        => (instance.GetType().GetFields(All).SingleOrDefault(field => field.Name == name || field.Name == $"<{name}>P")
            ?? throw new InvalidOperationException($"Beutl no longer has {instance.GetType().FullName}.{name}.")).SetValue(instance, value);

    public static object Create(Type type, params object?[] args)
        => Activator.CreateInstance(type, All & ~BindingFlags.Static, null, args, null)!;
}
