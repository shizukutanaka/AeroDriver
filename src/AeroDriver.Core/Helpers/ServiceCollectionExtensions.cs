using System.Net.Http;
using System.Net.Sockets;
using AeroDriver.Core.Interfaces;
using AeroDriver.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AeroDriver.Core
{
    public static class ServiceCollectionExtensions
    {
        public static IServiceCollection ConfigureServices(this IServiceCollection services)
        {
            services.AddLogging(configure => configure.AddConsole());

            // IHttpClientFactory。DriverService のドライバー本体ダウンロードは
            // ResumableFileDownloader が Range 再開と上限3回の間隔つき再試行を行うため、
            // ここに標準リトライを重ねない(二重化すると実試行回数が掛け算になり、
            // 再開位置の観測も複雑になる)。VulnerableDriverBlocklist 側には従来どおり
            // Microsoft.Extensions.Http.Resilience の標準レジリエンスを付ける。
            services.AddHttpClient(nameof(DriverService))
                    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                    {
                        PooledConnectionLifetime = TimeSpan.FromMinutes(15),
                        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                    });
            services.AddHttpClient(nameof(VulnerableDriverBlocklist))
                    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                    {
                        PooledConnectionLifetime = TimeSpan.FromMinutes(15),
                        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                    })
                    .AddStandardResilienceHandler();


            // 脆弱ドライバーブロックリスト（シングルトン: ファイルキャッシュを共有）
            services.AddSingleton<VulnerableDriverBlocklist>(sp =>
                new VulnerableDriverBlocklist(
                    sp.GetRequiredService<ILogger<VulnerableDriverBlocklist>>(),
                    sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(VulnerableDriverBlocklist))));

            // コアサービス
            services.AddSingleton<ISettingsService, SettingsService>();  // 設定はアプリ全体で共有
            // 履歴は追記のみ。同一ファイルへの書き込みを直列化するためシングルトンで共有する
            services.AddSingleton<IInstallHistoryService, InstallHistoryService>();
            services.AddScoped<IDriverService, DriverService>();
            services.AddScoped<IBackupService, BackupService>();

            // ドライバー更新ソース（IEnumerable<IDriverUpdateSource> で全取得可能）。
            // PnpUtilDriverSource は棚卸しサービスからも同じ Scoped インスタンスを使う
            services.AddScoped<PnpUtilDriverSource>();
            services.AddScoped<IDriverUpdateSource>(sp => sp.GetRequiredService<PnpUtilDriverSource>());
            services.AddScoped<IDriverUpdateSource, WindowsUpdateAgentSource>();
            services.AddScoped<DriverInventoryService>();

            return services;
        }
    }
}
