using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Autofac;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.BackgroundWorkers;
using Volo.Abp.BackgroundWorkers.Hangfire;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Modularity;
using Xunit;

namespace Yuu.Abp.BackgroundJobs.Hangfire.Tests;

/// <summary>
/// 規格 §2.1 <c>Yuu.Abp.BackgroundJobs.Hangfire</c> 模組層行為，以真本機 PostgreSQL（一次性測試庫）啟動真 ABP 應用驗證：
/// ①缺 <c>ConnectionStrings:Hangfire</c> 拒絕啟動、不退回業務庫；②<c>BackgroundProcessing:Enabled</c> 角色開關；
/// ③模組實際裝上重試政策；④啟動時依服務提供清單移除退役 recurring job。
/// 對照 Admin <c>AdminHttpApiHostModule.ConfigureHangfire／ConfigureBackgroundProcessingRole／OnApplicationInitialization</c>。
/// </summary>
[Collection(HangfireStaticStateCollection.Name)]
public sealed class YuuHangfireModuleTests : IAsyncLifetime
{
    private readonly List<(object Instance, int Order)> _globalFiltersSnapshot;
    private readonly List<IJobFilterProvider> _providersSnapshot;
    private readonly JobStorage? _storageSnapshot;
    private readonly List<PostgresTestDatabase> _databases = [];
    private readonly List<IAbpApplicationWithInternalServiceProvider> _applications = [];

    public YuuHangfireModuleTests()
    {
        _globalFiltersSnapshot = GlobalJobFilters.Filters.Select(filter => (filter.Instance, filter.Order)).ToList();
        _providersSnapshot = JobFilterProviders.Providers.ToList();
        _storageSnapshot = TryGetCurrentStorage();
    }

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var application in _applications)
        {
            await application.ShutdownAsync();
            application.Dispose();
        }

        foreach (var database in _databases)
        {
            await database.DisposeAsync();
        }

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

        if (_storageSnapshot != null)
        {
            JobStorage.Current = _storageSnapshot;
        }
    }

    // ---------------- ① 獨立 Hangfire 資料庫 ----------------

    [Fact]
    public async Task Missing_hangfire_connection_string_refuses_startup()
    {
        var error = await Should.ThrowAsync<Exception>(() => StartAsync<HangfireBareTestModule>(new Dictionary<string, string?>
        {
            ["BackgroundProcessing:Enabled"] = "false",
        }));

        FullMessage(error).ShouldContain("ConnectionStrings:Hangfire");
    }

    /// <summary>
    /// 只有業務庫連線、沒有 Hangfire 連線時同樣拒絕啟動，且業務庫裡沒有被建出 Hangfire schema（不 fallback）。
    /// </summary>
    [Fact]
    public async Task Missing_hangfire_connection_string_does_not_fall_back_to_business_database()
    {
        var business = await CreateDatabaseAsync();

        var error = await Should.ThrowAsync<Exception>(() => StartAsync<HangfireBareTestModule>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = business.ConnectionString,
            ["BackgroundProcessing:Enabled"] = "true",
        }));

        FullMessage(error).ShouldContain("ConnectionStrings:Hangfire");
        (await business.SchemaExistsAsync("hangfire")).ShouldBeFalse();
    }

    [Fact]
    public async Task Hangfire_storage_is_created_in_the_hangfire_database_not_the_business_database()
    {
        var business = await CreateDatabaseAsync();
        var hangfire = await CreateDatabaseAsync();

        await StartAsync<HangfireBareTestModule>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = business.ConnectionString,
            ["ConnectionStrings:Hangfire"] = hangfire.ConnectionString,
            ["BackgroundProcessing:Enabled"] = "false",
        });

        (await hangfire.SchemaExistsAsync("hangfire")).ShouldBeTrue();
        (await business.SchemaExistsAsync("hangfire")).ShouldBeFalse();
    }

    // ---------------- ② 背景角色開關 ----------------

    /// <summary>
    /// 缺鍵視同 false（Admin fail-safe）；false 時不執行佇列工作、不註冊 worker；true 時兩者皆開。
    /// </summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public async Task Background_processing_role_switch_controls_job_execution_and_workers(string? enabled, bool expected)
    {
        var hangfire = await CreateDatabaseAsync();
        var values = new Dictionary<string, string?> { ["ConnectionStrings:Hangfire"] = hangfire.ConnectionString };
        if (enabled != null)
        {
            values["BackgroundProcessing:Enabled"] = enabled;
        }

        var application = await StartAsync<HangfireWorkerTestModule>(values);

        application.ServiceProvider.GetRequiredService<IOptions<AbpBackgroundJobOptions>>().Value.IsJobExecutionEnabled.ShouldBe(expected);
        application.ServiceProvider.GetRequiredService<IOptions<AbpBackgroundWorkerOptions>>().Value.IsEnabled.ShouldBe(expected);
        HangfireStorageProbe.RecurringJobIds(hangfire.ConnectionString).Contains(RoleProbeWorker.Id).ShouldBe(expected);
        (HangfireStorageProbe.Open(hangfire.ConnectionString).GetMonitoringApi().Servers().Count > 0).ShouldBe(expected);
    }

    /// <summary>
    /// API 角色只 enqueue、不執行：工作留在佇列，沒有任何 Hangfire server。
    /// </summary>
    [Fact]
    public async Task Api_role_enqueues_but_never_executes_jobs()
    {
        var hangfire = await CreateDatabaseAsync();
        var application = await StartAsync<HangfireWorkerTestModule>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Hangfire"] = hangfire.ConnectionString,
            ["BackgroundProcessing:Enabled"] = "false",
        });
        var marker = Guid.NewGuid();

        await application.ServiceProvider.GetRequiredService<IBackgroundJobManager>().EnqueueAsync(new ProbeJobArgs { Marker = marker });
        await Task.Delay(TimeSpan.FromSeconds(5));

        ProbeJob.Executed.ContainsKey(marker).ShouldBeFalse();
        HangfireStorageProbe.EnqueuedCount(hangfire.ConnectionString).ShouldBe(1);
        HangfireStorageProbe.Open(hangfire.ConnectionString).GetMonitoringApi().Servers().ShouldBeEmpty();
    }

    [Fact]
    public async Task Background_role_executes_enqueued_jobs()
    {
        var hangfire = await CreateDatabaseAsync();
        var application = await StartAsync<HangfireWorkerTestModule>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Hangfire"] = hangfire.ConnectionString,
            ["BackgroundProcessing:Enabled"] = "true",
        });
        var marker = Guid.NewGuid();
        var executed = ProbeJob.Executed.GetOrAdd(marker, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        await application.ServiceProvider.GetRequiredService<IBackgroundJobManager>().EnqueueAsync(new ProbeJobArgs { Marker = marker });

        (await Task.WhenAny(executed.Task, Task.Delay(TimeSpan.FromSeconds(60)))).ShouldBe(executed.Task, "background role should execute the job");
    }

    // ---------------- ③ 模組裝上重試政策 ----------------

    [Fact]
    public async Task Module_startup_installs_retry_policy_and_removes_builtin_retry()
    {
        if (!GlobalJobFilters.Filters.Any(filter => filter.Instance is AutomaticRetryAttribute))
        {
            GlobalJobFilters.Filters.Add(new AutomaticRetryAttribute { Attempts = 10 });
        }

        var hangfire = await CreateDatabaseAsync();
        await StartAsync<HangfireBareTestModule>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Hangfire"] = hangfire.ConnectionString,
            ["BackgroundProcessing:Enabled"] = "false",
        });

        GlobalJobFilters.Filters.Where(filter => filter.Instance is AutomaticRetryAttribute).ShouldBeEmpty();
        ResolveRetryAttempts(Job.FromExpression<SeedRecurringJob>(job => job.Run())).ShouldBe(3);
        ResolveRetryAttempts(Job.FromExpression<CloudSyncProbeJob>(job => job.Run())).ShouldBe(0);
    }

    [Fact]
    public async Task Module_uses_retry_options_configured_by_the_service()
    {
        var hangfire = await CreateDatabaseAsync();
        await StartAsync<HangfireBareTestModule>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Hangfire"] = hangfire.ConnectionString,
            ["BackgroundProcessing:Enabled"] = "false",
        }, services => services.Configure<YuuHangfireRetryPolicyOptions>(options =>
        {
            options.DefaultRetryAttempts = 2;
            options.CloudSyncRetryAttempts = 1;
        }));

        ResolveRetryAttempts(Job.FromExpression<SeedRecurringJob>(job => job.Run())).ShouldBe(2);
        ResolveRetryAttempts(Job.FromExpression<CloudSyncProbeJob>(job => job.Run())).ShouldBe(1);
    }

    // ---------------- ④ 退役 recurring job 清除 ----------------

    /// <summary>
    /// 所有角色啟動時都冪等移除服務列出的退役 id（Admin：rolling deployment 期間任何角色都可能先起來）；
    /// 清單外的 recurring job 不動，清單中本來就不存在的 id 不報錯。
    /// </summary>
    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public async Task Retired_recurring_jobs_are_removed_on_startup_in_every_role(string enabled)
    {
        var hangfire = await CreateDatabaseAsync();
        HangfireStorageProbe.SeedRecurringJob(hangfire.ConnectionString, "yuu-test-retired-job");
        HangfireStorageProbe.SeedRecurringJob(hangfire.ConnectionString, "yuu-test-kept-job");

        await StartAsync<HangfireBareTestModule>(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Hangfire"] = hangfire.ConnectionString,
            ["BackgroundProcessing:Enabled"] = enabled,
        }, services => services.Configure<YuuHangfireOptions>(options =>
        {
            options.RetiredRecurringJobIds.Add("yuu-test-retired-job");
            options.RetiredRecurringJobIds.Add("yuu-test-never-existed");
        }));

        var ids = HangfireStorageProbe.RecurringJobIds(hangfire.ConnectionString);
        ids.ShouldNotContain("yuu-test-retired-job");
        ids.ShouldContain("yuu-test-kept-job");
    }

    // ---------------- helpers ----------------

    private async Task<PostgresTestDatabase> CreateDatabaseAsync()
    {
        var database = await PostgresTestDatabase.CreateAsync();
        _databases.Add(database);
        return database;
    }

    private async Task<IAbpApplicationWithInternalServiceProvider> StartAsync<TModule>(
        Dictionary<string, string?> values, Action<IServiceCollection>? configure = null)
        where TModule : IAbpModule
    {
        var application = await AbpApplicationFactory.CreateAsync<TModule>(options =>
        {
            options.UseAutofac();
            options.Services.ReplaceConfiguration(TestConfiguration.Build(values));
            configure?.Invoke(options.Services);
        });
        _applications.Add(application);
        await application.InitializeAsync();
        return application;
    }

    private static int ResolveRetryAttempts(Job job)
    {
        return JobFilterProviders.Providers.GetFilters(job)
            .Select(filter => filter.Instance)
            .OfType<AutomaticRetryAttribute>()
            .ShouldHaveSingleItem()
            .Attempts;
    }

    private static string FullMessage(Exception error)
    {
        var messages = new List<string>();
        for (var current = error; current != null; current = current.InnerException)
        {
            messages.Add(current.Message);
        }

        return string.Join(" | ", messages);
    }

    private static JobStorage? TryGetCurrentStorage()
    {
        try
        {
            return JobStorage.Current;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>
/// 只依賴受測模組。
/// </summary>
[DependsOn(typeof(YuuAbpBackgroundJobsHangfireModule), typeof(AbpAutofacModule))]
public class HangfireBareTestModule : AbpModule
{
}

/// <summary>
/// 受測模組＋一個 recurring worker（經 ABP 標準 <c>AddBackgroundWorkerAsync</c> 註冊）＋一個 ABP 背景工作。
/// ABP 的 <c>BackgroundJobExecuter</c> 需要 <c>ICurrentTenant</c>，實際服務一定有；裸測試應用自行補上多租戶模組。
/// </summary>
[DependsOn(typeof(YuuAbpBackgroundJobsHangfireModule), typeof(AbpAutofacModule), typeof(Volo.Abp.MultiTenancy.AbpMultiTenancyModule))]
public class HangfireWorkerTestModule : AbpModule
{
    public override async Task OnApplicationInitializationAsync(ApplicationInitializationContext context)
    {
        await context.AddBackgroundWorkerAsync<RoleProbeWorker>();
    }
}

public class RoleProbeWorker : HangfireBackgroundWorkerBase
{
    public const string Id = "yuu-test-role-probe-worker";

    public RoleProbeWorker()
    {
        RecurringJobId = Id;
        CronExpression = Cron.Hourly();
    }

    public override Task DoWorkAsync(CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }
}

public class ProbeJobArgs
{
    public Guid Marker { get; set; }
}

public class ProbeJob : AsyncBackgroundJob<ProbeJobArgs>, ITransientDependency
{
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, TaskCompletionSource> Executed = new();

    public override Task ExecuteAsync(ProbeJobArgs args)
    {
        Executed.GetOrAdd(args.Marker, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        return Task.CompletedTask;
    }
}

[CloudSyncJob]
[DisableConventionalRegistration]
public class CloudSyncProbeJob
{
    public void Run()
    {
    }
}