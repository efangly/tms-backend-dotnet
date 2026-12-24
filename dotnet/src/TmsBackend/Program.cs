using System.Globalization;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging.EventLog;
using TmsBackend.Config;
using TmsBackend.Data;
using TmsBackend.Endpoints;
using TmsBackend.Json;
using TmsBackend.Infrastructure;
using TmsBackend.Logging;
using TmsBackend.Reports;
using TmsBackend.Services;
using TmsBackend.Transport;
using TmsBackend.Transport.Serial;
using TmsBackend.Update;

const string ServiceName = "TMSBackend";

// A th-TH machine would otherwise format years in the Buddhist calendar (2569)
// and use locale date separators; Go always used fixed invariant formats.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

if (args is ["--version"] or ["-v"])
{
    Console.WriteLine(AppVersion.Value);
    return 0;
}

if (args is [ApplyUpdateCommand.Name, ..])
    return ApplyUpdateCommand.Run(args);

StartupDiag.Write("[1/4] main() started");

// Remember the launch directory before switching to the exe directory: under
// `dotnet run` the exe lives in bin/, so .env falls back to the launch dir.
var launchDir = Environment.CurrentDirectory;
var exeDir = AppContext.BaseDirectory;
try
{
    // Services start in C:\Windows\System32; relative paths (logs/, archives/) must resolve next to the exe.
    Directory.SetCurrentDirectory(exeDir);
    StartupDiag.Write("[2/4] Working directory set OK");
}
catch (Exception e)
{
    StartupDiag.Write($"[ERROR] could not change to exe directory: {e.Message}");
}

var envPath = EnvFile.Load(exeDir, launchDir);
StartupDiag.Write(envPath != null ? $"[3/4] .env loaded OK ({envPath})" : "[WARN] .env not found");

var configWarnings = new List<string>();
var options = AppOptions.FromEnvironment(configWarnings.Add);

if (args is ["probe", ..])
    return await ProbeCommand.RunAsync(args, options);
if (args is ["check-env"])
    return await CheckEnvCommand.RunAsync(options, envPath, configWarnings);
if (args is ["rebuild-manifest", ..])
    return await RebuildManifestCommand.RunAsync(args, options);
if (args is ["archive-table", ..])
    return await ArchiveTableCommand.RunAsync(args, options);

var isService = WindowsServiceHelpers.IsWindowsService();
StartupDiag.Write($"[4/4] Starting {(isService ? "service" : "console")} on port {options.Port}");

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = exeDir,
});

builder.Services.AddWindowsService(o => o.ServiceName = ServiceName);
builder.Services.Configure<HostOptions>(o =>
{
    // Same budget as cleanup() in main.go before it force-exits.
    o.ShutdownTimeout = TimeSpan.FromSeconds(15);
    // A crashing background loop must not stop the whole app (Go: recover()).
    o.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
});

builder.Logging.ClearProviders();
builder.Logging.SetMinimumLevel(LogLevel.Information);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "yyyy/MM/dd HH:mm:ss ";
});
var logDir = Path.Combine(exeDir, "logs");
foreach (var (prefix, level) in new[] { ("error", LogLevel.Error), ("app", LogLevel.Information) })
{
    builder.Logging.AddProvider(new FileLoggerProvider(logDir, prefix, level,
        options.LogRetentionDays, options.LogMaxFileMb * 1024L * 1024L));
}
if (options.LogStreamEnabled)
{
    var logStream = new LogStreamProvider();
    builder.Logging.AddProvider(logStream);
    builder.Services.AddSingleton(logStream);
}
if (isService && OperatingSystem.IsWindows())
{
    builder.Logging.AddEventLog(new EventLogSettings { SourceName = ServiceName });
    builder.Logging.AddFilter<EventLogLoggerProvider>(level => level >= LogLevel.Warning);
}

builder.WebHost.ConfigureKestrel(k => k.ListenAnyIP(options.Port));

builder.Services.AddSingleton(options);
// First hosted service: it must finish before anything else starts.
builder.Services.AddHostedService<StartupGuard>();
builder.Services.AddSingleton<AppReadiness>();
builder.Services.AddSingleton<Db>();
builder.Services.AddSingleton<IMachineRepository, MachineRepository>();
builder.Services.AddSingleton<ITempLogRepository, TempLogRepository>();
builder.Services.AddSingleton<ITempErrorRepository, TempErrorRepository>();
builder.Services.AddSingleton<IArchiveRepository, ArchiveRepository>();
builder.Services.AddSingleton<TcpProbeClient>();
builder.Services.AddSingleton<SerialService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SerialService>());
builder.Services.AddSingleton<IProbeRequester, ProbeRequester>();
builder.Services.AddSingleton<IDbPing>(sp => sp.GetRequiredService<Db>());
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<EventHub>();
builder.Services.AddHttpClient<ILegacyApi, LegacyApiService>(c => c.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton<MqttService>();
builder.Services.AddSingleton<IMqttPublisher>(sp => sp.GetRequiredService<MqttService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<MqttService>());
builder.Services.AddSingleton<PollingService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PollingService>());
builder.Services.AddSingleton<ArchiveService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ArchiveService>());
builder.Services.AddSingleton(new ReportJobOptions { LogoPath = options.LogoPath });
builder.Services.AddSingleton<IReportSourceFactory, DbReportSourceFactory>();
builder.Services.AddSingleton<ReportJobManager>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ReportJobManager>());
builder.Services.AddSingleton<IBusyCheck>(sp => sp.GetRequiredService<ReportJobManager>());
builder.Services.AddSingleton<IBusyCheck>(sp => sp.GetRequiredService<ArchiveService>());
builder.Services.AddSingleton(UpdateConfig.From(options, AppVersion.Value, exeDir, ServiceName, isService));
builder.Services.AddSingleton<IUpdateLauncher, UpdateLauncher>();
builder.Services.AddSingleton(new ReleaseClient(UpdateConfig.CreateHttpClient(AppVersion.Value)));
builder.Services.AddSingleton<UpdateService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<UpdateService>());
// Fiber cors.New() defaults: any origin, common methods.
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));
builder.Services.ConfigureHttpJsonOptions(o => GoJson.Configure(o.SerializerOptions));
builder.Services.AddHostedService<StartupWorker>();

var app = builder.Build();
var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("TmsBackend");

AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    StartupDiag.Write($"[FATAL] unhandled exception: {e.ExceptionObject}");
    logger.LogCritical(e.ExceptionObject as Exception, "Unhandled exception");
};
TaskScheduler.UnobservedTaskException += (_, e) =>
{
    logger.LogError(e.Exception, "Unobserved task exception");
    e.SetObserved();
};

app.UseTmsRequestLogging();
app.UseCors();
app.MapTmsApi();
// Once serving, confirm a just-installed update to the updater.
app.Lifetime.ApplicationStarted.Register(() => UpdateService.MarkHealthy(exeDir, AppVersion.Value, logger));

if (!isService)
{
    try { Console.Title = $"TMS Backend {AppVersion.Value} - port {options.Port}"; }
    catch (IOException) { /* no console window (output redirected) */ }
}

logger.LogInformation("TMS Backend version: {Version}", AppVersion.Value);
logger.LogInformation("Working directory: {Dir}", Environment.CurrentDirectory);
logger.LogInformation("Mode: {Mode}", isService ? "Windows Service" : "Console (press Ctrl+C to stop)");
if (envPath == null)
    logger.LogWarning(".env not found next to the exe or in {LaunchDir}; using environment/defaults", launchDir);
else
    logger.LogInformation("Loaded config from {Path}", envPath);
foreach (var w in configWarnings)
    logger.LogWarning("{Warning}", w);
foreach (var ip in Startup.LocalIPv4())
    logger.LogInformation("Local IP: {Ip}", ip);
logger.LogInformation("========================================");
logger.LogInformation("Starting TMS Backend Server on port {Port}", options.Port);
logger.LogInformation("========================================");

try
{
    await app.RunAsync();
    logger.LogInformation("Shutdown complete");
    return 0;
}
catch (Exception e)
{
    // Typically "address already in use" when PORT is taken.
    logger.LogCritical(e, "Failed to start server on port {Port}", options.Port);
    StartupDiag.Write($"[FATAL] {e.Message}");
    // A taken port or a second instance is the machine's state, not a bad binary.
    if (e is IOException or AnotherInstanceException)
        UpdateService.MarkHealthy(exeDir, AppVersion.Value, logger);
    return 1;
}
