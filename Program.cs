using Serilog;
using Secs4Net;
using SecsHostApp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// 1. Configure Serilog before the builder starts
// Configure Serilog with File Size Limits
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Debug()
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File("logs/secs_host_.log",
        rollingInterval: RollingInterval.Day, // New file every day
        rollOnFileSizeLimit: true,            // Create new file if size limit reached
        fileSizeLimitBytes: 100_000_000,      // 100 MB limit
        retainedFileCountLimit: 31,           // Keep 31 days of history
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
    .CreateLogger();

try
{
    var builder = Host.CreateApplicationBuilder(args);

    // 2. Replace default logging with Serilog
    builder.Logging.ClearProviders();
    builder.Logging.AddSerilog();

    // 3. SECS/GEM Configuration
    builder.Services.Configure<SecsGemOptions>(builder.Configuration.GetSection("secs4net"));

    // 4. Register SECS Services
    builder.Services.AddSingleton<ISecsGemLogger, SecsLogger>();
    builder.Services.AddSingleton<ISecsConnection, HsmsConnection>();
    builder.Services.AddSingleton<ISecsGem, SecsGem>();

    // 5. Register Worker
    builder.Services.AddHostedService<Worker>();

    var host = builder.Build();

    Log.Information("Application Starting Up...");
    host.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "The application failed to start correctly.");
}
finally
{
    // Important: Ensure logs are written to disk before closing
    Log.CloseAndFlush();
}