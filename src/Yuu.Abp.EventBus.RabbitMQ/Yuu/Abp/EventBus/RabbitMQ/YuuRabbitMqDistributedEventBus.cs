using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using Volo.Abp.DependencyInjection;
using Volo.Abp.EventBus;
using Volo.Abp.EventBus.Distributed;
using Volo.Abp.EventBus.Local;
using Volo.Abp.EventBus.RabbitMq;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.RabbitMQ;
using Volo.Abp.Threading;
using Volo.Abp.Timing;
using Volo.Abp.Tracing;
using Volo.Abp.Uow;

namespace Yuu.Abp.EventBus.RabbitMQ;

/// <summary>
/// ABP 原生 RabbitMQ bus 的角色閘門。API 僅寫 Outbox，worker 才建立訂閱並處理 Inbox。
/// 不另建傳輸、輪詢或重試；批次 Outbox 使用 ABP 10.6 的 publisher confirms。
/// </summary>
[Dependency(ReplaceServices = true)]
[ExposeServices(typeof(IDistributedEventBus), typeof(IRabbitMqDistributedEventBus), typeof(RabbitMqDistributedEventBus))]
public class YuuRabbitMqDistributedEventBus : RabbitMqDistributedEventBus
{
    private readonly IConfiguration _configuration;
    private readonly YuuRabbitMqEventBusOptions _yuuRabbitMqEventBusOptions;

    /// <summary>
    /// 沿用框架相依，只注入設定以控制背景角色。
    /// </summary>
    public YuuRabbitMqDistributedEventBus(
        IOptions<AbpRabbitMqEventBusOptions> abpRabbitMqEventBusOptions,
        IConnectionPool connectionPool,
        IRabbitMqSerializer rabbitMqSerializer,
        IServiceScopeFactory serviceScopeFactory,
        IOptions<AbpDistributedEventBusOptions> abpDistributedEventBusOptions,
        IRabbitMqMessageConsumerFactory rabbitMqMessageConsumerFactory,
        ICurrentTenant currentTenant,
        IUnitOfWorkManager unitOfWorkManager,
        IGuidGenerator guidGenerator,
        IClock clock,
        IEventHandlerInvoker eventHandlerInvoker,
        ILocalEventBus localEventBus,
        ICorrelationIdProvider correlationIdProvider,
        IConfiguration configuration,
        IOptions<YuuRabbitMqEventBusOptions> yuuRabbitMqEventBusOptions)
        : base(abpRabbitMqEventBusOptions, connectionPool, rabbitMqSerializer, serviceScopeFactory,
            abpDistributedEventBusOptions, rabbitMqMessageConsumerFactory, currentTenant,
            unitOfWorkManager, guidGenerator, clock, eventHandlerInvoker, localEventBus, correlationIdProvider)
    {
        _configuration = configuration;
        _yuuRabbitMqEventBusOptions = yuuRabbitMqEventBusOptions.Value;
    }

    /// <summary>
    /// 使用 broker 會驗證的 UserId 屬性標示發布者，不信任 payload 或一般同名 header。
    /// </summary>
    protected override void SetEventMessageHeaders(IBasicProperties properties, Dictionary<string, object>? headersArguments)
    {
        // broker 驗證 UserId 與連線身分一致，不信任 payload 中的同名欄位。
        var publisherUserName = _configuration["RabbitMq:Username"];
        if (string.IsNullOrWhiteSpace(publisherUserName))
        {
            throw new InvalidOperationException("RabbitMq:Username is required to publish events.");
        }

        base.SetEventMessageHeaders(properties, headersArguments);
        properties.UserId = publisherUserName;
    }

    /// <summary>
    /// 單筆與直接發布同樣等待 broker 確認；批次 Outbox 沿用 ABP 的確認 channel。
    /// </summary>
    protected override async Task PublishAsync(string eventName, byte[] body,
        Dictionary<string, object>? headersArguments = null, Guid? eventId = null,
        string? correlationId = null)
    {
        using var channel = await (await ConnectionPool.GetAsync(AbpRabbitMqEventBusOptions.ConnectionName))
            .CreateChannelAsync(new CreateChannelOptions(
                publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true));
        await PublishAsync(channel, eventName, body, headersArguments, eventId, correlationId);
    }

    /// <summary>
    /// 無路由必須讓確認失敗，不讓原 Outbox 被當成已送出；保留原傳輸身分供重送去重。
    /// </summary>
    protected override async Task PublishAsync(IChannel channel, string eventName, byte[] body,
        Dictionary<string, object>? headersArguments = null, Guid? eventId = null,
        string? correlationId = null)
    {
        // ABP 10.6 此擴充點固定 mandatory:false；只收斂組包與送出，
        // 不複製 Outbox 批次、送出通知或重試流程。mandatory 不能代替完整 binding 驗證。
        await EnsureExchangeExistsAsync(channel);
        var properties = new BasicProperties
        {
            DeliveryMode = DeliveryModes.Persistent,
            MessageId = (eventId ?? GuidGenerator.Create()).ToString("N"),
            CorrelationId = correlationId,
        };
        SetEventMessageHeaders(properties, headersArguments);
        await channel.BasicPublishAsync(AbpRabbitMqEventBusOptions.ExchangeName, eventName,
            mandatory: RequiresRoute(eventName), basicProperties: properties, body: body);
    }

    /// <summary>
    /// 服務指定的事件前綴必須有路由；其餘框架事件沿用 ABP 語意，避免阻塞整批 Outbox。
    /// </summary>
    private bool RequiresRoute(string eventName)
    {
        return _yuuRabbitMqEventBusOptions.MandatoryRouteEventNamePrefixes
            .Any(prefix => eventName.StartsWith(prefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// 部署拓撲缺失時停止發布，不由框架補建不完整的 exchange。
    /// </summary>
    protected override async Task EnsureExchangeExistsAsync(IChannel channel)
    {
        await channel.ExchangeDeclarePassiveAsync(AbpRabbitMqEventBusOptions.ExchangeName);
    }

    /// <summary>
    /// 背景角色先建立（或驗證）業務事件拓撲，再交框架訂閱；API 角色不連 broker。
    /// </summary>
    public override void Initialize()
    {
        if (!_configuration.GetValue("BackgroundProcessing:Enabled", false))
        {
            return;
        }

        // API 角色不解析拓撲也不建立連線；背景角色必須提供完整定義。
        var provisionTopology = _configuration.GetValue("RabbitMq:ProvisionTopology", true);
        if (provisionTopology && string.IsNullOrWhiteSpace(_yuuRabbitMqEventBusOptions.TopologyDefinitionJson))
        {
            throw new InvalidOperationException("TopologyDefinitionJson is required when RabbitMq:ProvisionTopology is enabled.");
        }

        AsyncHelper.RunSync(async () =>
        {
            var connection = await ConnectionPool.GetAsync(AbpRabbitMqEventBusOptions.ConnectionName);
            if (provisionTopology)
            {
                using (var provision = await connection.CreateChannelAsync())
                {
                    await YuuRabbitMqTopologyProvisioner.ProvisionAsync(provision, _yuuRabbitMqEventBusOptions.TopologyDefinitionJson!);
                }

                // 404 會關閉 channel，每個退役 exchange 都使用獨立 channel。
                foreach (var exchange in _yuuRabbitMqEventBusOptions.RetiredExchanges)
                {
                    using var cleanup = await connection.CreateChannelAsync();
                    await YuuRabbitMqTopologyProvisioner.DeleteExchangesAsync(cleanup, [exchange]);
                }
            }

            // ABP consumer 仍會重宣告本端資源及本端訂閱；passive 只驗本端物件存在。
            using var channel = await connection.CreateChannelAsync();
            await channel.ExchangeDeclarePassiveAsync(AbpRabbitMqEventBusOptions.ExchangeName);
            await channel.QueueDeclarePassiveAsync(AbpRabbitMqEventBusOptions.ClientName);
        });
        base.Initialize();
    }
}