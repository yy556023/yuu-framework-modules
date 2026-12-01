using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.EntityFrameworkCore;
using Volo.Abp.EntityFrameworkCore.DistributedEvents;
using Volo.Abp.EventBus;
using Volo.Abp.EventBus.Distributed;
using Volo.Abp.Modularity;
using Volo.Abp.Threading;
using Volo.Abp.Timing;
using Volo.Abp.Uow;
using Xunit;

namespace Yuu.Abp.EventBus.RabbitMQ.Tests;

/// <summary>
/// 規格 §2.1「處理器時間用 IClock」「Inbox 失敗政策 RetryLater、最多 3 次」與 §2.4「自管交易事件清單改選項」：
/// 以 DI 取得的正式 <see cref="IInboxProcessor"/>（受測 <see cref="YuuInboxProcessor"/>）跑真 ABP Inbox（SQLite），
/// event bus 用替身只觀察分派當下有沒有外層 UoW。對照 Admin <c>CustomerTrafficInboxBoundaryTests</c>。
/// </summary>
public sealed class YuuInboxProcessorTests : IAsyncLifetime
{
    private IAbpApplicationWithInternalServiceProvider _app = null!;
    private Func<Task> _dispatch = () => Task.CompletedTask;
    private MutableClock _clock = null!;

    public async Task InitializeAsync()
    {
        _app = await AbpApplicationFactory.CreateAsync<InboxProcessorTestModule>(options =>
        {
            options.UseAutofac();
            options.Services.ReplaceConfiguration(TestConfiguration.Build(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "Data Source=:memory:",
                ["BackgroundProcessing:Enabled"] = "false",
                ["RabbitMq:Host"] = "127.0.0.1",
                ["RabbitMq:Port"] = "1",
                ["RabbitMq:Username"] = "yuu-test-offline",
                ["RabbitMq:Password"] = "yuu-test-offline",
            }));
            options.Services.AddSingleton(new DispatchHook(() => _dispatch()));
        });
        await _app.InitializeAsync();
        _clock = (MutableClock)_app.ServiceProvider.GetRequiredService<IClock>();
    }

    public async Task DisposeAsync()
    {
        await _app.ShutdownAsync();
        _app.Dispose();
    }

    [Fact]
    public void Resolved_inbox_processor_is_the_yuu_processor()
    {
        _app.ServiceProvider.GetRequiredService<IInboxProcessor>().ShouldBeAssignableTo<YuuInboxProcessor>();
    }

    /// <summary>
    /// 服務登記為「自管交易」的事件在沒有外層 UoW 下分派；其他事件維持原子處理（有外層 UoW）。兩者處理完都標 Processed。
    /// </summary>
    [Theory]
    [InlineData(SelfManagedTestEto.EventName, false)]
    [InlineData("K2.Test.OrdinaryAtomic.v1", true)]
    public async Task Only_registered_self_managed_events_dispatch_without_ambient_unit_of_work(string eventName, bool expectsAmbient)
    {
        var calls = 0;
        _dispatch = () =>
        {
            (UnitOfWorkManager.Current != null).ShouldBe(expectsAmbient);
            calls++;
            return Task.CompletedTask;
        };

        await WithProcessorAsync(eventName, async (processor, incoming) =>
        {
            await RunOnceAsync(processor);

            (await ReadAsync(incoming.Id)).Status.ShouldBe(IncomingEventStatus.Processed);
            calls.ShouldBe(1);
            UnitOfWorkManager.Current.ShouldBeNull();
        });
    }

    /// <summary>
    /// 失敗後的下次重試時間以 <see cref="IClock"/> 計算（時鐘停在 2030 年，與系統時間明顯不同）：
    /// 第一次失敗 RetryCount 維持 0、下次時間＝Clock.Now＋factor×2^0 秒。
    /// </summary>
    [Fact]
    public async Task Retry_time_is_computed_from_the_abp_clock()
    {
        _dispatch = () => throw new InvalidOperationException("injected handler failure");

        await WithProcessorAsync("K2.Test.OrdinaryAtomic.v1", async (processor, incoming) =>
        {
            await RunOnceAsync(processor);

            var row = await ReadAsync(incoming.Id);
            row.Status.ShouldBe(IncomingEventStatus.Pending);
            row.RetryCount.ShouldBe(0);
            row.NextRetryTime.ShouldBe(_clock.Now.AddSeconds(InboxProcessorTestModule.BackoffFactor));
        });
    }

    /// <summary>
    /// 首次執行加最多三次重試共 4 次，用盡後轉 Discarded 並保留原 payload；自管交易事件同樣適用。
    /// 只推進測試時鐘越過重試時間，不改 RetryCount。
    /// </summary>
    [Theory]
    [InlineData(SelfManagedTestEto.EventName)]
    [InlineData("K2.Test.OrdinaryAtomic.v1")]
    public async Task Failed_event_is_retried_three_times_then_discarded_with_payload_preserved(string eventName)
    {
        var calls = 0;
        _dispatch = () =>
        {
            calls++;
            throw new InvalidOperationException("injected handler failure");
        };

        await WithProcessorAsync(eventName, async (processor, incoming) =>
        {
            for (var attempt = 0; attempt <= 3; attempt++)
            {
                await RunOnceAsync(processor);
                var row = await ReadAsync(incoming.Id);
                row.RetryCount.ShouldBe(attempt);
                row.Status.ShouldBe(attempt == 3 ? IncomingEventStatus.Discarded : IncomingEventStatus.Pending);
                if (attempt < 3)
                {
                    row.NextRetryTime.ShouldNotBeNull();
                    _clock.Now = row.NextRetryTime!.Value.AddSeconds(1);
                }
            }

            calls.ShouldBe(4);
            (await ReadAsync(incoming.Id)).EventData.ShouldBe(incoming.EventData);
        });
    }

    private IUnitOfWorkManager UnitOfWorkManager => _app.ServiceProvider.GetRequiredService<IUnitOfWorkManager>();

    private async Task WithProcessorAsync(string eventName, Func<IInboxProcessor, IncomingEventInfo, Task> assert)
    {
        var processor = _app.ServiceProvider.GetRequiredService<IInboxProcessor>();
        var config = _app.ServiceProvider.GetRequiredService<IOptions<AbpDistributedEventBusOptions>>()
            .Value.Inboxes[SqliteEventBoxesTestModule.BoxName];
        await processor.StartAsync(config);
        // ABP InboxProcessor 的 AbpAsyncTimer 會在 Start 時立即跑一次；Stop 會等它跑完，之後才放事件，由測試手動驅動每一輪。
        ((AbpAsyncTimer)typeof(InboxProcessor).GetProperty("Timer", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(processor)!).Stop();
        try
        {
            var incoming = new IncomingEventInfo(Guid.NewGuid(), Guid.NewGuid().ToString("N"), eventName, [123, 125], _clock.Now);
            using (var uow = UnitOfWorkManager.Begin(requiresNew: true, isTransactional: true))
            {
                var db = await _app.ServiceProvider.GetRequiredService<IDbContextProvider<EventBoxesTestDbContext>>().GetDbContextAsync();
                db.IncomingEvents.Add(new IncomingEventRecord(incoming));
                await uow.CompleteAsync();
            }

            await assert(processor, incoming);
        }
        finally
        {
            await processor.StopAsync();
        }
    }

    private async Task<IncomingEventRecord> ReadAsync(Guid id)
    {
        using var uow = UnitOfWorkManager.Begin(requiresNew: true);
        var db = await _app.ServiceProvider.GetRequiredService<IDbContextProvider<EventBoxesTestDbContext>>().GetDbContextAsync();
        var row = await db.IncomingEvents.AsNoTracking().SingleAsync(x => x.Id == id);
        await uow.CompleteAsync();
        return row;
    }

    private static Task RunOnceAsync(IInboxProcessor processor)
    {
        return (Task)typeof(InboxProcessor).GetMethod("RunAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(processor, null)!;
    }
}

public sealed record DispatchHook(Func<Task> Dispatch);

[EventName(EventName)]
public class SelfManagedTestEto
{
    public const string EventName = "K2.Test.SelfManaged.v1";
}

/// <summary>
/// Inbox 處理器測試：固定時鐘、event bus 替身（只轉呼叫 <see cref="DispatchHook"/>）、登記一個自管交易事件、backoff 係數固定。
/// </summary>
[DependsOn(typeof(SqliteEventBoxesTestModule))]
public class InboxProcessorTestModule : AbpModule
{
    public const double BackoffFactor = 60;

    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        context.Services.RemoveAll<IClock>();
        context.Services.AddSingleton<IClock>(new MutableClock());

        var hook = context.Services.GetSingletonInstance<DispatchHook>();
        var bus = Substitute.For<IDistributedEventBus, ISupportsEventBoxes>();
        ((ISupportsEventBoxes)bus).ProcessFromInboxAsync(Arg.Any<IncomingEventInfo>(), Arg.Any<InboxConfig>())
            .Returns(_ => hook.Dispatch());
        context.Services.RemoveAll<IDistributedEventBus>();
        context.Services.AddSingleton(bus);

        Configure<AbpEventBusBoxesOptions>(options => options.InboxProcessorRetryBackoffFactor = BackoffFactor);
        Configure<YuuRabbitMqEventBusOptions>(options => options.SelfManagedTransactionEventTypes.Add(typeof(SelfManagedTestEto)));
    }
}