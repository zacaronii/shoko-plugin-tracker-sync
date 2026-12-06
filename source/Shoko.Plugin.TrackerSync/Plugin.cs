// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Config.Services;
using Shoko.Abstractions.Metadata.Services;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Plugin.Enums;
using Shoko.Abstractions.Plugin.Models;
using Shoko.Abstractions.User.Services;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// The plugin. Its identity comes from the project's <c>Plugin*</c>
/// properties; this half registers its settings and services.
/// </summary>
public partial class Plugin : IPlugin<TrackerSyncConfiguration>, IPluginServiceRegistration
{
    private const string UserAgent = "shoko-plugin-tracker-sync";

    /// <summary>
    /// The Connect page, offered to every signed-in user.
    /// </summary>
    public IReadOnlyList<PluginPage> GetPages() =>
    [
        new() { Name = "Connect AniList and MyAnimeList", Url = "/plugin/tracker-sync/connect", Visibility = PluginPageVisibility.Authenticated, CanEmbed = true },
    ];

    /// <inheritdoc/>
    public static void RegisterServices(IServiceCollection serviceCollection, IApplicationPaths applicationPaths)
    {
        serviceCollection.AddUserConfiguration<Plugin, TrackerSyncUserConfiguration>(TrackerSyncUserConfiguration.ID, options =>
        {
            options.Name = "Tracker Sync";
            options.Description = "Your AniList and MyAnimeList tokens (set by the Connect page), and whether your watches are sent to each.";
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

        serviceCollection
            .AddHttpClient(MalClient.HttpClientName, client =>
            {
                client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(UserAgent, Version));
                client.Timeout = TimeSpan.FromSeconds(30);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(2) });

        serviceCollection.AddSingleton(provider =>
        {
            var config = provider.GetRequiredService<ConfigurationProvider<TrackerSyncConfiguration>>();
            return new RequestGate(() => config.Load().AnilistRequestsPerMinute, TimeProvider.System);
        });

        serviceCollection.AddSingleton(provider =>
        {
            var factory = provider.GetRequiredService<IHttpClientFactory>();
            return new AnilistClient(() => factory.CreateClient(AnilistClient.HttpClientName), provider.GetRequiredService<RequestGate>());
        });

        serviceCollection.AddSingleton(provider =>
        {
            var factory = provider.GetRequiredService<IHttpClientFactory>();
            var config = provider.GetRequiredService<ConfigurationProvider<TrackerSyncConfiguration>>();
            // MAL's own gate: its limits are not documented, so about one request a second.
            var gate = new RequestGate(() => config.Load().MalRequestsPerMinute, TimeProvider.System);
            return new MalClient(() => factory.CreateClient(MalClient.HttpClientName), gate);
        });

        serviceCollection.AddSingleton<ITrackerService>(provider => provider.GetRequiredService<AnilistClient>());

        serviceCollection.AddSingleton<IUserSettingsStore>(provider => new UserSettingsStore(provider.GetRequiredService<IUserConfigurationService>()));

        serviceCollection.AddSingleton(provider =>
        {
            var config = provider.GetRequiredService<ConfigurationProvider<TrackerSyncConfiguration>>();
            var users = provider.GetRequiredService<IUserService>();
            return new ConnectService(
                [provider.GetRequiredService<AnilistClient>(), provider.GetRequiredService<MalClient>()],
                () => config.Load(),
                provider.GetRequiredService<IUserSettingsStore>(),
                id => users.GetUserByID(id),
                TimeProvider.System,
                provider.GetRequiredService<ILogger<ConnectService>>()
            );
        });

        serviceCollection.AddSingleton<RecentSyncLog>();

        serviceCollection.AddSingleton(provider =>
        {
            var paths = provider.GetRequiredService<PluginPaths<Plugin>>();
            return new PluginStateStore(paths.GetDatabaseFile("tracker-sync-state.json"), provider.GetRequiredService<ILogger<PluginStateStore>>());
        });

        serviceCollection.AddSingleton<IMappingSource>(provider =>
        {
            var config = provider.GetRequiredService<ConfigurationProvider<TrackerSyncConfiguration>>();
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
            var config = provider.GetRequiredService<ConfigurationProvider<TrackerSyncConfiguration>>();
            var mappings = provider.GetRequiredService<IMappingSource>();
            var store = provider.GetRequiredService<IUserSettingsStore>();
            var anilist = new SyncService(provider.GetRequiredService<AnilistClient>(), mappings, () => config.Load(), provider.GetRequiredService<ILogger<SyncService>>());
            var mal = new SyncService(provider.GetRequiredService<MalClient>(), mappings, () => config.Load(), provider.GetRequiredService<ILogger<SyncService>>());
            var malAccounts = provider.GetRequiredService<MalAccountSource>();
            return new TrackerLanes([
                SyncQueue.AnilistLane(anilist, store, () => config.Load(), provider.GetRequiredService<ILogger<SyncQueue>>()),
                SyncQueue.MalLane(mal, malAccounts),
            ], provider.GetRequiredService<PluginStateStore>(), provider.GetRequiredService<RecentSyncLog>());
        });

        serviceCollection.AddSingleton(provider =>
        {
            var config = provider.GetRequiredService<ConfigurationProvider<TrackerSyncConfiguration>>();
            return new MalAccountSource(provider.GetRequiredService<MalClient>(), provider.GetRequiredService<IUserSettingsStore>(), () => config.Load(), TimeProvider.System, provider.GetRequiredService<ILogger<MalAccountSource>>());
        });

        serviceCollection.AddSingleton<IWatchHistorySource>(provider => new ShokoWatchHistory(provider.GetRequiredService<IMetadataService>(), provider.GetRequiredService<IUserDataService>()));

        serviceCollection.AddSingleton(provider =>
        {
            var config = provider.GetRequiredService<ConfigurationProvider<TrackerSyncConfiguration>>();
            return new HistorySync(
                provider.GetRequiredService<TrackerLanes>().Lanes,
                provider.GetRequiredService<IWatchHistorySource>(),
                provider.GetRequiredService<IMappingSource>(),
                () => config.Load(),
                provider.GetRequiredService<PluginStateStore>(),
                TimeProvider.System,
                provider.GetRequiredService<ILogger<HistorySync>>());
        });

        serviceCollection.AddHostedService<SyncQueue>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<HistorySync>());
        serviceCollection.AddHostedService(provider => new MalTokenRefresher(
            provider.GetRequiredService<IUserService>(),
            provider.GetRequiredService<MalAccountSource>(),
            TimeProvider.System,
            provider.GetRequiredService<ILogger<MalTokenRefresher>>()));
    }

    private static string Version => typeof(Plugin).Assembly.GetName().Version?.ToString(3) ?? "0.5.0";
}
