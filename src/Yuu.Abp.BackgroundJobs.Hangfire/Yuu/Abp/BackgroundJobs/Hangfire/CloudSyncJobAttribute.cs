using System;

namespace Yuu.Abp.BackgroundJobs.Hangfire;

/// <summary>
/// 標記雲端同步工作，避免自動重試放大雲端限流；亦適用於 periodic worker。
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = true)]
public sealed class CloudSyncJobAttribute : Attribute
{
}