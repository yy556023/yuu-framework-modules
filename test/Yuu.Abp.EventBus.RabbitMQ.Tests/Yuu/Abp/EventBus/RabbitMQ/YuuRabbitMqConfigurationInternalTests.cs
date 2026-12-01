using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using Shouldly;
using Volo.Abp;
using Volo.Abp.EventBus.Distributed;
using Volo.Abp.EventBus.RabbitMq;
using Xunit;

namespace Yuu.Abp.EventBus.RabbitMQ.Tests;

/// <summary>
/// 套件內部設定回歸：角色只能停用處理，背景角色不得使用隱含的 broker 身分。
/// </summary>
public class YuuRabbitMqConfigurationInternalTests
{
    /// <summary>
    /// 已被服務停用的 box，在背景角色啟用時仍必須保持停用。
    /// </summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task Role_only_disables_service_boxesAsync(bool role, bool serviceEnabled, bool expected)
    {
        using var app = await CreateAsync(role, "internal-user", "internal-dummy", services =>
            services.Configure<AbpDistributedEventBusOptions>(options =>
            {
                options.Outboxes.Configure("internal", box => box.IsSendingEnabled = serviceEnabled);
                options.Inboxes.Configure("internal", box => box.IsProcessingEnabled = serviceEnabled);
            }));
        app.CreateServiceProvider();
        var options = app.ServiceProvider.GetRequiredService<IOptions<AbpDistributedEventBusOptions>>().Value;

        options.Outboxes["internal"].IsSendingEnabled.ShouldBe(expected);
        options.Inboxes["internal"].IsProcessingEnabled.ShouldBe(expected);
    }

    /// <summary>
    /// 缺鍵與空白均應在組成模組時拒絕，訊息只指出缺少的鍵。
    /// </summary>
    [Theory]
    [InlineData(null, "internal-dummy", "RabbitMq:Username")]
    [InlineData("", "internal-dummy", "RabbitMq:Username")]
    [InlineData("  ", "internal-dummy", "RabbitMq:Username")]
    [InlineData("internal-user", null, "RabbitMq:Password")]
    [InlineData("internal-user", "", "RabbitMq:Password")]
    [InlineData("internal-user", "  ", "RabbitMq:Password")]
    public async Task Background_role_requires_explicit_credentialsAsync(string? username, string? password, string key)
    {
        var exception = await Should.ThrowAsync<Exception>(async () =>
        {
            using var app = await CreateAsync(true, username, password);
        });

        exception.ToString().ShouldContain(key);
        exception.ToString().ShouldNotContain("internal-dummy");
    }

    /// <summary>
    /// API 角色沒有 broker 憑證仍可完成初始化。
    /// </summary>
    [Fact]
    public async Task Api_role_starts_without_credentialsAsync()
    {
        using var app = await CreateAsync(false, null, null);
        await app.InitializeAsync();
        await app.ShutdownAsync();
    }

    /// <summary>
    /// 即使 API 角色不要求憑證，直接發布也不能默默使用 guest 身分。
    /// </summary>
    [Fact]
    public async Task Publisher_headers_reject_missing_usernameAsync()
    {
        using var app = await CreateAsync(false, null, null);
        app.CreateServiceProvider();
        var bus = app.ServiceProvider.GetRequiredService<RabbitMqDistributedEventBus>();
        var setHeaders = typeof(YuuRabbitMqDistributedEventBus)
            .GetMethod("SetEventMessageHeaders", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var properties = new BasicProperties();

        var exception = Should.Throw<TargetInvocationException>(() => setHeaders.Invoke(bus, [properties, null]));

        exception.InnerException.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("RabbitMq:Username");
        properties.UserId.ShouldBeNull();
    }

    private static async Task<IAbpApplicationWithInternalServiceProvider> CreateAsync(
        bool role, string? username, string? password, Action<IServiceCollection>? configure = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["BackgroundProcessing:Enabled"] = role.ToString(),
            ["RabbitMq:Username"] = username,
            ["RabbitMq:Password"] = password,
        };
        return await AbpApplicationFactory.CreateAsync<YuuAbpEventBusRabbitMqModule>(options =>
        {
            options.Services.ReplaceConfiguration(TestConfiguration.Build(values));
            configure?.Invoke(options.Services);
        });
    }
}