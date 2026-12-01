using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Shouldly;
using Volo.Abp.EventBus;
using Volo.Abp.EventBus.Distributed;
using Volo.Abp.EventBus.Local;
using Volo.Abp.EventBus.RabbitMq;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.RabbitMQ;
using Volo.Abp.Timing;
using Volo.Abp.Tracing;
using Volo.Abp.Uow;
using Xunit;

namespace Yuu.Abp.EventBus.RabbitMQ.Tests;

/// <summary>
/// 規格 §2.4「Admin 既有行為全部納入」＋「寫死改選項」：發布端的 broker 身分（UserId 取自 <c>RabbitMq:Username</c>）、
/// 強制路由前綴（mandatory publish）、單筆與批次 publisher confirms、啟動時被動確認 exchange、API 角色不連 broker、
/// 依服務提供的拓撲 JSON 與退役清單建立／清除（<c>RabbitMq:ProvisionTopology</c>）。
/// 逐案對照 Admin <c>AdminPublisherIdentityTests</c>；transport 用替身，不冒充真 broker 證據（真 broker 見 <see cref="YuuRabbitMqBrokerTests"/>）。
/// </summary>
public class YuuRabbitMqPublisherTests
{
    public const string Exchange = "yuu-test-business-events-v1";
    public const string ClientQueue = "yuu-test-business-events-v1";
    public const string MandatoryPrefix = "K2.Test.";

    public const string TopologyJson = """
        {
          "exchanges": [
            { "name": "yuu-test-business-events-v1", "type": "direct", "durable": true, "auto_delete": false, "arguments": {} },
            { "name": "yuu-test-peer-events-v1", "type": "direct", "durable": true, "auto_delete": false, "arguments": {} }
          ],
          "queues": [
            { "name": "yuu-test-business-events-v1", "durable": true, "auto_delete": false, "arguments": {} },
            { "name": "yuu-test-audit-v1", "durable": true, "auto_delete": false, "arguments": { "x-queue-type": "quorum" } }
          ],
          "bindings": [
            { "source": "yuu-test-business-events-v1", "destination": "yuu-test-business-events-v1", "destination_type": "queue", "routing_key": "K2.Test.Ping.v1", "arguments": {} },
            { "source": "yuu-test-business-events-v1", "destination": "yuu-test-audit-v1", "destination_type": "queue", "routing_key": "K2.Test.Ping.v1", "arguments": {} },
            { "source": "yuu-test-peer-events-v1", "destination": "yuu-test-business-events-v1", "destination_type": "queue", "routing_key": "K2.Test.PeerPing.v1", "arguments": {} }
          ]
        }
        """;

    [Theory]
    [InlineData("K2.Test.Ping.v1")]
    [InlineData("K2.Test.CloudOperationRequested.v1")]
    public async Task Prefixed_events_carry_broker_publisher_identity_require_route_and_preserve_delivery(string eventName)
    {
        var channel = Substitute.For<IChannel>();
        BasicProperties? sent = null;
        ReadOnlyMemory<byte> sentBody = default;
        channel.BasicPublishAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(),
                Arg.Any<BasicProperties>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.ArgAt<string>(0).ShouldBe(Exchange);
                call.ArgAt<string>(1).ShouldBe(eventName);
                call.ArgAt<bool>(2).ShouldBeTrue();
                sent = call.Arg<BasicProperties>();
                sentBody = call.Arg<ReadOnlyMemory<byte>>();
                return ValueTask.CompletedTask;
            });
        var bus = new Publisher(channel, "yuu-test-publisher");
        var messageId = Guid.NewGuid();
        byte[] body = [1, 2, 3, 4];

        await bus.SendAsync(eventName, body, messageId, new() { ["UserId"] = "forged-user", ["trace-test"] = "preserved" });

        sent.ShouldNotBeNull();
        sent.UserId.ShouldBe("yuu-test-publisher");
        sent.MessageId.ShouldBe(messageId.ToString("N"));
        sent.CorrelationId.ShouldBe("isolated-correlation");
        sent.DeliveryMode.ShouldBe(DeliveryModes.Persistent);
        sent.Headers!["trace-test"].ShouldBe("preserved");
        sentBody.ToArray().ShouldBe(body);
    }

    /// <summary>
    /// 不符服務設定前綴的框架事件（ABP Identity 等）不要求路由，避免被退回後擋住整批 Outbox。
    /// </summary>
    [Theory]
    [InlineData("Volo.Abp.Users.User.Created")]
    [InlineData("Clouds.AdminLedgerEntry.v1")]
    [InlineData("k2.test.lowercase.v1")]
    public async Task Events_outside_configured_prefixes_do_not_require_route(string eventName)
    {
        var channel = Substitute.For<IChannel>();
        bool? mandatory = null;
        channel.BasicPublishAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(),
                Arg.Any<BasicProperties>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                mandatory = call.ArgAt<bool>(2);
                return ValueTask.CompletedTask;
            });
        var bus = new Publisher(channel, "yuu-test-publisher");

        await bus.SendAsync(eventName, [1], Guid.NewGuid(), new());

        mandatory.ShouldBe(false);
    }

    [Fact]
    public async Task Every_configured_prefix_requires_route()
    {
        var channel = Substitute.For<IChannel>();
        var published = new List<(string Name, bool Mandatory)>();
        channel.BasicPublishAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(),
                Arg.Any<BasicProperties>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                published.Add((call.ArgAt<string>(1), call.ArgAt<bool>(2)));
                return ValueTask.CompletedTask;
            });
        var bus = new Publisher(channel, "yuu-test-publisher", prefixes: ["K2.Test.", "K2.Other."]);

        await bus.SendAsync("K2.Test.A.v1", [1], Guid.NewGuid(), new());
        await bus.SendAsync("K2.Other.B.v1", [1], Guid.NewGuid(), new());
        await bus.SendAsync("Volo.Abp.C", [1], Guid.NewGuid(), new());

        published.ShouldBe([("K2.Test.A.v1", true), ("K2.Other.B.v1", true), ("Volo.Abp.C", false)]);
    }

    [Fact]
    public async Task Outbox_batch_with_leading_framework_event_still_requires_route_for_prefixed_event()
    {
        var (channel, pool, _) = Transport();
        var published = new List<(string Name, bool Mandatory)>();
        channel.BasicPublishAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(),
                Arg.Any<BasicProperties>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                published.Add((call.ArgAt<string>(1), call.ArgAt<bool>(2)));
                return ValueTask.CompletedTask;
            });
        OutgoingEventInfo[] events =
        [
            new(Guid.NewGuid(), "Volo.Abp.Users.User.Created", [1], DateTime.UtcNow),
            new(Guid.NewGuid(), "K2.Test.Ping.v1", [2], DateTime.UtcNow)
        ];
        var bus = new Publisher(channel, "yuu-test-publisher", pool);

        await bus.PublishManyFromOutboxAsync(events, new OutboxConfig("isolated"));

        published.ShouldBe([("Volo.Abp.Users.User.Created", false), ("K2.Test.Ping.v1", true)]);
        bus.Sent.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Blank_publisher_identity_rejects_before_transport(string userName)
    {
        var channel = Substitute.For<IChannel>();
        var bus = new Publisher(channel, userName);

        await Should.ThrowAsync<InvalidOperationException>(() => bus.SendAsync("K2.Test.Ping.v1", [1], Guid.NewGuid(), new()));

        await channel.DidNotReceiveWithAnyArgs().BasicPublishAsync("", "", false,
            new BasicProperties(), ReadOnlyMemory<byte>.Empty, CancellationToken.None);
    }

    [Fact]
    public async Task Single_publish_enables_confirmations_and_tracking()
    {
        var channel = Substitute.For<IChannel>();
        var connection = Substitute.For<IConnection>();
        var pool = Substitute.For<IConnectionPool>();
        pool.GetAsync(Arg.Any<string>()).Returns(connection);
        CreateChannelOptions? options = null;
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                options = call.Arg<CreateChannelOptions>();
                return channel;
            });
        var bus = new Publisher(channel, "yuu-test-publisher", pool);

        await bus.SendSingleAsync("K2.Test.Ping.v1", [1], Guid.NewGuid());

        options.ShouldNotBeNull();
        options.PublisherConfirmationsEnabled.ShouldBeTrue();
        options.PublisherConfirmationTrackingEnabled.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publish_waits_for_transport_and_propagates_failure(bool fail)
    {
        var channel = Substitute.For<IChannel>();
        var confirmation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.BasicPublishAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(),
                Arg.Any<BasicProperties>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask(confirmation.Task));
        var bus = new Publisher(channel, "yuu-test-publisher");

        var send = bus.SendAsync("K2.Test.Ping.v1", [1], Guid.NewGuid(), new());
        send.IsCompleted.ShouldBeFalse();
        if (fail)
        {
            var error = new InvalidOperationException("isolated transport failure");
            confirmation.SetException(error);
            (await Should.ThrowAsync<InvalidOperationException>(() => send)).ShouldBeSameAs(error);
        }
        else
        {
            confirmation.SetResult();
            await send;
        }
    }

    /// <summary>
    /// Outbox 單筆與批次入口都走開 confirms 的 channel、保留原 Id／CorrelationId／內容；第一筆失敗即停止且沒有送出通知。
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Outbox_entrypoints_preserve_events_and_stop_on_transport_failure(bool batch, bool fail)
    {
        var channel = Substitute.For<IChannel>();
        var connection = Substitute.For<IConnection>();
        var pool = Substitute.For<IConnectionPool>();
        pool.GetAsync(Arg.Any<string>()).Returns(connection);
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var options = call.Arg<CreateChannelOptions>();
                options.ShouldNotBeNull();
                options.PublisherConfirmationsEnabled.ShouldBeTrue();
                options.PublisherConfirmationTrackingEnabled.ShouldBeTrue();
                return channel;
            });
        OutgoingEventInfo[] events =
        [
            new(Guid.NewGuid(), "K2.Test.Ping.v1", [1, 2], DateTime.UtcNow),
            new(Guid.NewGuid(), "K2.Test.Pong.v1", [3, 4], DateTime.UtcNow)
        ];
        foreach (var outgoing in events)
        {
            outgoing.SetCorrelationId("original-correlation");
        }

        var publishes = 0;
        var error = new InvalidOperationException("isolated broker return");
        channel.BasicPublishAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(),
                Arg.Any<BasicProperties>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var original = events[publishes++];
                call.ArgAt<string>(1).ShouldBe(original.EventName);
                call.ArgAt<bool>(2).ShouldBeTrue();
                var properties = call.Arg<BasicProperties>();
                properties.MessageId.ShouldBe(original.Id.ToString("N"));
                properties.CorrelationId.ShouldBe("original-correlation");
                properties.UserId.ShouldBe("yuu-test-publisher");
                properties.DeliveryMode.ShouldBe(DeliveryModes.Persistent);
                call.Arg<ReadOnlyMemory<byte>>().ToArray().ShouldBe(original.EventData);
                return fail ? new ValueTask(Task.FromException(error)) : ValueTask.CompletedTask;
            });
        var bus = new Publisher(channel, "yuu-test-publisher", pool);

        var send = batch
            ? bus.PublishManyFromOutboxAsync(events, new OutboxConfig("isolated"))
            : bus.PublishFromOutboxAsync(events[0], new OutboxConfig("isolated"));
        if (fail)
        {
            (await Should.ThrowAsync<InvalidOperationException>(() => send)).ShouldBeSameAs(error);
            publishes.ShouldBe(1);
            bus.Sent.Count.ShouldBe(0);
        }
        else
        {
            await send;
            publishes.ShouldBe(batch ? 2 : 1);
            bus.Sent.Count.ShouldBe(publishes);
            for (var index = 0; index < publishes; index++)
            {
                bus.Sent[index].Source.ShouldBe(DistributedEventSource.Outbox);
                bus.Sent[index].EventName.ShouldBe(events[index].EventName);
                ((byte[])bus.Sent[index].EventData).ShouldBe(events[index].EventData);
            }
        }
    }

    /// <summary>
    /// 發布前只被動確認 exchange 存在；缺少時不補建、不吞例外。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publisher_checks_exchange_passively_without_creation(bool missing)
    {
        var (channel, pool, _) = Transport();
        var error = new InvalidOperationException("deployment exchange missing");
        channel.ExchangeDeclarePassiveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => missing ? Task.FromException(error) : Task.CompletedTask);
        var bus = new Publisher(channel, "yuu-test-runtime", pool);

        if (missing)
        {
            (await Should.ThrowAsync<InvalidOperationException>(() => bus.CheckExchangeAsync(channel))).ShouldBeSameAs(error);
        }
        else
        {
            await bus.CheckExchangeAsync(channel);
        }

        await channel.Received(1).ExchangeDeclarePassiveAsync(Exchange, Arg.Any<CancellationToken>());
        channel.ReceivedCalls().ShouldNotContain(c => c.GetMethodInfo().Name == "ExchangeDeclareAsync");
    }

    /// <summary>
    /// <c>RabbitMq:ProvisionTopology=false</c>：背景角色只被動驗證自己的 exchange／client queue，缺少即拒絕啟動、不建 consumer；
    /// API 角色（<c>BackgroundProcessing:Enabled=false</c>）完全不碰連線池與 consumer factory。
    /// </summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void Initialization_without_provisioning_only_checks_own_resources(bool background, bool missingExchange, bool missingQueue)
    {
        var (channel, pool, _) = Transport();
        channel.ExchangeDeclarePassiveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => missingExchange ? Task.FromException(new InvalidOperationException("exchange missing")) : Task.CompletedTask);
        channel.QueueDeclarePassiveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => missingQueue
                ? Task.FromException<QueueDeclareOk>(new InvalidOperationException("queue missing"))
                : Task.FromResult(new QueueDeclareOk("queue", 0, 0)));
        var factory = Substitute.For<IRabbitMqMessageConsumerFactory>();
        var bus = new Publisher(channel, "yuu-test-runtime", pool, factory, background, provisionTopology: "false");

        if (background && (missingExchange || missingQueue))
        {
            Should.Throw<InvalidOperationException>(() => bus.Initialize());
        }
        else
        {
            bus.Initialize();
        }

        if (!background)
        {
            pool.ReceivedCalls().ShouldBeEmpty();
        }

        if (background && !missingExchange && !missingQueue)
        {
            factory.Received(1).Create(
                Arg.Is<ExchangeDeclareConfiguration>(c => c.ExchangeName == Exchange),
                Arg.Is<QueueDeclareConfiguration>(c => c.QueueName == ClientQueue), Arg.Any<string>());
            channel.ReceivedCalls().ShouldContain(c => c.GetMethodInfo().Name == "ExchangeDeclarePassiveAsync");
            channel.ReceivedCalls().ShouldContain(c => c.GetMethodInfo().Name == "QueueDeclarePassiveAsync");
        }
        else
        {
            factory.ReceivedCalls().ShouldBeEmpty();
        }

        channel.ReceivedCalls().ShouldNotContain(c => c.GetMethodInfo().Name == "ExchangeDeclareAsync"
            || c.GetMethodInfo().Name == "QueueDeclareAsync" || c.GetMethodInfo().Name == "QueueBindAsync"
            || c.GetMethodInfo().Name == "ExchangeDeleteAsync");
    }

    /// <summary>
    /// <c>RabbitMq:ProvisionTopology=true</c>（缺鍵時同 Admin 預設 true）：背景角色依服務提供的 JSON 宣告全部 exchange／queue／binding、
    /// 刪除服務列出的退役 exchange，完成後才被動檢查並交框架建立 consumer；API 角色仍不連 broker。
    /// </summary>
    [Theory]
    [InlineData(false, "true")]
    [InlineData(true, "true")]
    [InlineData(true, null)]
    public void Initialization_provisions_service_topology_and_deletes_retired_exchanges(bool background, string? provisionTopology)
    {
        var (channel, pool, _) = Transport();
        channel.QueueDeclarePassiveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new QueueDeclareOk("queue", 0, 0)));
        var factory = Substitute.For<IRabbitMqMessageConsumerFactory>();
        var bus = new Publisher(channel, "yuu-test-runtime", pool, factory, background, provisionTopology,
            retiredExchanges: ["yuu-test-retired-v0"]);

        bus.Initialize();

        if (!background)
        {
            pool.ReceivedCalls().ShouldBeEmpty();
            factory.ReceivedCalls().ShouldBeEmpty();
            return;
        }

        var calls = channel.ReceivedCalls().Select(c => (Name: c.GetMethodInfo().Name, Args: c.GetArguments())).ToList();
        calls.Where(c => c.Name == "ExchangeDeclareAsync").Select(c => (string)c.Args[0]!).OrderBy(x => x)
            .ShouldBe(["yuu-test-business-events-v1", "yuu-test-peer-events-v1"]);
        calls.Where(c => c.Name == "QueueDeclareAsync").Select(c => (string)c.Args[0]!).OrderBy(x => x)
            .ShouldBe(["yuu-test-audit-v1", "yuu-test-business-events-v1"]);
        var quorum = calls.Single(c => c.Name == "QueueDeclareAsync" && (string)c.Args[0]! == "yuu-test-audit-v1");
        ((IDictionary<string, object?>)quorum.Args[4]!)["x-queue-type"].ShouldBe("quorum");
        var bindings = calls.Where(c => c.Name == "QueueBindAsync")
            .Select(c => ((string)c.Args[0]!, (string)c.Args[1]!, (string)c.Args[2]!)).OrderBy(x => x).ToList();
        bindings.ShouldBe(new[]
        {
            ("yuu-test-audit-v1", "yuu-test-business-events-v1", "K2.Test.Ping.v1"),
            ("yuu-test-business-events-v1", "yuu-test-business-events-v1", "K2.Test.Ping.v1"),
            ("yuu-test-business-events-v1", "yuu-test-peer-events-v1", "K2.Test.PeerPing.v1"),
        }.OrderBy(x => x).ToList());
        calls.Where(c => c.Name == "ExchangeDeleteAsync").Select(c => (string)c.Args[0]!).ShouldBe(["yuu-test-retired-v0"]);
        calls.ShouldNotContain(c => c.Name == "QueueDeleteAsync");
        calls.FindLastIndex(c => c.Name is "QueueBindAsync" or "ExchangeDeleteAsync")
            .ShouldBeLessThan(calls.FindIndex(c => c.Name == "ExchangeDeclarePassiveAsync"));
        factory.Received(1).Create(
            Arg.Is<ExchangeDeclareConfiguration>(c => c.ExchangeName == Exchange),
            Arg.Is<QueueDeclareConfiguration>(c => c.QueueName == ClientQueue), Arg.Any<string>());
    }

    /// <summary>
    /// 退役 exchange 已不存在（404）視為已刪；其他錯誤（例如 403 權限不足）不吞。
    /// </summary>
    [Theory]
    [InlineData((ushort)404, false)]
    [InlineData((ushort)403, true)]
    public async Task Retired_exchange_cleanup_tolerates_only_not_found(ushort replyCode, bool shouldThrow)
    {
        var channel = Substitute.For<IChannel>();
        var error = new OperationInterruptedException(
            new ShutdownEventArgs(ShutdownInitiator.Peer, replyCode, "broker"));
        channel.ExchangeDeleteAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(error));

        if (shouldThrow)
        {
            (await Should.ThrowAsync<OperationInterruptedException>(
                () => YuuRabbitMqTopologyProvisioner.DeleteExchangesAsync(channel, ["yuu-test-retired-v0"]))).ShouldBeSameAs(error);
        }
        else
        {
            await YuuRabbitMqTopologyProvisioner.DeleteExchangesAsync(channel, ["yuu-test-retired-v0"]);
        }
    }

    [Fact]
    public async Task Topology_bindings_to_non_queue_destinations_are_rejected()
    {
        var channel = Substitute.For<IChannel>();
        const string json = """
            { "exchanges": [], "queues": [],
              "bindings": [ { "source": "a", "destination": "b", "destination_type": "exchange", "routing_key": "k", "arguments": {} } ] }
            """;

        await Should.ThrowAsync<InvalidOperationException>(() => YuuRabbitMqTopologyProvisioner.ProvisionAsync(channel, json));
    }

    private static (IChannel Channel, IConnectionPool Pool, IConnection Connection) Transport()
    {
        var channel = Substitute.For<IChannel>();
        var connection = Substitute.For<IConnection>();
        var pool = Substitute.For<IConnectionPool>();
        pool.GetAsync(Arg.Any<string>()).Returns(connection);
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions>(), Arg.Any<CancellationToken>()).Returns(channel);
        return (channel, pool, connection);
    }

    /// <summary>
    /// 只替換 broker existence 與送出通知的外部邊界；Outbox 迴圈與組包仍走受測類別。
    /// </summary>
    [Volo.Abp.DependencyInjection.DisableConventionalRegistration]
    private sealed class Publisher(
        IChannel channel, string userName, IConnectionPool? pool = null, IRabbitMqMessageConsumerFactory? factory = null,
        bool background = false, string? provisionTopology = "false", string[]? prefixes = null, string[]? retiredExchanges = null)
        : YuuRabbitMqDistributedEventBus(
            Options.Create(new AbpRabbitMqEventBusOptions { ExchangeName = Exchange, ClientName = ClientQueue }),
            pool ?? Substitute.For<IConnectionPool>(), Substitute.For<IRabbitMqSerializer>(),
            Substitute.For<IServiceScopeFactory>(), Options.Create(new AbpDistributedEventBusOptions()),
            factory ?? Substitute.For<IRabbitMqMessageConsumerFactory>(), Substitute.For<ICurrentTenant>(),
            Substitute.For<IUnitOfWorkManager>(), Substitute.For<IGuidGenerator>(), Substitute.For<IClock>(),
            Substitute.For<IEventHandlerInvoker>(), Substitute.For<ILocalEventBus>(),
            Substitute.For<ICorrelationIdProvider>(),
            BuildConfiguration(userName, background, provisionTopology),
            Options.Create(BuildOptions(prefixes, retiredExchanges)))
    {
        public List<DistributedEventSent> Sent { get; } = [];

        public override Task TriggerDistributedEventSentAsync(DistributedEventSent distributedEvent)
        {
            Sent.Add(distributedEvent);
            return Task.CompletedTask;
        }

        protected override Task EnsureExchangeExistsAsync(IChannel _)
        {
            return Task.CompletedTask;
        }

        public Task CheckExchangeAsync(IChannel target)
        {
            return base.EnsureExchangeExistsAsync(target);
        }

        public Task SendSingleAsync(string name, byte[] body, Guid id)
        {
            return PublishAsync(name, body, eventId: id);
        }

        public Task SendAsync(string name, byte[] body, Guid id, Dictionary<string, object> headers)
        {
            return PublishAsync(channel, name, body, headers, id, "isolated-correlation");
        }

        private static IConfiguration BuildConfiguration(string userName, bool background, string? provisionTopology)
        {
            var values = new Dictionary<string, string?>
            {
                ["RabbitMq:Username"] = userName,
                ["BackgroundProcessing:Enabled"] = background.ToString(),
            };
            if (provisionTopology != null)
            {
                values["RabbitMq:ProvisionTopology"] = provisionTopology;
            }

            return TestConfiguration.Build(values);
        }

        private static YuuRabbitMqEventBusOptions BuildOptions(string[]? prefixes, string[]? retiredExchanges)
        {
            var options = new YuuRabbitMqEventBusOptions { TopologyDefinitionJson = TopologyJson };
            options.MandatoryRouteEventNamePrefixes.AddRange(prefixes ?? [MandatoryPrefix]);
            options.RetiredExchanges.AddRange(retiredExchanges ?? []);
            return options;
        }
    }
}