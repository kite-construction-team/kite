using System.Reflection;
using System.Runtime.InteropServices;
using Kite.Core.Storage;
using Kite.Server.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;

if (args.Length > 0 && args[0] is "--version" or "-v" or "version")
{
    string info = typeof(KiteServerEngine).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "1.3.0";
    int plusIdx = info.IndexOf('+');
    Console.WriteLine($"kite-server {(plusIdx > 0 ? info[..plusIdx] : info)} ({RuntimeInformation.RuntimeIdentifier})");
    return;
}

if (args.Length > 0 && args[0] is "--help" or "-h" or "help")
{
    Console.WriteLine("Kite.Server (kite-server) - Kite Edge Server Background Host (.NET 10)");
    Console.WriteLine("Usage: kite-server [--home <path>] [--service-name <name>] [--version] [--help]");
    return;
}

string serviceName = "Kite";
for (int i = 0; i < args.Length - 1; i++)
{
    if (string.Equals(args[i], "--service-name", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(args[i + 1]))
    {
        serviceName = args[i + 1].Trim();
        break;
    }
}

KiteHomeLayout layout = KiteHomeLayout.ResolveFromArgsAndEnv(args);

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options => options.ServiceName = serviceName);
builder.Services.AddSingleton(layout);
builder.Services.AddSingleton<KiteServerEngine>();
builder.Services.AddHostedService<KiteBackgroundHostedService>();

using IHost host = builder.Build();
await host.RunAsync();

public sealed class KiteBackgroundHostedService(
    KiteServerEngine engine,
    IHostApplicationLifetime lifetime) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        engine.StopRequested += OnEngineStopRequested;
        await engine.StartAsync(seedDefaultsIfEmpty: true, cancellationToken).ConfigureAwait(false);
        SystemdNotifier.NotifyReady();
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        engine.StopRequested -= OnEngineStopRequested;
        SystemdNotifier.NotifyStopping();
        await engine.DisposeAsync().ConfigureAwait(false);
    }

    private void OnEngineStopRequested() => lifetime.StopApplication();
}
