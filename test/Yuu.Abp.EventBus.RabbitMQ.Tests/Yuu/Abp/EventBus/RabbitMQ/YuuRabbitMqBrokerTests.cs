using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using Shouldly;
using Volo.Abp;
using Volo.Abp.EventBus.RabbitMq;
using Volo.Abp.Modularity;
using Xunit;

namespace Yuu.Abp.EventBus.RabbitMQ.Tests;

/// <summary>
/// 規格 §2.1「啟動時依服務提供的主題設定 JSON 宣告 exchange／queue／binding（<c>RabbitMq:ProvisionTopology</c>）」與
/// 「API 角色不連 broker」，以真本機 RabbitMQ 的一次性 vhost 驗證（每個案例自建 vhost，結束整個刪除）。
/// 路由以 mandatory＋publisher confirms 實際發送一則訊息到沒有 consumer 的 audit queue 讀回，證明 binding 確實建立。
/// </summary>
public sealed class YuuRabbitMqBrokerTests : IAsyncLifetime
{
    private const string RetiredExchange = "yuu-test-retired-v0";
    private const string AuditQueue = "yuu-test-audit-v1";

    private readonly RabbitMqTestVhost _vhost = new();
    private IAbpApplicationWithInternalServiceProvider? _app;
    private bool _startFailed;

    public Task InitializeAsync()
    {
        return _vhost.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        if (_app != null)
        {
            try
            {
                await _app.ShutdownAsync();
            }
            catch (Exception) when (_startFailed)
            {
                // 初始化失敗的應用關閉時可能再拋；該案例的斷言已完成，只需確保釋放與 vhost 清除。
            }

            _app.Dispose();
        }

        await _vhost.DisposeAsync();
    }

    [Fact]
    public async Task Background_role_with_provisioning_declares_service_topology_and_deletes_retired_exchange()
    {
        await DeclareExchangeAsync(RetiredExchange);

        await StartAsync(background: "true", provisionTopology: "true");

        (await _vhost.ExchangeExistsAsync(YuuRabbitMqPublisherTests.Exchange)).ShouldBeTrue();
        (await _vhost.ExchangeExistsAsync("yuu-test-peer-events-v1")).ShouldBeTrue();
        (await _vhost.QueueExistsAsync(YuuRabbitMqPublisherTests.ClientQueue)).ShouldBeTrue();
        (await _vhost.QueueExistsAsync(AuditQueue)).ShouldBeTrue();
        (await _vhost.ExchangeExistsAsync(RetiredExchange)).ShouldBeFalse();
        (await PublishAndReadAuditAsync("Yuu.Test.Ping.v1")).ShouldBeTrue("binding from JSON should route to the audit queue");
    }

    /// <summary>
    /// 不建拓撲的環境（帳號權限不足）：部署未預建自身 exchange／queue 時拒絕啟動，且不會順手建出 JSON 裡的資源。
    /// </summary>
    [Fact]
    public async Task Background_role_without_provisioning_refuses_to_start_when_own_resources_are_missing()
    {
        await Should.ThrowAsync<Exception>(() => StartAsync(background: "true", provisionTopology: "false"));

        (await _vhost.ExchangeExistsAsync(YuuRabbitMqPublisherTests.Exchange)).ShouldBeFalse();
        (await _vhost.QueueExistsAsync(AuditQueue)).ShouldBeFalse();
    }

    /// <summary>
    /// 不建拓撲且部署已預建自身 exchange／queue：正常啟動，但不建 JSON 中其他資源、不刪退役 exchange。
    /// </summary>
    [Fact]
    public async Task Background_role_without_provisioning_starts_on_predeployed_resources_and_changes_nothing_else()
    {
        await DeclareExchangeAsync(YuuRabbitMqPublisherTests.Exchange);
        await DeclareQueueAsync(YuuRabbitMqPublisherTests.ClientQueue);
        await DeclareExchangeAsync(RetiredExchange);

        await StartAsync(background: "true", provisionTopology: "false");

        (await _vhost.QueueExistsAsync(AuditQueue)).ShouldBeFalse();
        (await _vhost.ExchangeExistsAsync("yuu-test-peer-events-v1")).ShouldBeFalse();
        (await _vhost.ExchangeExistsAsync(RetiredExchange)).ShouldBeTrue();
    }

    /// <summary>
    /// API 角色即使開著 ProvisionTopology 也不連 broker：vhost 裡什麼都沒被建立、退役 exchange 也沒被刪。
    /// </summary>
    [Fact]
    public async Task Api_role_does_not_touch_the_broker_even_when_provisioning_is_enabled()
    {
        await DeclareExchangeAsync(RetiredExchange);

        await StartAsync(background: "false", provisionTopology: "true");
        // ABP 原生 consumer 以計時器延後連線；等過其重試週期，確認期間沒有任何連線進到本 vhost。
        await Task.Delay(TimeSpan.FromSeconds(8));

        (await _vhost.ConnectionCountAsync()).ShouldBe(0);

        (await _vhost.ExchangeExistsAsync(YuuRabbitMqPublisherTests.Exchange)).ShouldBeFalse();
        (await _vhost.QueueExistsAsync(YuuRabbitMqPublisherTests.ClientQueue)).ShouldBeFalse();
        (await _vhost.QueueExistsAsync(AuditQueue)).ShouldBeFalse();
        (await _vhost.ExchangeExistsAsync(RetiredExchange)).ShouldBeTrue();
    }

    private async Task StartAsync(string background, string provisionTopology)
    {
        var values = _vhost.ConnectionSettings();
        values["BackgroundProcessing:Enabled"] = background;
        values["RabbitMq:ProvisionTopology"] = provisionTopology;
        values["ConnectionStrings:Default"] = "Data Source=:memory:";
        var app = await AbpApplicationFactory.CreateAsync<BrokerTestModule>(options =>
        {
            options.UseAutofac();
            options.Services.ReplaceConfiguration(TestConfiguration.Build(values));
        });
        _app = app;
        _startFailed = true;
        await app.InitializeAsync();
        _startFailed = false;
    }

    private async Task DeclareExchangeAsync(string name)
    {
        await using var connection = await _vhost.ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();
        await channel.ExchangeDeclareAsync(name, ExchangeType.Direct, durable: true, autoDelete: false);
    }

    private async Task DeclareQueueAsync(string name)
    {
        await using var connection = await _vhost.ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();
        await channel.QueueDeclareAsync(name, durable: true, exclusive: false, autoDelete: false);
    }

    private async Task<bool> PublishAndReadAuditAsync(string routingKey)
    {
        await using var connection = await _vhost.ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(
            publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true));
        await channel.BasicPublishAsync(YuuRabbitMqPublisherTests.Exchange, routingKey, mandatory: true,
            new BasicProperties { MessageId = Guid.NewGuid().ToString("N") }, new byte[] { 1 });
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var result = await channel.BasicGetAsync(AuditQueue, autoAck: true);
            if (result != null)
            {
                return true;
            }

            await Task.Delay(100);
        }

        return false;
    }
}

/// <summary>
/// 真 broker 測試：受測模組＋服務提供的拓撲 JSON、退役清單、exchange／client 名稱。
/// </summary>
[DependsOn(typeof(SqliteEventBoxesTestModule))]
public class BrokerTestModule : AbpModule
{
    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        Configure<AbpRabbitMqEventBusOptions>(options =>
        {
            options.ExchangeName = YuuRabbitMqPublisherTests.Exchange;
            options.ClientName = YuuRabbitMqPublisherTests.ClientQueue;
        });
        Configure<YuuRabbitMqEventBusOptions>(options =>
        {
            options.TopologyDefinitionJson = YuuRabbitMqPublisherTests.TopologyJson;
            options.RetiredExchanges.Add("yuu-test-retired-v0");
            options.MandatoryRouteEventNamePrefixes.Add(YuuRabbitMqPublisherTests.MandatoryPrefix);
        });
    }
}