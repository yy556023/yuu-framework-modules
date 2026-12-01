using Microsoft.Extensions.DependencyInjection;
using Volo.Abp.EntityFrameworkCore;
using Volo.Abp.EntityFrameworkCore.DistributedEvents;
using Volo.Abp.EventBus.Distributed;

namespace Yuu.Abp.EntityFrameworkCore.DistributedEvents;

/// <summary>
/// 明確將服務 DbContext 接上保留失敗事件的 Inbox，不依賴 RabbitMQ 套件。
/// </summary>
public static class YuuEventInboxExtensions
{
    /// <summary>
    /// 註冊指定 DbContext 的 Inbox 與人工重送服務。
    /// </summary>
    public static IServiceCollection AddYuuEventInbox<TDbContext>(this IServiceCollection services)
        where TDbContext : AbpDbContext<TDbContext>, IHasEventInbox
    {
        services.AddTransient<YuuDbContextEventInbox<TDbContext>>();
        services.AddTransient<FailedDistributedEventManager<TDbContext>>();
        services.AddTransient<IFailedDistributedEventManager, FailedDistributedEventManager<TDbContext>>();
        return services;
    }

    /// <summary>
    /// 沿用 ABP 的資料庫識別設定，只替換 Inbox 實作。
    /// </summary>
    public static void UseYuuDbContext<TDbContext>(this InboxConfig inboxConfig)
        where TDbContext : AbpDbContext<TDbContext>, IHasEventInbox
    {
        inboxConfig.UseDbContext<TDbContext>();
        inboxConfig.ImplementationType = typeof(YuuDbContextEventInbox<TDbContext>);
    }
}