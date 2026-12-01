using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.BackgroundWorkers;
using Volo.Abp.BackgroundWorkers.Hangfire;
using Xunit;

namespace Yuu.Abp.BackgroundJobs.Hangfire.Tests;

/// <summary>
/// 套件內部回歸測試：註冊閘門必須在接觸 storage 之前生效，不需要 PostgreSQL。
/// </summary>
[Collection(HangfireStaticStateCollection.Name)]
public class YuuHangfireWorkerManagerInternalTests
{
    /// <summary>
    /// 只建立 DI、不初始化 storage；API 角色走標準註冊入口也不得嘗試建立排程。
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public async Task Disabled_role_does_not_register_a_worker_before_storage_initializationAsync(string? enabled)
    {
        using var application = await CreateAsync(enabled);
        var manager = application.ServiceProvider.GetRequiredService<IBackgroundWorkerManager>();
        manager.ShouldBeSameAs(application.ServiceProvider.GetRequiredService<HangfireBackgroundWorkerManager>());
        application.ServiceProvider.GetRequiredService<IOptions<AbpBackgroundWorkerOptions>>().Value.IsEnabled.ShouldBeFalse();

        await new ApplicationInitializationContext(application.ServiceProvider).AddBackgroundWorkerAsync<RoleProbeWorker>();
    }

    /// <summary>
    /// 非 Hangfire worker 同樣受角色閘門保護；啟用時仍交由 ABP 管理啟停。
    /// </summary>
    [Theory]
    [InlineData("false", 0)]
    [InlineData("true", 1)]
    public async Task Ordinary_workers_follow_the_same_registration_gateAsync(string enabled, int starts)
    {
        using var application = await CreateAsync(enabled);
        var manager = application.ServiceProvider.GetRequiredService<IBackgroundWorkerManager>();
        var worker = Substitute.For<IBackgroundWorker>();

        await manager.AddAsync(worker);
        await manager.StartAsync();
        try
        {
            await worker.Received(starts).StartAsync(Arg.Any<CancellationToken>());
        }
        finally
        {
            await manager.StopAsync();
        }
    }

    /// <summary>
    /// 背景角色開啟不能覆蓋服務明確停用的工作與 worker。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Enabled_role_preserves_service_execution_flagsAsync(bool serviceEnabled)
    {
        using var application = await CreateAsync("true", serviceEnabled);
        application.ServiceProvider.GetRequiredService<IOptions<AbpBackgroundJobOptions>>()
            .Value.IsJobExecutionEnabled.ShouldBe(serviceEnabled);
        application.ServiceProvider.GetRequiredService<IOptions<AbpBackgroundWorkerOptions>>()
            .Value.IsEnabled.ShouldBe(serviceEnabled);
    }

    private static async Task<IAbpApplicationWithInternalServiceProvider> CreateAsync(string? enabled, bool? serviceEnabled = null)
    {
        var values = new Dictionary<string, string?>
        {
            // 只供組成設定；未初始化應用，測試不得使用此連線。
            ["ConnectionStrings:Hangfire"] = "Host=127.0.0.1;Port=1;Database=yuu_unused;Username=yuu_unused",
        };
        if (enabled != null)
        {
            values["BackgroundProcessing:Enabled"] = enabled;
        }

        var application = await AbpApplicationFactory.CreateAsync<HangfireBareTestModule>(options =>
        {
            options.UseAutofac();
            options.Services.ReplaceConfiguration(TestConfiguration.Build(values));
            if (serviceEnabled.HasValue)
            {
                options.Services.Configure<AbpBackgroundJobOptions>(jobs => jobs.IsJobExecutionEnabled = serviceEnabled.Value);
                options.Services.Configure<AbpBackgroundWorkerOptions>(workers => workers.IsEnabled = serviceEnabled.Value);
            }
        });
        application.CreateServiceProvider();
        return application;
    }
}