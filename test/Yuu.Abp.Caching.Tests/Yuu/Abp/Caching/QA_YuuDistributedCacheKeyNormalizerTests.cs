using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Caching;
using Volo.Abp.Modularity;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace Yuu.Abp.Caching.Tests;

/*
 * =====================================================================================================================
 * Yuu.Abp.Caching 對外契約（QA 2026-11-27；本段是本檔測試的唯一契約來源，實作與此不符時停下回報，不改測試）。
 * 規格：k2-ops docs/plans/own-settings-audit.md §3.1、§5 第 2 點；規則本文：k2-ops .claude/topics/architecture.md
 * 「Redis 鍵與前綴命名」方案 A（Yuu 2026-11-27）。ABP 預設行為依據 ABP 10.6.0 DistributedCacheKeyNormalizer.cs:21-31。
 * ---------------------------------------------------------------------------------------------------------------------
 * CK1 載入 YuuAbpCachingModule 後，DI 解析到的 IDistributedCacheKeyNormalizer 為 YuuDistributedCacheKeyNormalizer（替換 ABP 預設）。
 * CK2 快取名稱在 YuuDistributedCacheKeyOptions.SharedCacheNames 內 → "c:{CacheName},k:{AbpDistributedCacheOptions.KeyPrefix}{Key}"。
 * CK3 快取名稱不在清單內 → "c:{CacheName},k:{OwnKeyPrefix}{Key}"；比對區分大小寫（Ordinal，見 YuuDistributedCacheKeyOptions 註解）。
 * CK4 租戶前段照 ABP 原樣：IgnoreMultiTenancy=false 且 CurrentTenant.Id 有值 → 前面加 "t:{TenantId},"（共用與自有兩種都套）；
 *     IgnoreMultiTenancy=true 或無租戶 → 不加。
 * CK5 ShareCache<TCacheItem>() 以 ABP CacheNameAttribute.GetCacheName(typeof(TCacheItem)) 取名（有 [CacheName] 用屬性值，否則用 ABP 預設名），
 *     並回傳同一個 options 實例可鏈式呼叫；以真 IDistributedCache<TCacheItem> 寫入時，底層鍵即落在共用前綴下（證明與 ABP 實際使用的名稱一致）。
 * CK6 OwnKeyPrefix 未設定、空字串或只有空白 → 失敗快速：最遲在 ABP 應用程式建立或初始化（AbpApplicationFactory.CreateAsync／InitializeAsync，
 *     對應 Host 啟動時的 InitializeApplicationAsync）擲出例外，不得延到第一次讀寫快取；例外鏈訊息須含 "OwnKeyPrefix"；例外型別不釘。
 *     註：IHost 的 ValidateOnStart 不會在 AbpApplicationFactory 觸發，實作須在模組初始化階段自行驗證（例如 OnApplicationInitialization 取 options 檢查）。
 * 證據層：真 ABP 應用（AbpApplicationFactory），不連 Redis；底層 Microsoft IDistributedCache 以記錄鍵的替身取代。
 * =====================================================================================================================
 */

/// <summary>CK1～CK6：<see cref="YuuDistributedCacheKeyNormalizer"/> 與 <see cref="YuuDistributedCacheKeyOptions"/> 的對外行為。</summary>
public sealed class QA_YuuDistributedCacheKeyNormalizerTests
{
    private const string QACK_SharedPrefix = "k2_permissions:";
    private const string QACK_OwnPrefix = "k2_ops:";
    private const string QACK_SharedName = "Qa.Shared.Grant";
    private const string QACK_OwnName = "Qa.Own.Setting";

    /// <summary>CK1：模組替換 ABP 預設 normalizer。</summary>
    [Fact]
    public async Task QACK_Module_replaces_abp_default_normalizer()
    {
        using var app = await QACK_StartAsync(QACK_OwnPrefix, QACK_SharedName);

        app.ServiceProvider.GetRequiredService<IDistributedCacheKeyNormalizer>().ShouldBeOfType<YuuDistributedCacheKeyNormalizer>();
    }

    /// <summary>CK2：共用清單內的快取用整體 KeyPrefix。</summary>
    [Fact]
    public async Task QACK_Shared_cache_name_uses_abp_key_prefix()
    {
        using var app = await QACK_StartAsync(QACK_OwnPrefix, QACK_SharedName);

        QACK_Normalize(app, "pn:R,pk:admin,n:K2.Ops.CloudAccounts", QACK_SharedName, ignoreMultiTenancy: true)
            .ShouldBe("c:Qa.Shared.Grant,k:k2_permissions:pn:R,pk:admin,n:K2.Ops.CloudAccounts");
    }

    /// <summary>CK3：共用清單外的快取用本服務 OwnKeyPrefix。</summary>
    [Fact]
    public async Task QACK_Cache_name_outside_shared_set_uses_own_key_prefix()
    {
        using var app = await QACK_StartAsync(QACK_OwnPrefix, QACK_SharedName);

        QACK_Normalize(app, "pn:G,pk:,n:Abp.Localization.DefaultLanguage", QACK_OwnName, ignoreMultiTenancy: false)
            .ShouldBe("c:Qa.Own.Setting,k:k2_ops:pn:G,pk:,n:Abp.Localization.DefaultLanguage");
    }

    /// <summary>CK3：共用清單比對區分大小寫，大小寫不同視為不在清單。</summary>
    [Fact]
    public async Task QACK_Shared_set_match_is_case_sensitive()
    {
        using var app = await QACK_StartAsync(QACK_OwnPrefix, QACK_SharedName);

        QACK_Normalize(app, "x", "qa.shared.grant", ignoreMultiTenancy: true).ShouldBe("c:qa.shared.grant,k:k2_ops:x");
    }

    /// <summary>CK3：空的共用清單時，所有具名快取都用本服務前綴（不會退回整體 KeyPrefix）。</summary>
    [Fact]
    public async Task QACK_Empty_shared_set_puts_every_cache_under_own_prefix()
    {
        using var app = await QACK_StartAsync(QACK_OwnPrefix);

        QACK_Normalize(app, "x", QACK_SharedName, ignoreMultiTenancy: true).ShouldBe("c:Qa.Shared.Grant,k:k2_ops:x");
    }

    /// <summary>CK4：有租戶且不忽略多租戶時，共用與自有兩種鍵都照 ABP 加 "t:{id}," 前段。</summary>
    [Fact]
    public async Task QACK_Tenant_segment_is_prepended_like_abp_default_for_both_prefixes()
    {
        using var app = await QACK_StartAsync(QACK_OwnPrefix, QACK_SharedName);
        var tenantId = Guid.Parse("3a1b2c3d-0000-4000-8000-000000000001");

        using (app.ServiceProvider.GetRequiredService<ICurrentTenant>().Change(tenantId))
        {
            QACK_Normalize(app, "x", QACK_SharedName, ignoreMultiTenancy: false)
                .ShouldBe($"t:{tenantId},c:Qa.Shared.Grant,k:k2_permissions:x");
            QACK_Normalize(app, "y", QACK_OwnName, ignoreMultiTenancy: false)
                .ShouldBe($"t:{tenantId},c:Qa.Own.Setting,k:k2_ops:y");
        }
    }

    /// <summary>CK4：IgnoreMultiTenancy=true 時即使有租戶也不加前段。</summary>
    [Fact]
    public async Task QACK_Ignore_multi_tenancy_omits_tenant_segment()
    {
        using var app = await QACK_StartAsync(QACK_OwnPrefix, QACK_SharedName);

        using (app.ServiceProvider.GetRequiredService<ICurrentTenant>().Change(Guid.NewGuid()))
        {
            QACK_Normalize(app, "x", QACK_SharedName, ignoreMultiTenancy: true).ShouldBe("c:Qa.Shared.Grant,k:k2_permissions:x");
            QACK_Normalize(app, "y", QACK_OwnName, ignoreMultiTenancy: true).ShouldBe("c:Qa.Own.Setting,k:k2_ops:y");
        }
    }

    /// <summary>CK5：ShareCache 以 ABP 規則取名（有 [CacheName] 用屬性值、沒有用 ABP 預設名），並可鏈式呼叫。</summary>
    [Fact]
    public void QACK_ShareCache_uses_abp_cache_name_resolution()
    {
        var options = new YuuDistributedCacheKeyOptions();

        var returned = options.ShareCache<QACK_AttributedCacheItem>().ShareCache<QACK_PlainCacheItem>();

        returned.ShouldBeSameAs(options);
        options.SharedCacheNames.ShouldContain("Qa.Attributed.Name");
        options.SharedCacheNames.ShouldContain(CacheNameAttribute.GetCacheName(typeof(QACK_PlainCacheItem)));
        options.SharedCacheNames.Count.ShouldBe(2);
    }

    /// <summary>
    /// CK5：經真 <see cref="IDistributedCache{TCacheItem}"/> 寫入時，ShareCache 的項目落在共用前綴、其他項目落在本服務前綴
    /// （證明 normalizer 確實接在 ABP 快取管線上，且 ShareCache 取的名稱與 ABP 實際使用的一致）。
    /// </summary>
    [Fact]
    public async Task QACK_Typed_cache_writes_land_under_prefix_chosen_by_share_cache()
    {
        using var app = await QACK_StartAsync(QACK_OwnPrefix, options => options.ShareCache<QACK_PlainCacheItem>());
        var recorder = app.ServiceProvider.GetRequiredService<QACK_RecordingDistributedCache>();

        await app.ServiceProvider.GetRequiredService<IDistributedCache<QACK_PlainCacheItem>>().SetAsync("k1", new QACK_PlainCacheItem { Value = "a" });
        await app.ServiceProvider.GetRequiredService<IDistributedCache<QACK_AttributedCacheItem>>().SetAsync("k2", new QACK_AttributedCacheItem { Value = "b" });

        var plainName = CacheNameAttribute.GetCacheName(typeof(QACK_PlainCacheItem));
        recorder.Keys.ShouldContain($"c:{plainName},k:k2_permissions:k1");
        recorder.Keys.ShouldContain("c:Qa.Attributed.Name,k:k2_ops:k2");
    }

    /// <summary>CK6：OwnKeyPrefix 未設定、空字串、只有空白 → 應用程式建立或初始化即失敗，訊息指出 OwnKeyPrefix。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task QACK_Missing_or_blank_own_key_prefix_fails_at_startup(string? ownKeyPrefix)
    {
        var error = await Should.ThrowAsync<Exception>(async () =>
        {
            using var app = await QACK_StartAsync(ownKeyPrefix, QACK_SharedName);
        });

        QACK_FullMessage(error).ShouldContain("OwnKeyPrefix");
    }

    private static string QACK_Normalize(IAbpApplicationWithInternalServiceProvider app, string key, string cacheName, bool ignoreMultiTenancy)
    {
        return app.ServiceProvider.GetRequiredService<IDistributedCacheKeyNormalizer>()
            .NormalizeKey(new DistributedCacheKeyNormalizeArgs(key, cacheName, ignoreMultiTenancy));
    }

    private static Task<IAbpApplicationWithInternalServiceProvider> QACK_StartAsync(string? ownKeyPrefix, params string[] sharedNames)
    {
        return QACK_StartAsync(ownKeyPrefix, options =>
        {
            foreach (var name in sharedNames)
            {
                options.SharedCacheNames.Add(name);
            }
        });
    }

    private static async Task<IAbpApplicationWithInternalServiceProvider> QACK_StartAsync(
        string? ownKeyPrefix,
        Action<YuuDistributedCacheKeyOptions> configureShared)
    {
        var app = await AbpApplicationFactory.CreateAsync<QACK_CachingTestModule>(creation =>
        {
            creation.Services.Configure<AbpDistributedCacheOptions>(options => options.KeyPrefix = QACK_SharedPrefix);
            creation.Services.Configure<YuuDistributedCacheKeyOptions>(options =>
            {
                options.OwnKeyPrefix = ownKeyPrefix;
                configureShared(options);
            });
        });
        try
        {
            await app.InitializeAsync();
        }
        catch
        {
            app.Dispose();
            throw;
        }

        return app;
    }

    private static string QACK_FullMessage(Exception error)
    {
        var messages = new List<string>();
        for (Exception? current = error; current != null; current = current.InnerException)
        {
            messages.Add(current.Message);
        }

        return string.Join(" | ", messages);
    }
}

/// <summary>測試用 ABP 啟動模組：只載入 <see cref="YuuAbpCachingModule"/>，底層分散式快取換成記錄鍵的替身。</summary>
[DependsOn(typeof(YuuAbpCachingModule))]
public sealed class QACK_CachingTestModule : AbpModule
{
    public override void PostConfigureServices(ServiceConfigurationContext context)
    {
        context.Services.AddSingleton<QACK_RecordingDistributedCache>();
        context.Services.Replace(ServiceDescriptor.Singleton<IDistributedCache>(sp => sp.GetRequiredService<QACK_RecordingDistributedCache>()));
    }
}

/// <summary>有 [CacheName] 的快取項目。</summary>
[CacheName("Qa.Attributed.Name")]
public sealed class QACK_AttributedCacheItem
{
    public string? Value { get; set; }
}

/// <summary>沒有 [CacheName] 的快取項目（ABP 以型別名推導快取名稱）。</summary>
public sealed class QACK_PlainCacheItem
{
    public string? Value { get; set; }
}

/// <summary>記錄寫入鍵的 <see cref="IDistributedCache"/> 替身（記憶體存放，不連 Redis）。</summary>
public sealed class QACK_RecordingDistributedCache : IDistributedCache
{
    private readonly Dictionary<string, byte[]> _store = new(StringComparer.Ordinal);

    public List<string> Keys { get; } = [];

    public byte[]? Get(string key)
    {
        lock (_store)
        {
            return _store.TryGetValue(key, out var value) ? value : null;
        }
    }

    public Task<byte[]?> GetAsync(string key, CancellationToken token = default)
    {
        return Task.FromResult(Get(key));
    }

    public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
    {
        lock (_store)
        {
            Keys.Add(key);
            _store[key] = value;
        }
    }

    public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
    {
        Set(key, value, options);
        return Task.CompletedTask;
    }

    public void Refresh(string key)
    {
    }

    public Task RefreshAsync(string key, CancellationToken token = default)
    {
        return Task.CompletedTask;
    }

    public void Remove(string key)
    {
        lock (_store)
        {
            _store.Remove(key);
        }
    }

    public Task RemoveAsync(string key, CancellationToken token = default)
    {
        Remove(key);
        return Task.CompletedTask;
    }
}
