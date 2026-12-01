using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RabbitMQ.Client;
using Shouldly;
using Volo.Abp;
using Volo.Abp.EntityFrameworkCore;
using Volo.Abp.EventBus;
using Volo.Abp.EventBus.Distributed;
using Volo.Abp.EventBus.RabbitMq;
using Volo.Abp.Modularity;
using Volo.Abp.RabbitMQ;
using Volo.Abp.Uow;
using Xunit;

namespace Yuu.Abp.EventBus.RabbitMQ.Tests;

/// <summary>
/// 規格 §2.1／§2.4 <c>Yuu.Abp.EventBus.RabbitMQ</c> 模組接線：替換 ABP 事件匯流排與 Inbox 處理器、Inbox／Outbox 預設
/// （RetryLater、最多 3 次、批次發送）、Outbox 發送／Inbox 處理跟角色開關連動、<c>RabbitMq:*</c> 連線設定；
/// API 角色的事件只寫 Outbox、完全不碰 broker（連線池與 consumer factory 以替身觀察）。
/// 對照 Admin <c>AdminMessagingModule</c>、<c>AdminEntityFrameworkCoreModule</c> 第 96–118 行。
/// </summary>
public class YuuEventBusModuleTests
{
    [Fact]
    public async Task Module_replaces_distributed_event_bus_and_inbox_processor()
    {
        using var app = await StartAsync(background: "false");

        app.ServiceProvider.GetRequiredService<IDistributedEventBus>().ShouldBeAssignableTo<YuuRabbitMqDistributedEventBus>();
        app.ServiceProvider.GetRequiredService<RabbitMqDistributedEventBus>().ShouldBeAssignableTo<YuuRabbitMqDistributedEventBus>();
        app.ServiceProvider.GetRequiredService<IInboxProcessor>().ShouldBeAssignableTo<YuuInboxProcessor>();
    }

    [Fact]
    public async Task Event_boxes_default_to_retry_later_three_attempts_and_batch_publishing()
    {
        using var app = await StartAsync(background: "false");

        var options = app.ServiceProvider.GetRequiredService<IOptions<AbpEventBusBoxesOptions>>().Value;
        options.InboxProcessorFailurePolicy.ShouldBe(InboxProcessorFailurePolicy.RetryLater);
        options.InboxProcessorMaxRetryCount.ShouldBe(3);
        options.BatchPublishOutboxEvents.ShouldBeTrue();
    }

    /// <summary>
    /// 服務只宣告 box（未自行設定旗標）；缺鍵視同 API 角色（Admin fail-safe）。
    /// </summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public async Task Outbox_sending_and_inbox_processing_follow_the_role_switch(string? background, bool expected)
    {
        using var app = await StartAsync(background, substituteTransport: true);

        var options = app.ServiceProvider.GetRequiredService<IOptions<AbpDistributedEventBusOptions>>().Value;
        options.Outboxes[SqliteEventBoxesTestModule.BoxName].IsSendingEnabled.ShouldBe(expected);
        options.Inboxes[SqliteEventBoxesTestModule.BoxName].IsProcessingEnabled.ShouldBe(expected);
    }

    [Fact]
    public async Task RabbitMq_settings_map_to_the_default_abp_connection()
    {
        using var app = await StartAsync("false", extra: new Dictionary<string, string?>
        {
            ["RabbitMq:Host"] = "rabbit.yuu.test",
            ["RabbitMq:Port"] = "5999",
            ["RabbitMq:VirtualHost"] = "yuu-test-vhost",
            ["RabbitMq:Username"] = "yuu-test-user",
            ["RabbitMq:Password"] = "yuu-test-dummy",
        });

        var connection = app.ServiceProvider.GetRequiredService<IOptions<AbpRabbitMqOptions>>().Value.Connections.Default;
        connection.HostName.ShouldBe("rabbit.yuu.test");
        connection.Port.ShouldBe(5999);
        connection.VirtualHost.ShouldBe("yuu-test-vhost");
        connection.UserName.ShouldBe("yuu-test-user");
        connection.Password.ShouldBe("yuu-test-dummy");
    }

    /// <summary>
    /// API 角色：應用啟動與發布事件都不向連線池要連線、不建 consumer；事件只落在 Outbox 表，等待一段時間後仍未被送出。
    /// </summary>
    [Fact]
    public async Task Api_role_never_touches_the_broker_and_events_go_to_outbox_only()
    {
        var pool = Substitute.For<IConnectionPool>();
        var factory = Substitute.For<IRabbitMqMessageConsumerFactory>();
        using var app = await StartAsync("false", pool: pool, factory: factory);

        var unitOfWorkManager = app.ServiceProvider.GetRequiredService<IUnitOfWorkManager>();
        using (var uow = unitOfWorkManager.Begin(requiresNew: true, isTransactional: true))
        {
            await app.ServiceProvider.GetRequiredService<IDistributedEventBus>()
                .PublishAsync(new YuuTestPingEto { Marker = Guid.NewGuid() }, onUnitOfWorkComplete: true, useOutbox: true);
            await uow.CompleteAsync();
        }

        await Task.Delay(TimeSpan.FromSeconds(3));

        (await CountOutboxAsync(app)).ShouldBe(1);
        pool.ReceivedCalls().ShouldBeEmpty();
        factory.ReceivedCalls().ShouldBeEmpty();
    }

    private static async Task<int> CountOutboxAsync(IAbpApplicationWithInternalServiceProvider app)
    {
        using var uow = app.ServiceProvider.GetRequiredService<IUnitOfWorkManager>().Begin(requiresNew: true);
        var db = await app.ServiceProvider.GetRequiredService<IDbContextProvider<EventBoxesTestDbContext>>().GetDbContextAsync();
        var count = await db.OutgoingEvents.CountAsync(x => x.EventName == YuuTestPingEto.EventName);
        await uow.CompleteAsync();
        return count;
    }

    private static async Task<IAbpApplicationWithInternalServiceProvider> StartAsync(
        string? background, bool substituteTransport = false, Dictionary<string, string?>? extra = null,
        IConnectionPool? pool = null, IRabbitMqMessageConsumerFactory? factory = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = "Data Source=:memory:",
            // 不可連的位址：API 角色若誤連 broker 不會連到任何實際環境。
            ["RabbitMq:Host"] = "127.0.0.1",
            ["RabbitMq:Port"] = "1",
            ["RabbitMq:Username"] = "yuu-test-offline",
            ["RabbitMq:Password"] = "yuu-test-offline",
            ["RabbitMq:ProvisionTopology"] = "false",
        };
        if (background != null)
        {
            values["BackgroundProcessing:Enabled"] = background;
        }

        foreach (var (key, value) in extra ?? [])
        {
            values[key] = value;
        }

        if (substituteTransport || background == "true")
        {
            pool ??= Substitute.For<IConnectionPool>();
            factory ??= Substitute.For<IRabbitMqMessageConsumerFactory>();
            var connection = Substitute.For<IConnection>();
            var channel = Substitute.For<IChannel>();
            pool.GetAsync(Arg.Any<string>()).Returns(connection);
            connection.CreateChannelAsync(Arg.Any<CreateChannelOptions>(), Arg.Any<CancellationToken>()).Returns(channel);
            channel.QueueDeclarePassiveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new QueueDeclareOk("queue", 0, 0)));
        }

        var app = await AbpApplicationFactory.CreateAsync<SqliteEventBoxesTestModule>(options =>
        {
            options.UseAutofac();
            options.Services.ReplaceConfiguration(TestConfiguration.Build(values));
            options.Services.Configure<AbpRabbitMqEventBusOptions>(bus =>
            {
                bus.ExchangeName = YuuRabbitMqPublisherTests.Exchange;
                bus.ClientName = YuuRabbitMqPublisherTests.ClientQueue;
            });
            if (pool != null)
            {
                options.Services.AddSingleton(new TransportOverride(pool, factory!));
            }
        });
        await app.InitializeAsync();
        return app;
    }
}

/// <summary>
/// 把連線池與 consumer factory 換成替身（在所有模組 ConfigureServices 之後覆蓋，觀察是否被呼叫）。
/// </summary>
public sealed record TransportOverride(IConnectionPool Pool, IRabbitMqMessageConsumerFactory Factory);

[EventName(EventName)]
public class YuuTestPingEto
{
    public const string EventName = "K2.Test.Ping.v1";

    public Guid Marker { get; set; }
}