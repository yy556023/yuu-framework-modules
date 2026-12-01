using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Autofac;
using Volo.Abp.Data;
using Volo.Abp.EntityFrameworkCore;
using Volo.Abp.EntityFrameworkCore.DistributedEvents;
using Volo.Abp.EntityFrameworkCore.Sqlite;
using Volo.Abp.EventBus.Distributed;
using Volo.Abp.Modularity;
using Volo.Abp.Timing;
using Volo.Abp.Uow;
using Xunit;
using Yuu.Abp.EntityFrameworkCore.DistributedEvents;

namespace Yuu.Abp.EntityFrameworkCore.Tests.DistributedEvents;

/// <summary>
/// 規格 §2.1「Inbox 只清成功列、保留 Discarded」「失敗事件重送：Discarded → Pending 的領域服務」與 §2.4
/// 「Inbox 清理類別放進既有 Yuu.Abp.EntityFrameworkCore（泛型 DbContext）」。真 SQLite、真 ABP Inbox 資料表。
/// 對照 Admin <c>AdminEventInboxTests</c>（<c>AdminEventInbox</c>、<c>EfCoreFailedDistributedEventStore</c>）；
/// Admin 專屬的帳務追查欄位與 VM 通知連動不在套件範圍。
/// </summary>
public sealed class YuuEventInboxTests : IAsyncLifetime
{
    private IAbpApplicationWithInternalServiceProvider _app = null!;
    private MutableClock _clock = null!;

    public async Task InitializeAsync()
    {
        CapturingLoggerProvider.Entries.Clear();
        _app = await AbpApplicationFactory.CreateAsync<EventInboxTestModule>(options =>
        {
            options.UseAutofac();
            options.Services.ReplaceConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "Data Source=:memory:",
            }).Build());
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
    public void Inbox_config_uses_the_yuu_inbox_for_the_service_db_context()
    {
        var config = _app.ServiceProvider.GetRequiredService<IOptions<AbpDistributedEventBusOptions>>().Value.Inboxes[EventInboxTestModule.BoxName];

        _app.ServiceProvider.GetRequiredService(config.ImplementationType).ShouldBeAssignableTo<YuuDbContextEventInbox<InboxTestDbContext>>();
    }

    /// <summary>
    /// 清理只刪「已處理且處理時間超過保留期」的列；Discarded（待人工）與 Pending 永久保留。
    /// 保留期以處理時間（HandledTime）計算，晚到的老事件剛處理完不會立刻失去去重保護。
    /// </summary>
    [Fact]
    public async Task Cleanup_removes_only_old_processed_events_and_keeps_discarded_and_pending()
    {
        var now = _clock.Now;
        var oldProcessed = await AddAsync(created: now.AddDays(-30), status: IncomingEventStatus.Processed, handled: now.AddDays(-29));
        var recentlyHandledOldEvent = await AddAsync(created: now.AddDays(-30), status: IncomingEventStatus.Processed, handled: now.AddMinutes(-5));
        var oldDiscarded = await AddAsync(created: now.AddDays(-30), status: IncomingEventStatus.Discarded, handled: now.AddDays(-29));
        var oldPending = await AddAsync(created: now.AddDays(-30), status: IncomingEventStatus.Pending, handled: null);

        await WithUnitOfWorkAsync(() => Inbox().DeleteOldEventsAsync());

        (await ExistsAsync(oldProcessed)).ShouldBeFalse();
        (await ExistsAsync(recentlyHandledOldEvent)).ShouldBeTrue();
        (await ExistsAsync(oldDiscarded)).ShouldBeTrue();
        (await ExistsAsync(oldPending)).ShouldBeTrue();
    }

    /// <summary>
    /// 保留期截止點以 ABP <see cref="IClock"/> 計算：時鐘停在 2030 年時，處理時間在系統「現在」之後、但早於 Clock.Now−保留期的列也要被清掉。
    /// </summary>
    [Fact]
    public async Task Cleanup_cutoff_uses_the_abp_clock()
    {
        var retention = _app.ServiceProvider.GetRequiredService<IOptions<AbpEventBusBoxesOptions>>().Value.WaitTimeToDeleteProcessedInboxEvents;
        var handled = _clock.Now - retention - TimeSpan.FromHours(1);
        handled.ShouldBeGreaterThan(DateTime.UtcNow, "test clock must be far enough ahead of system time");
        var id = await AddAsync(created: handled, status: IncomingEventStatus.Processed, handled: handled);

        await WithUnitOfWorkAsync(() => Inbox().DeleteOldEventsAsync());

        (await ExistsAsync(id)).ShouldBeFalse();
    }

    /// <summary>
    /// 重試用盡由 ABP 標記 Discarded 時，留下 Error 等級、含事件 Id 的告警 log，不輸出 payload。
    /// </summary>
    [Fact]
    public async Task Marking_as_discarded_logs_an_error_with_event_id_but_not_payload()
    {
        var id = await AddAsync(created: _clock.Now, status: IncomingEventStatus.Pending, handled: null, payload: "{\"Secret\":\"never-log-this\"}");

        await WithUnitOfWorkAsync(() => Inbox().MarkAsDiscardAsync(id));

        (await ReadAsync(id)).Status.ShouldBe(IncomingEventStatus.Discarded);
        var errors = CapturingLoggerProvider.Entries.Where(entry => entry.Level == LogLevel.Error).ToList();
        errors.ShouldContain(entry => entry.Message.Contains(id.ToString()));
        errors.ShouldNotContain(entry => entry.Message.Contains("never-log-this"));
    }

    [Fact]
    public async Task Failed_event_manager_lists_and_counts_only_discarded_events_in_stable_order()
    {
        var now = _clock.Now;
        var later = await AddAsync(created: now.AddDays(-3), status: IncomingEventStatus.Discarded, handled: now.AddDays(-1), retryCount: 3);
        var earlier = await AddAsync(created: now.AddDays(-3), status: IncomingEventStatus.Discarded, handled: now.AddDays(-2), retryCount: 3);
        await AddAsync(created: now.AddDays(-3), status: IncomingEventStatus.Pending, handled: null);
        await AddAsync(created: now.AddDays(-3), status: IncomingEventStatus.Processed, handled: now.AddDays(-1));

        var manager = _app.ServiceProvider.GetRequiredService<IFailedDistributedEventManager>();
        var (count, all, page) = await WithUnitOfWorkAsync(async () =>
            (await manager.GetCountAsync(), await manager.GetListAsync(0, 10), await manager.GetListAsync(1, 1)));

        count.ShouldBe(2);
        all.Select(x => x.Id).ShouldBe([earlier, later]);
        all[0].EventName.ShouldBe("K2.Test.Event.v1");
        all[0].RetryCount.ShouldBe(3);
        all[0].HandledTime.ShouldBe(now.AddDays(-2));
        page.Select(x => x.Id).ShouldBe([later]);
    }

    /// <summary>
    /// 重送只把 Discarded 原子改回 Pending（重設次數、下次時間、處理時間），保留原 MessageId 與 payload；
    /// 重複點擊、Pending／Processed 或不存在的 id 一律回 false，不能重跑已成功事件。
    /// </summary>
    [Fact]
    public async Task Retry_moves_only_discarded_back_to_pending_and_keeps_original_message_identity_and_payload()
    {
        var now = _clock.Now;
        var discarded = await AddAsync(created: now.AddDays(-2), status: IncomingEventStatus.Discarded, handled: now.AddDays(-1),
            retryCount: 3, messageId: "stable-message", payload: "{}");
        var pending = await AddAsync(created: now, status: IncomingEventStatus.Pending, handled: null);
        var processed = await AddAsync(created: now, status: IncomingEventStatus.Processed, handled: now);
        var manager = _app.ServiceProvider.GetRequiredService<IFailedDistributedEventManager>();

        (await WithUnitOfWorkAsync(() => manager.RetryAsync(discarded))).ShouldBeTrue();
        (await WithUnitOfWorkAsync(() => manager.RetryAsync(discarded))).ShouldBeFalse();
        (await WithUnitOfWorkAsync(() => manager.RetryAsync(pending))).ShouldBeFalse();
        (await WithUnitOfWorkAsync(() => manager.RetryAsync(processed))).ShouldBeFalse();
        (await WithUnitOfWorkAsync(() => manager.RetryAsync(Guid.NewGuid()))).ShouldBeFalse();

        var row = await ReadAsync(discarded);
        row.Status.ShouldBe(IncomingEventStatus.Pending);
        row.MessageId.ShouldBe("stable-message");
        row.EventData.ShouldBe("{}"u8.ToArray());
        row.RetryCount.ShouldBe(0);
        row.NextRetryTime.ShouldBeNull();
        row.HandledTime.ShouldBeNull();
        (await ReadAsync(processed)).Status.ShouldBe(IncomingEventStatus.Processed);
    }

    private YuuDbContextEventInbox<InboxTestDbContext> Inbox()
    {
        return _app.ServiceProvider.GetRequiredService<YuuDbContextEventInbox<InboxTestDbContext>>();
    }

    private async Task<Guid> AddAsync(DateTime created, IncomingEventStatus status, DateTime? handled,
        int retryCount = 0, string? messageId = null, string payload = "{}")
    {
        var id = Guid.NewGuid();
        await WithUnitOfWorkAsync(async () =>
        {
            var db = await DbAsync();
            var row = new IncomingEventRecord(new IncomingEventInfo(id, messageId ?? id.ToString("N"), "K2.Test.Event.v1",
                System.Text.Encoding.UTF8.GetBytes(payload), created));
            row.RetryCount = retryCount;
            if (status == IncomingEventStatus.Processed)
            {
                row.MarkAsProcessed(handled!.Value);
            }
            else if (status == IncomingEventStatus.Discarded)
            {
                row.MarkAsDiscarded(handled!.Value);
            }

            db.IncomingEvents.Add(row);
        });
        return id;
    }

    private Task<bool> ExistsAsync(Guid id)
    {
        return WithUnitOfWorkAsync(async () => await (await DbAsync()).IncomingEvents.AnyAsync(x => x.Id == id));
    }

    private Task<IncomingEventRecord> ReadAsync(Guid id)
    {
        return WithUnitOfWorkAsync(async () => await (await DbAsync()).IncomingEvents.AsNoTracking().SingleAsync(x => x.Id == id));
    }

    private Task<InboxTestDbContext> DbAsync()
    {
        return _app.ServiceProvider.GetRequiredService<IDbContextProvider<InboxTestDbContext>>().GetDbContextAsync();
    }

    private async Task WithUnitOfWorkAsync(Func<Task> action)
    {
        await WithUnitOfWorkAsync(async () =>
        {
            await action();
            return true;
        });
    }

    private async Task<T> WithUnitOfWorkAsync<T>(Func<Task<T>> action)
    {
        using var scope = _app.ServiceProvider.CreateScope();
        using var uow = _app.ServiceProvider.GetRequiredService<IUnitOfWorkManager>().Begin(requiresNew: true, isTransactional: true);
        var result = await action();
        await uow.CompleteAsync();
        return result;
    }
}

[ConnectionStringName("Default")]
public class InboxTestDbContext : AbpDbContext<InboxTestDbContext>, IHasEventInbox
{
    public DbSet<IncomingEventRecord> IncomingEvents { get; set; } = null!;

    public InboxTestDbContext(DbContextOptions<InboxTestDbContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ConfigureEventInbox();
    }
}

/// <summary>
/// 停在 2030-01-01 UTC 的時鐘，用來區分「讀 IClock」與「讀系統時間」。
/// </summary>
public class MutableClock : IClock
{
    public DateTime Now { get; set; } = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public DateTimeKind Kind => DateTimeKind.Utc;

    public bool SupportsMultipleTimezone => false;

    public DateTime Normalize(DateTime dateTime)
    {
        // 與 ABP 10.6 Clock.Normalize（Kind=Utc）一致：Local 才轉 UTC，Unspecified 只標記為 UTC、不位移。
        return dateTime.Kind switch
        {
            DateTimeKind.Local => dateTime.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(dateTime, DateTimeKind.Utc),
            _ => dateTime,
        };
    }

    public DateTime ConvertToUserTime(DateTime utcDateTime)
    {
        return utcDateTime;
    }

    public DateTimeOffset ConvertToUserTime(DateTimeOffset dateTimeOffset)
    {
        return dateTimeOffset;
    }

    public DateTime ConvertToUtc(DateTime dateTime)
    {
        return Normalize(dateTime);
    }
}

public sealed class CapturingLoggerProvider : ILoggerProvider
{
    public static readonly ConcurrentQueue<(LogLevel Level, string Message)> Entries = new();

    public ILogger CreateLogger(string categoryName)
    {
        return new CapturingLogger();
    }

    public void Dispose()
    {
    }

    private sealed class CapturingLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}

/// <summary>
/// SQLite 記憶體庫＋服務端以套件提供的入口宣告 Inbox（<c>UseYuuDbContext</c>＋<c>AddYuuEventInbox</c>）。
/// </summary>
[DependsOn(typeof(AbpEntityFrameworkCoreSqliteModule), typeof(AbpAutofacModule))]
public class EventInboxTestModule : AbpModule
{
    public const string BoxName = "YuuTest";

    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        context.Services.AddSingleton(connection);
        context.Services.AddLogging(builder => builder.AddProvider(new CapturingLoggerProvider()));
        context.Services.RemoveAll<IClock>();
        context.Services.AddSingleton<IClock>(new MutableClock());
        context.Services.AddAbpDbContext<InboxTestDbContext>();
        Configure<AbpDbContextOptions>(options => options.Configure(ctx => ctx.DbContextOptions.UseSqlite(connection)));
        context.Services.AddYuuEventInbox<InboxTestDbContext>();
        Configure<AbpDistributedEventBusOptions>(options =>
            options.Inboxes.Configure(BoxName, box => box.UseYuuDbContext<InboxTestDbContext>()));

        using var db = new InboxTestDbContext(new DbContextOptionsBuilder<InboxTestDbContext>().UseSqlite(connection).Options);
        db.GetService<IRelationalDatabaseCreator>().CreateTables();
    }

    public override void OnApplicationShutdown(ApplicationShutdownContext context)
    {
        context.ServiceProvider.GetRequiredService<SqliteConnection>().Dispose();
    }
}