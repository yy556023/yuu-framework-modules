using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Autofac;
using Volo.Abp.Data;
using Volo.Abp.EntityFrameworkCore;
using Volo.Abp.EntityFrameworkCore.DistributedEvents;
using Volo.Abp.EntityFrameworkCore.Sqlite;
using Volo.Abp.EventBus.Distributed;
using Volo.Abp.EventBus.RabbitMq;
using Volo.Abp.Modularity;
using Volo.Abp.RabbitMQ;
using Volo.Abp.Timing;
using Xunit;

namespace Yuu.Abp.EventBus.RabbitMQ.Tests;

/// <summary>
/// 測試用 DbContext：只含 ABP Inbox／Outbox 兩張表，SQLite 記憶體庫。
/// </summary>
[ConnectionStringName("Default")]
public class EventBoxesTestDbContext : AbpDbContext<EventBoxesTestDbContext>, IHasEventInbox, IHasEventOutbox
{
    public DbSet<IncomingEventRecord> IncomingEvents { get; set; } = null!;

    public DbSet<OutgoingEventRecord> OutgoingEvents { get; set; } = null!;

    public EventBoxesTestDbContext(DbContextOptions<EventBoxesTestDbContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ConfigureEventInbox();
        modelBuilder.ConfigureEventOutbox();
    }
}

/// <summary>
/// 可手動推進的時鐘；預設停在遠離實際時間的 2030-01-01 UTC，用來區分「讀 IClock」與「讀系統時間」。
/// </summary>
public class MutableClock : IClock
{
    public static readonly DateTime DefaultNow = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public DateTime Now { get; set; } = DefaultNow;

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

/// <summary>
/// SQLite 記憶體庫＋Inbox／Outbox 設定（box 名稱 <see cref="BoxName"/>），不碰任何實際環境。
/// 角色開關與 RabbitMQ 連線由各測試以記憶體設定提供；本模組只設 SQLite 與 box。
/// </summary>
[DependsOn(typeof(YuuAbpEventBusRabbitMqModule), typeof(AbpEntityFrameworkCoreSqliteModule), typeof(AbpAutofacModule))]
public class SqliteEventBoxesTestModule : AbpModule
{
    public const string BoxName = "YuuTest";

    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        context.Services.AddSingleton(connection);
        context.Services.AddAbpDbContext<EventBoxesTestDbContext>();
        Configure<AbpDbContextOptions>(options => options.Configure(ctx => ctx.DbContextOptions.UseSqlite(connection)));
        Configure<AbpDistributedEventBusOptions>(options =>
        {
            options.Outboxes.Configure(BoxName, box => box.UseDbContext<EventBoxesTestDbContext>());
            options.Inboxes.Configure(BoxName, box => box.UseDbContext<EventBoxesTestDbContext>());
        });

        // 測試要求替換傳輸時（YuuEventBusModuleTests），在受測模組註冊之後覆蓋，才能觀察受測類別是否呼叫它們。
        var transport = context.Services.GetSingletonInstanceOrNull<TransportOverride>();
        if (transport != null)
        {
            context.Services.RemoveAll<IConnectionPool>();
            context.Services.AddSingleton(transport.Pool);
            context.Services.RemoveAll<IRabbitMqMessageConsumerFactory>();
            context.Services.AddSingleton(transport.Factory);
        }

        var connectionOptions = new DbContextOptionsBuilder<EventBoxesTestDbContext>().UseSqlite(connection).Options;
        using var dbContext = new EventBoxesTestDbContext(connectionOptions);
        dbContext.GetService<IRelationalDatabaseCreator>().CreateTables();
    }

    public override void OnApplicationShutdown(ApplicationShutdownContext context)
    {
        context.ServiceProvider.GetRequiredService<SqliteConnection>().Dispose();
    }
}

/// <summary>
/// 測試用設定：只放記憶體值，不讀任何實際環境設定檔。
/// </summary>
public static class TestConfiguration
{
    public static IConfigurationRoot Build(IDictionary<string, string?> values)
    {
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}

/// <summary>
/// 一次性的本機 RabbitMQ vhost：名稱帶亂數，經 management API 建立、授權並於結束時整個刪除（連同其中所有 exchange／queue）。
/// 連線來自環境變數（未設定時用本機預設 127.0.0.1:5672／15672、guest），不讀任何服務設定檔；密碼不輸出。
/// </summary>
public sealed class RabbitMqTestVhost : IAsyncLifetime
{
    public const string HostEnvVar = "YUU_TEST_RABBITMQ_HOST";
    public const string PortEnvVar = "YUU_TEST_RABBITMQ_PORT";
    public const string ManagementPortEnvVar = "YUU_TEST_RABBITMQ_MANAGEMENT_PORT";
    public const string UsernameEnvVar = "YUU_TEST_RABBITMQ_USERNAME";
    public const string PasswordEnvVar = "YUU_TEST_RABBITMQ_PASSWORD";

    private HttpClient? _management;

    public string Host { get; } = Environment.GetEnvironmentVariable(HostEnvVar) ?? "127.0.0.1";

    public int Port { get; } = int.Parse(Environment.GetEnvironmentVariable(PortEnvVar) ?? "5672");

    public int ManagementPort { get; } = int.Parse(Environment.GetEnvironmentVariable(ManagementPortEnvVar) ?? "15672");

    public string Username { get; } = Environment.GetEnvironmentVariable(UsernameEnvVar) ?? "guest";

    public string Password { get; } = Environment.GetEnvironmentVariable(PasswordEnvVar) ?? "guest";

    public string VirtualHost { get; } = "yuu-eventbus-test-" + Guid.NewGuid().ToString("N")[..12];

    public async Task InitializeAsync()
    {
        _management = new HttpClient { BaseAddress = new Uri($"http://{Host}:{ManagementPort}/api/") };
        _management.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Username}:{Password}")));
        var vhost = Uri.EscapeDataString(VirtualHost);
        (await _management.PutAsync($"vhosts/{vhost}", Json("{}"))).EnsureSuccessStatusCode();
        (await _management.PutAsync($"permissions/{vhost}/{Uri.EscapeDataString(Username)}",
            Json("""{"configure":".*","write":".*","read":".*"}"""))).EnsureSuccessStatusCode();
    }

    public async Task DisposeAsync()
    {
        if (_management == null)
        {
            return;
        }

        VirtualHost.ShouldStartWith("yuu-eventbus-test-");
        var response = await _management.DeleteAsync($"vhosts/{Uri.EscapeDataString(VirtualHost)}");
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            response.EnsureSuccessStatusCode();
        }

        _management.Dispose();
    }

    /// <summary>
    /// 受測模組讀取的 RabbitMQ 連線設定（Admin 的 <c>RabbitMq:*</c> 鍵）。
    /// </summary>
    public Dictionary<string, string?> ConnectionSettings()
    {
        return new Dictionary<string, string?>
        {
            ["RabbitMq:Host"] = Host,
            ["RabbitMq:Port"] = Port.ToString(),
            ["RabbitMq:VirtualHost"] = VirtualHost,
            ["RabbitMq:Username"] = Username,
            ["RabbitMq:Password"] = Password,
        };
    }

    public Task<IConnection> ConnectAsync()
    {
        return new ConnectionFactory
        {
            HostName = Host,
            Port = Port,
            VirtualHost = VirtualHost,
            UserName = Username,
            Password = Password,
        }.CreateConnectionAsync();
    }

    /// <summary>
    /// 以被動宣告判斷 exchange 是否存在（broker 回 404 會關閉 channel，所以每次用新 channel）。
    /// </summary>
    public async Task<bool> ExchangeExistsAsync(string name)
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();
        try
        {
            await channel.ExchangeDeclarePassiveAsync(name);
            return true;
        }
        catch (OperationInterruptedException error) when (error.ShutdownReason?.ReplyCode == 404)
        {
            return false;
        }
    }

    public async Task<bool> QueueExistsAsync(string name)
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();
        try
        {
            await channel.QueueDeclarePassiveAsync(name);
            return true;
        }
        catch (OperationInterruptedException error) when (error.ShutdownReason?.ReplyCode == 404)
        {
            return false;
        }
    }

    /// <summary>
    /// 目前連到本測試 vhost 的 AMQP 連線數（management API）。
    /// </summary>
    public async Task<int> ConnectionCountAsync()
    {
        var json = await _management!.GetStringAsync($"vhosts/{Uri.EscapeDataString(VirtualHost)}/connections");
        using var document = System.Text.Json.JsonDocument.Parse(json);
        return document.RootElement.GetArrayLength();
    }

    private static StringContent Json(string body)
    {
        return new StringContent(body, Encoding.UTF8, "application/json");
    }
}