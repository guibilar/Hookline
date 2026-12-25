using Dapper;
using Hookline.Core.Data;
using Hookline.Core.Delivery;
using Hookline.Core.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Hookline.Core;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddHooklineCore(this IServiceCollection services, IConfiguration configuration)
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
        services.AddSingleton<IValidateOptions<HooklineOptions>, OptionsValidator>();
        services.AddOptions<HooklineOptions>().Bind(configuration.GetSection(HooklineOptions.Section)).ValidateOnStart();
        services.AddSingleton(sp => NpgsqlDataSource.Create(sp.GetRequiredService<IOptions<HooklineOptions>>().Value.LimitedConnectionString()));
        services.TryAddSingleton<IHostResolver, DnsHostResolver>();
        services.AddSingleton<Migrator>();
        services.AddSingleton<SecretProtector>();
        services.AddSingleton<AddressGuard>();
        services.AddSingleton<DeliveryQueue>();
        return services;
    }

    public static IServiceCollection AddHooklineWorker(this IServiceCollection services)
    {
        services.AddSingleton<WebhookSender>();
        services.AddHostedService<DeliveryWorker>();
        services.AddHostedService<MaintenanceWorker>();
        return services;
    }

    private sealed class OptionsValidator : IValidateOptions<HooklineOptions>
    {
        public ValidateOptionsResult Validate(string? name, HooklineOptions options) =>
            options.Validate() is { } problem ? ValidateOptionsResult.Fail(problem) : ValidateOptionsResult.Success;
    }
}
