using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Volo.Abp.Domain.Services;
using Volo.Abp.EntityFrameworkCore;
using Volo.Abp.EntityFrameworkCore.DistributedEvents;
using Volo.Abp.EventBus.Distributed;
using Volo.Abp.Uow;

namespace Yuu.Abp.EntityFrameworkCore.DistributedEvents;

/// <summary>
/// 只管理 ABP 的 Inbox 實體，不引入應用實體或通用 repository 注入。
/// </summary>
public class FailedDistributedEventManager<TDbContext> : DomainService, IFailedDistributedEventManager
    where TDbContext : AbpDbContext<TDbContext>, IHasEventInbox
{
    private readonly IDbContextProvider<TDbContext> _dbContextProvider;

    /// <summary>
    /// 在呼叫端工作單元內存取指定服務的 Inbox。
    /// </summary>
    public FailedDistributedEventManager(IDbContextProvider<TDbContext> dbContextProvider)
    {
        _dbContextProvider = dbContextProvider;
    }

    /// <inheritdoc />
    [UnitOfWork]
    public virtual async Task<long> GetCountAsync()
    {
        var dbContext = await _dbContextProvider.GetDbContextAsync();
        return await dbContext.IncomingEvents
            .LongCountAsync(x => x.Status == IncomingEventStatus.Discarded);
    }

    /// <inheritdoc />
    [UnitOfWork]
    public virtual async Task<List<FailedDistributedEvent>> GetListAsync(int skipCount, int maxResultCount)
    {
        var dbContext = await _dbContextProvider.GetDbContextAsync();
        return await dbContext.IncomingEvents
            .AsNoTracking()
            .Where(x => x.Status == IncomingEventStatus.Discarded)
            .OrderBy(x => x.HandledTime)
            .ThenBy(x => x.Id)
            .Skip(skipCount)
            .Take(maxResultCount)
            .Select(x => new FailedDistributedEvent(x.Id, x.EventName, x.CreationTime, x.HandledTime, x.RetryCount))
            .ToListAsync();
    }

    /// <inheritdoc />
    [UnitOfWork]
    public virtual async Task<bool> RetryAsync(Guid id)
    {
        var dbContext = await _dbContextProvider.GetDbContextAsync();
        // 條件 UPDATE 同時保護雙擊與多位操作者競態，保留原傳輸識別與 payload。
        var changed = await dbContext.IncomingEvents
            .Where(x => x.Id == id && x.Status == IncomingEventStatus.Discarded)
            .ExecuteUpdateAsync(update => update
                .SetProperty(x => x.Status, IncomingEventStatus.Pending)
                .SetProperty(x => x.RetryCount, 0)
                .SetProperty(x => x.NextRetryTime, (DateTime?)null)
                .SetProperty(x => x.HandledTime, (DateTime?)null));
        return changed == 1;
    }
}