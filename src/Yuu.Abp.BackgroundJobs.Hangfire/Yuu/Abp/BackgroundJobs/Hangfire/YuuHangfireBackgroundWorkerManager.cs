using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Volo.Abp.BackgroundWorkers;
using Volo.Abp.BackgroundWorkers.Hangfire;
using Volo.Abp.DependencyInjection;

namespace Yuu.Abp.BackgroundJobs.Hangfire;

/// <summary>
/// 在 ABP 寫入 recurring job 前套用角色閘門，避免 API 副本修改背景排程。
/// </summary>
[Dependency(ReplaceServices = true)]
[ExposeServices(typeof(IBackgroundWorkerManager), typeof(HangfireBackgroundWorkerManager), typeof(YuuHangfireBackgroundWorkerManager))]
public class YuuHangfireBackgroundWorkerManager : HangfireBackgroundWorkerManager
{
    private readonly IOptions<AbpBackgroundWorkerOptions> _abpBackgroundWorkerOptions;

    /// <summary>
    /// 沿用 ABP manager 的生命週期，只補上註冊時的啟用判定。
    /// </summary>
    public YuuHangfireBackgroundWorkerManager(
        IServiceProvider serviceProvider,
        IOptions<AbpBackgroundWorkerOptions> abpBackgroundWorkerOptions)
        : base(serviceProvider)
    {
        _abpBackgroundWorkerOptions = abpBackgroundWorkerOptions;
    }

    /// <summary>
    /// 停用時不註冊任何 worker；啟用時完整沿用 ABP 的原生與 adapter 排程行為。
    /// </summary>
    public override async Task AddAsync(IBackgroundWorker worker, CancellationToken cancellationToken = default)
    {
        // ABP 10.6 的 IsEnabled 只阻止啟動，不會阻止 AddAsync 直接 AddOrUpdate。
        // 不刪除既有排程，避免 API 副本影響共用 storage 中的背景角色。
        if (!_abpBackgroundWorkerOptions.Value.IsEnabled)
        {
            return;
        }

        await base.AddAsync(worker, cancellationToken);
    }
}