using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Volo.Abp.EventBus.Distributed;
using Volo.Abp.EventBus.RabbitMq;
using Volo.Abp.Modularity;
using Volo.Abp.RabbitMQ;

namespace Yuu.Abp.EventBus.RabbitMQ;

/// <summary>
/// 沿用 ABP Inbox／Outbox，只集中角色閘門、傳輸與失敗政策。
/// </summary>
[DependsOn(typeof(AbpEventBusRabbitMqModule))]
public class YuuAbpEventBusRabbitMqModule : AbpModule
{
    /// <inheritdoc />
    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        var configuration = context.Services.GetConfiguration();
        if (configuration.GetValue("BackgroundProcessing:Enabled", false))
        {
            // 背景角色必須明確提供身分；不輸出憑證值，也不退回 guest。
            string[] credentialKeys = ["RabbitMq:Username", "RabbitMq:Password"];
            foreach (var key in credentialKeys)
            {
                if (string.IsNullOrWhiteSpace(configuration[key]))
                {
                    throw new InvalidOperationException($"{key} is required when BackgroundProcessing:Enabled is true.");
                }
            }
        }

        Configure<AbpRabbitMqOptions>(options =>
        {
            var section = configuration.GetSection("RabbitMq");
            options.Connections.Default.HostName = section.GetValue("Host", "localhost")!;
            options.Connections.Default.Port = section.GetValue("Port", 5672);
            options.Connections.Default.VirtualHost = section.GetValue("VirtualHost", "/")!;
            options.Connections.Default.UserName = section["Username"] ?? string.Empty;
            options.Connections.Default.Password = section["Password"] ?? string.Empty;
        });
        Configure<AbpRabbitMqEventBusOptions>(options =>
        {
            // 名稱由服務透過 ABP 選項或設定區段提供，套件只給共用 prefetch 預設。
            options.PrefetchCount = 16;
            configuration.GetSection("RabbitMq:EventBus").Bind(options);
        });
        Configure<AbpEventBusBoxesOptions>(options =>
        {
            options.InboxProcessorFailurePolicy = InboxProcessorFailurePolicy.RetryLater;
            options.InboxProcessorMaxRetryCount = 3;
            options.BatchPublishOutboxEvents = true;
        });
    }

    /// <inheritdoc />
    public override void PostConfigureServices(ServiceConfigurationContext context)
    {
        var enabled = context.Services.GetConfiguration().GetValue("BackgroundProcessing:Enabled", false);
        // 角色只能關閉處理，不得重新開啟服務明確停用的 box。
        context.Services.PostConfigure<AbpDistributedEventBusOptions>(options =>
        {
            foreach (var outbox in options.Outboxes.Values)
            {
                outbox.IsSendingEnabled &= enabled;
            }

            foreach (var inbox in options.Inboxes.Values)
            {
                inbox.IsProcessingEnabled &= enabled;
            }
        });
    }
}