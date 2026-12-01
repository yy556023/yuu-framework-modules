using System;
using System.Collections.Generic;
using System.Linq;
using Hangfire;
using Hangfire.Common;
using Volo.Abp.BackgroundWorkers.Hangfire;

namespace Yuu.Abp.BackgroundJobs.Hangfire;

/// <summary>
/// 以單一全域政策取代內建重試，保留工作明確指定屬性的優先權。
/// </summary>
public static class YuuHangfireRetryPolicy
{
    /// <summary>
    /// 移除內建及先前註冊的政策，避免同程序重建 Host 時疊加。
    /// </summary>
    public static void Configure(IGlobalConfiguration configuration, YuuHangfireRetryPolicyOptions options)
    {
        foreach (var filter in GlobalJobFilters.Filters
            .Where(filter => filter.Instance is AutomaticRetryAttribute)
            .ToList())
        {
            GlobalJobFilters.Filters.Remove(filter.Instance);
        }

        foreach (var provider in JobFilterProviders.Providers
            .OfType<RetryFilterProvider>()
            .ToList())
        {
            JobFilterProviders.Providers.Remove(provider);
        }

        configuration.UseFilterProvider(CreateFilterProvider(options));
    }

    /// <summary>
    /// 建立相同判定邏輯的獨立 provider，支援舊佇列中的 worker adapter。
    /// </summary>
    public static IJobFilterProvider CreateFilterProvider(YuuHangfireRetryPolicyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegative(options.DefaultRetryAttempts);
        ArgumentOutOfRangeException.ThrowIfNegative(options.CloudSyncRetryAttempts);
        return new RetryFilterProvider(options.DefaultRetryAttempts, options.CloudSyncRetryAttempts);
    }

    private sealed class RetryFilterProvider(int defaultAttempts, int cloudSyncAttempts) : IJobFilterProvider
    {
        public IEnumerable<JobFilter> GetFilters(Job job)
        {
            var type = job.Type;
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(HangfirePeriodicBackgroundWorkerAdapter<>))
            {
                type = type.GetGenericArguments()[0];
            }

            yield return new JobFilter(new AutomaticRetryAttribute
            {
                Attempts = type.IsDefined(typeof(CloudSyncJobAttribute), inherit: true) ? cloudSyncAttempts : defaultAttempts,
            }, JobFilterScope.Global, null);
        }
    }
}