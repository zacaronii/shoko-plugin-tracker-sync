// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Plugin;

namespace Shoko.Plugin.AnilistSync;

/// <summary>
/// The plugin. Its identity comes from the project's <c>Plugin*</c>
/// properties; this half registers its settings and services.
/// </summary>
public partial class Plugin : IPlugin<AnilistSyncConfiguration>, IPluginServiceRegistration
{
    private const string UserAgent = "shoko-plugin-anilist-sync";

    /// <inheritdoc/>
    public static void RegisterServices(IServiceCollection serviceCollection, IApplicationPaths applicationPaths)
    {
        serviceCollection.AddUserConfiguration<Plugin, AnilistSyncUserConfiguration>(AnilistSyncUserConfiguration.ID, options =>
        {
            options.Name = "AniList Sync";
            options.Description = "Your AniList access token, and whether your watches are sent to AniList.";
        });

        serviceCollection
            .AddHttpClient(AnilistClient.HttpClientName, client =>
            {
                client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(UserAgent, Version));
                client.Timeout = TimeSpan.FromSeconds(30);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(2) });

        serviceCollection
            .AddHttpClient(MappingStore.HttpClientName, client =>
            {
                client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(UserAgent, Version));
                client.Timeout = TimeSpan.FromMinutes(5);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All });

        serviceCollection.AddSingleton(provider =>
        {
            var config = provider.GetRequiredService<ConfigurationProvider<AnilistSyncConfiguration>>();
            return new RequestGate(() => config.Load().RequestsPerMinute, TimeProvider.System);
        });

        serviceCollection.AddSingleton<ITrackerService>(provider =>
        {
            var factory = provider.GetRequiredService<IHttpClientFactory>();
            return new AnilistClient(() => factory.CreateClient(AnilistClient.HttpClientName), provider.GetRequiredService<RequestGate>());
        });

        serviceCollection.AddSingleton<IMappingSource>(provider =>
        {
            var config = provider.GetRequiredService<ConfigurationProvider<AnilistSyncConfiguration>>();
            var paths = provider.GetRequiredService<PluginPaths<Plugin>>();
            return new MappingStore(
                provider.GetRequiredService<IHttpClientFactory>(),
                () => config.Load(),
                paths.GetCacheFile("anibridge-mappings.json"),
                TimeProvider.System,
                provider.GetRequiredService<ILogger<MappingStore>>()
            );
        });

        serviceCollection.AddSingleton(provider =>
        {
            var config = provider.GetRequiredService<ConfigurationProvider<AnilistSyncConfiguration>>();
            return new SyncService(
                provider.GetRequiredService<ITrackerService>(),
                provider.GetRequiredService<IMappingSource>(),
                () => config.Load(),
                provider.GetRequiredService<ILogger<SyncService>>()
            );
        });

        serviceCollection.AddHostedService<SyncQueue>();
    }

    private static string Version => typeof(Plugin).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
}
