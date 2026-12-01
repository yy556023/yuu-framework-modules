using System;

namespace Yuu.Abp.EntityFrameworkCore.DistributedEvents;

/// <summary>
/// 失敗事件的唯讀摘要，不暴露可能含機密的 payload。
/// </summary>
public record FailedDistributedEvent(Guid Id, string EventName, DateTime CreationTime, DateTime? HandledTime, int RetryCount);