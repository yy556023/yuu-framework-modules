using System;
using System.Collections.Generic;
using Volo.Abp.Caching;

namespace Yuu.Abp.Caching;

/// <summary>
/// 設定服務專用前綴與共用快取名稱。
/// Configures the service-specific prefix and shared cache names.
/// </summary>
public class YuuDistributedCacheKeyOptions
{
    /// <summary>
    /// 本服務專用快取的鍵前綴。
    /// The key prefix for caches owned by this service.
    /// </summary>
    public string? OwnKeyPrefix { get; set; }

    /// <summary>
    /// 跨服務共用的快取名稱，區分大小寫。
    /// Case-sensitive names of caches shared across services.
    /// </summary>
    public ISet<string> SharedCacheNames { get; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// 將此項目型別的 ABP 快取名稱加入共用清單，並傳回目前設定。
    /// Adds the item's ABP cache name to the shared set and returns these options.
    /// </summary>
    public YuuDistributedCacheKeyOptions ShareCache<TCacheItem>()
    {
        SharedCacheNames.Add(CacheNameAttribute.GetCacheName(typeof(TCacheItem)));
        return this;
    }
}