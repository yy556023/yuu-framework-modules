using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Common;
using Microsoft.Extensions.Options;
using Shouldly;
using Volo.Abp.BackgroundWorkers;
using Volo.Abp.BackgroundWorkers.Hangfire;
using Xunit;

namespace Yuu.Abp.BackgroundJobs.Hangfire.Tests;

/// <summary>
/// 規格 §2.1「重試政策」與 §2.4「標記要能穿透 HangfirePeriodicBackgroundWorkerAdapter」：
/// 移除 Hangfire 內建全域 AutomaticRetry（預設 10 次），改由單一 filter provider 依 job 型別決定次數——
/// 一般工作 3 次、標記 <see cref="CloudSyncJobAttribute"/> 的工作 0 次，兩個次數可設定。
/// 對照 Admin <c>CloudScheduledJobRetryPolicyTests</c>／<c>CloudScheduledJobRetryPolicyHostCompositionTests</c>。
/// </summary>
/// <remarks>
/// 以 Hangfire 自己的 <see cref="JobFilterProviders.Providers"/> 解析實際生效的 filter，不啟動 server、不連 storage。
/// 每個案例先快照兩個靜態集合並放回一個內建等級（Attempts=10）的全域 AutomaticRetry，證明它是被移除而非本來就沒有；結束後原樣還原。
/// </remarks>
[Collection(HangfireStaticStateCollection.Name)]
public sealed class YuuHangfireRetryPolicyTests : IDisposable
{
    private readonly List<(object Instance, int Order)> _globalFiltersSnapshot;
    private readonly List<IJobFilterProvider> _providersSnapshot;

    public YuuHangfireRetryPolicyTests()
    {
        _globalFiltersSnapshot = GlobalJobFilters.Filters.Select(filter => (filter.Instance, filter.Order)).ToList();
        _providersSnapshot = JobFilterProviders.Providers.ToList();
        if (!GlobalJobFilters.Filters.Any(filter => filter.Instance is AutomaticRetryAttribute))
        {
            GlobalJobFilters.Filters.Add(new AutomaticRetryAttribute { Attempts = 10 });
        }
    }

    public void Dispose()
    {
        GlobalJobFilters.Filters.Clear();
        foreach (var (instance, order) in _globalFiltersSnapshot)
        {
            GlobalJobFilters.Filters.Add(instance, order);
        }

        JobFilterProviders.Providers.Clear();
        foreach (var provider in _providersSnapshot)
        {
            JobFilterProviders.Providers.Add(provider);
        }
    }

    [Fact]
    public void Default_options_are_three_for_ordinary_jobs_and_zero_for_cloud_sync_jobs()
    {
        var options = new YuuHangfireRetryPolicyOptions();

        options.DefaultRetryAttempts.ShouldBe(3);
        options.CloudSyncRetryAttempts.ShouldBe(0);
    }

    [Fact]
    public void Configure_removes_builtin_global_automatic_retry()
    {
        YuuHangfireRetryPolicy.Configure(GlobalConfiguration.Configuration, new YuuHangfireRetryPolicyOptions());

        GlobalJobFilters.Filters.Where(filter => filter.Instance is AutomaticRetryAttribute).ShouldBeEmpty();
    }

    [Fact]
    public void Ordinary_job_resolves_exactly_one_retry_filter_with_three_attempts()
    {
        YuuHangfireRetryPolicy.Configure(GlobalConfiguration.Configuration, new YuuHangfireRetryPolicyOptions());

        ResolveSingleRetryAttempts(Job.FromExpression<OrdinaryJob>(job => job.Run())).ShouldBe(3);
    }

    [Fact]
    public void Cloud_sync_marked_job_resolves_exactly_one_retry_filter_with_zero_attempts()
    {
        YuuHangfireRetryPolicy.Configure(GlobalConfiguration.Configuration, new YuuHangfireRetryPolicyOptions());

        ResolveSingleRetryAttempts(Job.FromExpression<CloudSyncJob>(job => job.RunAsync())).ShouldBe(0);
    }

    [Fact]
    public void Cloud_sync_marker_on_worker_is_seen_through_the_periodic_worker_adapter()
    {
        YuuHangfireRetryPolicy.Configure(GlobalConfiguration.Configuration, new YuuHangfireRetryPolicyOptions());

        ResolveSingleRetryAttempts(AdapterJob<CloudSyncWorker>()).ShouldBe(0);
    }

    [Fact]
    public void Unmarked_worker_behind_the_periodic_worker_adapter_keeps_three_attempts()
    {
        YuuHangfireRetryPolicy.Configure(GlobalConfiguration.Configuration, new YuuHangfireRetryPolicyOptions());

        ResolveSingleRetryAttempts(AdapterJob<OrdinaryWorker>()).ShouldBe(3);
    }

    [Fact]
    public void Retry_attempts_are_configurable()
    {
        var options = new YuuHangfireRetryPolicyOptions { DefaultRetryAttempts = 2, CloudSyncRetryAttempts = 1 };
        YuuHangfireRetryPolicy.Configure(GlobalConfiguration.Configuration, options);

        ResolveSingleRetryAttempts(Job.FromExpression<OrdinaryJob>(job => job.Run())).ShouldBe(2);
        ResolveSingleRetryAttempts(Job.FromExpression<CloudSyncJob>(job => job.RunAsync())).ShouldBe(1);
        ResolveSingleRetryAttempts(AdapterJob<CloudSyncWorker>()).ShouldBe(1);
    }

    [Fact]
    public void Standalone_filter_provider_applies_the_same_policy()
    {
        var provider = YuuHangfireRetryPolicy.CreateFilterProvider(new YuuHangfireRetryPolicyOptions());

        ResolveWith(provider, Job.FromExpression<OrdinaryJob>(job => job.Run())).ShouldBe(3);
        ResolveWith(provider, Job.FromExpression<CloudSyncJob>(job => job.RunAsync())).ShouldBe(0);
        ResolveWith(provider, AdapterJob<CloudSyncWorker>()).ShouldBe(0);
        ResolveWith(provider, AdapterJob<OrdinaryWorker>()).ShouldBe(3);
    }

    /// <summary>
    /// 政策以全域範圍提供；job 方法上明確標的 AutomaticRetry 依 Hangfire 慣例仍然優先（與 Admin 相同）。
    /// </summary>
    [Fact]
    public void Explicit_method_level_retry_attribute_still_overrides_the_policy()
    {
        var provider = YuuHangfireRetryPolicy.CreateFilterProvider(new YuuHangfireRetryPolicyOptions());
        var providers = new JobFilterProviderCollection(provider, new JobFilterAttributeFilterProvider());

        providers.GetFilters(Job.FromExpression<ExplicitRetryJob>(job => job.Run()))
            .Select(filter => filter.Instance).OfType<AutomaticRetryAttribute>()
            .ShouldHaveSingleItem().Attempts.ShouldBe(7);
    }

    private static Job AdapterJob<TWorker>()
        where TWorker : IBackgroundWorker
    {
        var adapter = new HangfirePeriodicBackgroundWorkerAdapter<TWorker>(
            Options.Create(new AbpHangfirePeriodicBackgroundWorkerAdapterOptions()));
        return Job.FromExpression(() => adapter.DoWorkAsync(default));
    }

    private static int ResolveSingleRetryAttempts(Job job)
    {
        // 去重前所有 provider（含全域集合）只能給出一個 AutomaticRetry，否則生效次數取決於排序。
        JobFilterProviders.Providers
            .SelectMany(provider => provider.GetFilters(job))
            .Select(filter => filter.Instance)
            .OfType<AutomaticRetryAttribute>()
            .Count()
            .ShouldBe(1, $"{job.Type.Name}.{job.Method.Name} should resolve exactly one AutomaticRetry source");
        return JobFilterProviders.Providers.GetFilters(job)
            .Select(filter => filter.Instance)
            .OfType<AutomaticRetryAttribute>()
            .ShouldHaveSingleItem()
            .Attempts;
    }

    private static int ResolveWith(IJobFilterProvider policy, Job job)
    {
        var providers = new JobFilterProviderCollection(policy, new JobFilterAttributeFilterProvider());
        return providers.GetFilters(job)
            .Select(filter => filter.Instance)
            .OfType<AutomaticRetryAttribute>()
            .ShouldHaveSingleItem()
            .Attempts;
    }

    [Volo.Abp.DependencyInjection.DisableConventionalRegistration]
    public class OrdinaryJob
    {
        public void Run()
        {
        }
    }

    [CloudSyncJob]
    [Volo.Abp.DependencyInjection.DisableConventionalRegistration]
    public class CloudSyncJob
    {
        public Task RunAsync()
        {
            return Task.CompletedTask;
        }
    }

    [Volo.Abp.DependencyInjection.DisableConventionalRegistration]
    public class ExplicitRetryJob
    {
        [AutomaticRetry(Attempts = 7)]
        public void Run()
        {
        }
    }

    [CloudSyncJob]
    [Volo.Abp.DependencyInjection.DisableConventionalRegistration]
    public class CloudSyncWorker : IBackgroundWorker
    {
        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    [Volo.Abp.DependencyInjection.DisableConventionalRegistration]
    public class OrdinaryWorker : IBackgroundWorker
    {
        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}