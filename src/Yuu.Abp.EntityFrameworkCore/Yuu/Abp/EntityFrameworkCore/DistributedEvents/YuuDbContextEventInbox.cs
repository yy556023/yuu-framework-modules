using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Volo.Abp.EntityFrameworkCore;
using Volo.Abp.EntityFrameworkCore.DistributedEvents;
using Volo.Abp.EventBus.Distributed;
using Volo.Abp.Timing;
using Volo.Abp.Uow;

namespace Yuu.Abp.EntityFrameworkCore.DistributedEvents;

/// <summary>
/// 沿用 ABP Inbox 投遞與重試，只修正失敗證據的保留政策。
/// Discarded 是待人工處理，不得隨成功事件 TTL 刪除。
/// 專案自訂擴充，非 ABP 官方類別；官方基底預設會清理 Processed 與 Discarded。
/// 來源：ABP 10.6.0 DbContextEventInbox.DeleteOldEventsAsync：
/// https://github.com/abpframework/abp/blob/58d7243319c2b399944357edf51583135df10f1f/framework/src/Volo.Abp.EntityFrameworkCore/Volo/Abp/EntityFrameworkCore/DistributedEvents/DbContextEventInbox.cs
/// </summary>
public class YuuDbContextEventInbox<TDbContext> : DbContextEventInbox<TDbContext>
    where TDbContext : AbpDbContext<TDbContext>, IHasEventInbox
{
    private readonly ILogger<YuuDbContextEventInbox<TDbContext>> _logger;

    /// <summary>
    /// 使用業務 DbContext 與框架時鐘，保持與 Inbox 處理交易一致。
    /// </summary>
    public YuuDbContextEventInbox(
        IDbContextProvider<TDbContext> dbContextProvider,
        IClock clock,
        IOptions<AbpEventBusBoxesOptions> abpEventBusBoxesOptions,
        ILogger<YuuDbContextEventInbox<TDbContext>> logger)
        : base(dbContextProvider, clock, abpEventBusBoxesOptions)
    {
        _logger = logger;
    }

    /// <summary>
    /// 重試用盡仍由 ABP 標記終態，留下可搜尋的告警識別，不輸出事件 payload。
    /// </summary>
    [UnitOfWork]
    public override async Task MarkAsDiscardAsync(Guid id)
    {
        await base.MarkAsDiscardAsync(id);
        _logger.LogError("ABP inbox event {EventId} needs intervention after retry exhaustion", id);
    }

    /// <summary>
    /// 只清理已成功處理且超過保留時間的事件；待處理與失敗 payload 永久保留供重送。
    /// 以處理時間計算，避免晚到的老事件剛完成就失去 Inbox 去重保護。
    /// </summary>
    [UnitOfWork]
    public override async Task DeleteOldEventsAsync()
    {
        var dbContext = await DbContextProvider.GetDbContextAsync();
        var cutoff = Clock.Now - EventBusBoxesOptions.WaitTimeToDeleteProcessedInboxEvents;
        await dbContext.IncomingEvents
            .Where(x => x.Status == IncomingEventStatus.Processed && x.HandledTime < cutoff)
            .ExecuteDeleteAsync();
    }
}