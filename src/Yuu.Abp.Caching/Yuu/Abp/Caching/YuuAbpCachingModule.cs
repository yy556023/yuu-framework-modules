using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Volo.Abp;
using Volo.Abp.Caching;
using Volo.Abp.Modularity;

namespace Yuu.Abp.Caching;

/// <summary>
/// 提供分散式快取鍵的正規化服務。
/// Provides distributed cache key normalization.
/// </summary>
[DependsOn(typeof(AbpCachingModule))]
public class YuuAbpCachingModule : AbpModule
{
    /// <inheritdoc />
    public override void OnApplicationInitialization(ApplicationInitializationContext context)
    {
        var options = context.ServiceProvider.GetRequiredService<IOptions<YuuDistributedCacheKeyOptions>>().Value;
        if (string.IsNullOrWhiteSpace(options.OwnKeyPrefix))
        {
            throw new InvalidOperationException($"{nameof(YuuDistributedCacheKeyOptions.OwnKeyPrefix)} is required.");
        }
    }
}