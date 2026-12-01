using Microsoft.Extensions.Options;
using Volo.Abp.Caching;
using Volo.Abp.DependencyInjection;
using Volo.Abp.MultiTenancy;

namespace Yuu.Abp.Caching;

/// <summary>
/// 取代 ABP 預設的分散式快取鍵正規化服務。
/// Replaces the default ABP distributed cache key normalizer.
/// </summary>
[Dependency(ReplaceServices = true)]
[ExposeServices(typeof(IDistributedCacheKeyNormalizer))]
public class YuuDistributedCacheKeyNormalizer : DistributedCacheKeyNormalizer
{
    private readonly YuuDistributedCacheKeyOptions _yuuDistributedCacheKeyOptions;

    /// <summary>
    /// 使用租戶與快取設定初始化快取鍵正規化服務。
    /// Initializes the normalizer with tenant and cache settings.
    /// </summary>
    public YuuDistributedCacheKeyNormalizer(
        ICurrentTenant currentTenant,
        IOptions<AbpDistributedCacheOptions> distributedCacheOptions,
        IOptions<YuuDistributedCacheKeyOptions> yuuDistributedCacheKeyOptions)
        : base(currentTenant, distributedCacheOptions)
    {
        _yuuDistributedCacheKeyOptions = yuuDistributedCacheKeyOptions.Value;
    }

    /// <inheritdoc />
    public override string NormalizeKey(DistributedCacheKeyNormalizeArgs args)
    {
        var prefix = _yuuDistributedCacheKeyOptions.SharedCacheNames.Contains(args.CacheName)
            ? DistributedCacheOptions.KeyPrefix
            : _yuuDistributedCacheKeyOptions.OwnKeyPrefix;
        var key = $"c:{args.CacheName},k:{prefix}{args.Key}";
        return !args.IgnoreMultiTenancy && CurrentTenant.Id is { } tenantId ? $"t:{tenantId},{key}" : key;
    }
}