using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Volo.Abp;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.BackgroundJobs.Hangfire;
using Volo.Abp.BackgroundWorkers;
using Volo.Abp.BackgroundWorkers.Hangfire;
using Volo.Abp.Modularity;

namespace Yuu.Abp.BackgroundJobs.Hangfire;

/// <summary>
/// 提供獨立 PostgreSQL storage 與 API／背景角色的共用設定。
/// </summary>
[DependsOn(typeof(AbpBackgroundJobsHangfireModule), typeof(AbpBackgroundWorkersHangfireModule))]
public class YuuAbpBackgroundJobsHangfireModule : AbpModule
{
    /// <inheritdoc />
    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        var configuration = context.Services.GetConfiguration();
        var connectionString = configuration.GetConnectionString("Hangfire");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new AbpException("ConnectionStrings:Hangfire must specify an independent Hangfire database.");
        }

        var enabled = configuration.GetValue("BackgroundProcessing:Enabled", false);
        context.Services.PostConfigure<AbpBackgroundJobOptions>(options => options.IsJobExecutionEnabled &= enabled);
        context.Services.PostConfigure<AbpBackgroundWorkerOptions>(options => options.IsEnabled &= enabled);
        context.Services.AddHangfire((serviceProvider, config) =>
        {
            YuuHangfireRetryPolicy.Configure(config, serviceProvider.GetRequiredService<IOptions<YuuHangfireRetryPolicyOptions>>().Value);
            config.UsePostgreSqlStorage(options => options.UseNpgsqlConnection(connectionString));
        });
    }

    /// <inheritdoc />
    public override void OnPreApplicationInitialization(ApplicationInitializationContext context)
    {
        // 在 server 啟動前清除舊型別；API 角色也執行，支援滾動部署。
        var recurringJobManager = context.ServiceProvider.GetRequiredService<IRecurringJobManager>();
        var options = context.ServiceProvider.GetRequiredService<IOptions<YuuHangfireOptions>>().Value;
        foreach (var id in options.RetiredRecurringJobIds)
        {
            recurringJobManager.RemoveIfExists(id);
        }
    }
}