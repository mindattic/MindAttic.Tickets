using MindAttic.Components.Electron.Host;
using MindAttic.Tickets;
using MindAttic.Tickets.Desktop;
using MindAttic.Tickets.Desktop.Bus;
using MindAttic.Tickets.Desktop.Data;
using MindAttic.Tickets.Desktop.ViewModels;
using MindAttic.Tickets.UiHost;
using Serilog;

// MindAttic.Tickets.UiHost.exe (M.TIX-T913): Tickets Desktop's model, headless, for the Electron app. One per Windows user; a
// second start exits 0. Clients find it through %LOCALAPPDATA%\MindAttic\Tickets\uihost.json. --root DIR picks the workspace.
TicketsLog.Start("UiHost");
var log = TicketsLog.For("App");
AppDomain.CurrentDomain.UnhandledException += (_, e) => log.Fatal(e.ExceptionObject as Exception, "Unhandled");
TaskScheduler.UnobservedTaskException += (_, e) => log.Error(e.Exception, "Unobserved task exception");

try
{
    var at = Array.FindIndex(args, a => a.Equals("--root", StringComparison.OrdinalIgnoreCase));
    var root = at >= 0 && at + 1 < args.Length ? args[at + 1] : Workspace.DefaultRoot;

    var builder = WebApplication.CreateBuilder(args);
    // The host's own log lines join TicketsLog's, under MindAttic.Tickets: the kit's logger would open a second log named after AppName.
    builder.Logging.ClearProviders();
    builder.Logging.AddSerilog(dispose: false);
    builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
    builder.AddElectronHost(host =>
    {
        host.AppName = DesktopSettings.AppId; // the folder of the discovery file
        host.SingleInstance = true;           // a second host would take over the first one's discovery file
        host.UseMindAtticLog = false;
    });
    builder.Services.AddSingleton(_ => DesktopSettings.Load());
    builder.Services.AddSingleton<ModelThread>();
    builder.Services.AddSingleton(services => new MainViewModel(new TicketStore(root), services.GetRequiredService<DesktopSettings>()));
    // Not announced: Tickets Desktop is the app that opens a ticket, and this process has no window to show one in.
    builder.Services.AddSingleton(_ => new AppBusClient(announce: false));
    builder.Services.AddSingleton<ModelState>();
    builder.Services.AddHostedService<ModelService>();

    await using var app = builder.Build();
    if (!app.Services.GetRequiredService<IElectronHostInfo>().IsPrimary)
    {
        log.Information("Another UiHost is running; this one exits");
        return 0;
    }
    app.MapElectronHost();
    log.Information("Started {Version} on {Root}", typeof(ModelService).Assembly.GetName().Version, root);
    await app.RunAsync();
    return 0;
}
catch (Exception ex)
{
    log.Fatal(ex, "UiHost failed to start or run");
    return 1;
}
finally
{
    TicketsLog.Stop();
}
