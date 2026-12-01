using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Volo.Abp.DependencyInjection;
using Volo.Abp.DistributedLocking;
using Volo.Abp.EventBus;
using Volo.Abp.EventBus.Distributed;
using Volo.Abp.Threading;
using Volo.Abp.Timing;
using Volo.Abp.Uow;

namespace Yuu.Abp.EventBus.RabbitMQ;

/// <summary>
/// 保留框架 Inbox 鎖、確認與重試；服務登記的自管短交易流程在 UoW 外執行。
/// 退避與 Inbox 查詢必須使用同一 ABP Clock，否則台北主機可能多等八小時。
/// 專案自訂的版本修補，非 ABP 官方類別；升級時須重新核對是否仍需覆寫。
/// 來源：ABP 10.6.0 InboxProcessor.GetNextRetryTime：
/// https://github.com/abpframework/abp/blob/58d7243319c2b399944357edf51583135df10f1f/framework/src/Volo.Abp.EventBus/Volo/Abp/EventBus/Distributed/InboxProcessor.cs
/// </summary>
[Dependency(ReplaceServices = true)]
[ExposeServices(typeof(IInboxProcessor))]
public class YuuInboxProcessor : InboxProcessor
{
    private readonly YuuRabbitMqEventBusOptions _yuuRabbitMqEventBusOptions;

    /// <summary>
    /// 完整沿用 ABP Inbox 處理交易、鎖及重試相依。
    /// </summary>
    public YuuInboxProcessor(
        IServiceProvider serviceProvider,
        AbpAsyncTimer abpAsyncTimer,
        IDistributedEventBus distributedEventBus,
        IAbpDistributedLock abpDistributedLock,
        IUnitOfWorkManager unitOfWorkManager,
        IClock clock,
        IOptions<AbpEventBusBoxesOptions> abpEventBusBoxesOptions,
        IOptions<YuuRabbitMqEventBusOptions> yuuRabbitMqEventBusOptions)
        : base(serviceProvider, abpAsyncTimer, distributedEventBus, abpDistributedLock,
            unitOfWorkManager, clock, abpEventBusBoxesOptions)
    {
        _yuuRabbitMqEventBusOptions = yuuRabbitMqEventBusOptions.Value;
    }

    /// <summary>
    /// ABP 10.6 將事件交易寫在 RunAsync 內，沒有單筆處理擴充點，因此在此保留其處理順序。
    /// 只有服務登記且具業務防重的事件拆開 handler／Inbox 確認交易，其他事件維持原子處理。
    /// </summary>
    protected override async Task RunAsync()
    {
        if (StoppingToken.IsCancellationRequested)
        {
            return;
        }

        await using var handle = await DistributedLock.TryAcquireAsync(DistributedLockName, cancellationToken: StoppingToken);
        if (handle == null)
        {
            Logger.LogDebug("Could not obtain the distributed lock: {DistributedLockName}", DistributedLockName);
            try
            {
                await Task.Delay(EventBusBoxesOptions.DistributedLockWaitDuration, StoppingToken);
            }
            catch (TaskCanceledException)
            {
            }

            return;
        }

        await DeleteOldEventsAsync();
        while (!StoppingToken.IsCancellationRequested)
        {
            var waitingEvents = await GetWaitingEventsAsync();
            if (waitingEvents.Count == 0)
            {
                return;
            }

            foreach (var waitingEvent in waitingEvents)
            {
                try
                {
                    await ProcessEventAsync(waitingEvent);
                    Logger.LogInformation("Processed the incoming event with id = {EventId}", waitingEvent.Id);
                }
                catch (Exception exception)
                {
                    Logger.LogError(exception, "Event with id = {EventId} processing failed.", waitingEvent.Id);
                    if (EventBusBoxesOptions.InboxProcessorFailurePolicy == InboxProcessorFailurePolicy.Retry)
                    {
                        throw;
                    }

                    await RecordFailureAsync(waitingEvent);
                }
            }
        }
    }

    private async Task ProcessEventAsync(IncomingEventInfo incomingEvent)
    {
        var managesOwnTransactions = _yuuRabbitMqEventBusOptions.SelfManagedTransactionEventTypes
            .Any(type => incomingEvent.EventName == EventNameAttribute.GetNameOrDefault(type));
        if (managesOwnTransactions)
        {
            // 自管交易事件不持有外層交易；業務 handler 必須自行保證重送冪等。
            if (UnitOfWorkManager.Current != null)
            {
                throw new InvalidOperationException("Workflow inbox dispatch requires no ambient unit of work.");
            }

            await DistributedEventBus.AsSupportsEventBoxes().ProcessFromInboxAsync(incomingEvent, InboxConfig);
        }

        using var uow = UnitOfWorkManager.Begin(isTransactional: true, requiresNew: true);
        if (!managesOwnTransactions)
        {
            await DistributedEventBus.AsSupportsEventBoxes().ProcessFromInboxAsync(incomingEvent, InboxConfig);
        }

        // 必須等 handler 完成才確認。若此交易失敗或程序中斷，重送仍經原鎖、世代與持久化步驟防重。
        await Inbox.MarkAsProcessedAsync(incomingEvent.Id);
        await uow.CompleteAsync(StoppingToken);
    }

    private async Task RecordFailureAsync(IncomingEventInfo incomingEvent)
    {
        using var uow = UnitOfWorkManager.Begin(isTransactional: true, requiresNew: true);
        if (EventBusBoxesOptions.InboxProcessorFailurePolicy == InboxProcessorFailurePolicy.RetryLater)
        {
            // 與 ABP 相同：首次失敗安排重試，之後才累計重試次數；用盡交服務的 Inbox 留存人工處理。
            if (incomingEvent.NextRetryTime != null)
            {
                incomingEvent.RetryCount++;
            }

            if (incomingEvent.RetryCount >= EventBusBoxesOptions.InboxProcessorMaxRetryCount)
            {
                await Inbox.RetryLaterAsync(incomingEvent.Id, incomingEvent.RetryCount, null);
                await Inbox.MarkAsDiscardAsync(incomingEvent.Id);
            }
            else
            {
                var nextRetryTime = GetNextRetryTime(incomingEvent.RetryCount, EventBusBoxesOptions.InboxProcessorRetryBackoffFactor);
                await Inbox.RetryLaterAsync(incomingEvent.Id, incomingEvent.RetryCount, nextRetryTime);
            }
        }
        else if (EventBusBoxesOptions.InboxProcessorFailurePolicy == InboxProcessorFailurePolicy.Discard)
        {
            await Inbox.MarkAsDiscardAsync(incomingEvent.Id);
        }

        await uow.CompleteAsync(StoppingToken);
    }

    /// <summary>
    /// 重試時間與框架 Inbox 選取時間同源，不讀作業系統本地時間。
    /// </summary>
    protected override DateTime? GetNextRetryTime(int retryCount, double factor)
    {
        return Clock.Now.AddSeconds(factor * Math.Pow(2, retryCount));
    }
}