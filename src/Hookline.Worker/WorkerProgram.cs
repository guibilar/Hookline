using Hookline.Core;
using Hookline.Core.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Hookline.Worker;

public static class WorkerProgram
{
    public static async Task Main(string[] args)
    {
        using var host = Build(args);
        await host.Services.GetRequiredService<Migrator>().RunAsync();
        await host.RunAsync();
    }

    public static IHost Build(string[] args, Action<HostApplicationBuilder>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddHooklineTelemetry("hookline-worker");
        configure?.Invoke(builder);
        builder.Services.AddHooklineCore(builder.Configuration);
        builder.Services.AddHooklineWorker();
        return builder.Build();
    }
}
