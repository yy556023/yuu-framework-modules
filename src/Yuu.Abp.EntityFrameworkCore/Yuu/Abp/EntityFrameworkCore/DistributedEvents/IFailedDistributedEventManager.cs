using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Yuu.Abp.EntityFrameworkCore.DistributedEvents;

/// <summary>
/// 失敗事件查詢與人工重送邊界；API 與權限由服務提供。
/// </summary>
public interface IFailedDistributedEventManager
{
    /// <summary>
    /// 計算待人工處理的 Discarded 事件數。
    /// </summary>
    Task<long> GetCountAsync();

    /// <summary>
    /// 依處理時間與識別碼穩定排序，只回傳失敗摘要。
    /// </summary>
    Task<List<FailedDistributedEvent>> GetListAsync(int skipCount, int maxResultCount);

    /// <summary>
    /// 原子將 Discarded 改回 Pending；不存在或已重送時回傳 false。
    /// </summary>
    Task<bool> RetryAsync(Guid id);
}