using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Common;
using Hangfire.PostgreSql;
using Hangfire.PostgreSql.Factories;
using Hangfire.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Shouldly;
using Xunit;

namespace Yuu.Abp.BackgroundJobs.Hangfire.Tests;

/// <summary>
/// Hangfire 的 <see cref="GlobalJobFilters"/>、<see cref="JobFilterProviders"/> 與 <see cref="JobStorage.Current"/> 都是行程內靜態狀態，
/// 動到它們的測試一律放進同一個 collection 依序執行。
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HangfireStaticStateCollection
{
    public const string Name = "Hangfire static state";
}

/// <summary>
/// 一次性的本機 PostgreSQL 測試資料庫：名稱帶亂數、測試結束 DROP ... WITH (FORCE)。
/// 管理連線來自環境變數 <see cref="ConnectionEnvVar"/>（指向本機 PostgreSQL 的 postgres 管理庫，沿用 K2.Ops 驗收測試同名變數），
/// 不讀任何服務的 appsettings；密碼不輸出。
/// </summary>
public sealed class PostgresTestDatabase : IAsyncDisposable
{
    public const string ConnectionEnvVar = "CLOUDS_TEST_PG_CONNECTION";

    private readonly NpgsqlConnectionStringBuilder _admin;

    private PostgresTestDatabase(NpgsqlConnectionStringBuilder admin, string name)
    {
        _admin = admin;
        Name = name;
        ConnectionString = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = name, Pooling = false }.ConnectionString;
    }

    /// <summary>
    /// 測試資料庫名稱（yuu_hangfire_test_ 前綴＋亂數）。
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// 指向測試資料庫的連線字串；只在程序內使用，不輸出。
    /// </summary>
    public string ConnectionString { get; }

    /// <summary>
    /// 建立新的空資料庫；未設定環境變數時直接失敗並說明前置條件（不是功能紅燈）。
    /// </summary>
    public static async Task<PostgresTestDatabase> CreateAsync()
    {
        var raw = Environment.GetEnvironmentVariable(ConnectionEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new InvalidOperationException(
                $"PREREQUISITE: environment variable {ConnectionEnvVar} is not set (local PostgreSQL admin connection to the postgres database).");
        }

        var admin = new NpgsqlConnectionStringBuilder(raw) { Pooling = false };
        var name = "yuu_hangfire_test_" + Guid.NewGuid().ToString("N")[..12];
        await using var connection = new NpgsqlConnection(admin.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
        await command.ExecuteNonQueryAsync();
        return new PostgresTestDatabase(admin, name);
    }

    /// <summary>
    /// 測試資料庫中是否已有指定 schema（用來確認 Hangfire 表建在哪一個庫）。
    /// </summary>
    public async Task<bool> SchemaExistsAsync(string schema)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM information_schema.schemata WHERE schema_name = @s)", connection);
        command.Parameters.AddWithValue("s", schema);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>
    /// 只刪除本測試建立的資料庫（名稱前綴核對後才 DROP）。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Name.ShouldStartWith("yuu_hangfire_test_");
        await using var connection = new NpgsqlConnection(_admin.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)", connection);
        await command.ExecuteNonQueryAsync();
    }
}

/// <summary>
/// 直接開 Hangfire storage 讀寫測試資料庫，不經受測模組：用來預先種入舊 recurring job、事後讀回狀態。
/// </summary>
public static class HangfireStorageProbe
{
    public static PostgreSqlStorage Open(string connectionString)
    {
        var options = new PostgreSqlStorageOptions { PrepareSchemaIfNecessary = true };
        return new PostgreSqlStorage(new NpgsqlConnectionFactory(connectionString, options), options);
    }

    public static void SeedRecurringJob(string connectionString, string recurringJobId)
    {
        var storage = Open(connectionString);
        new RecurringJobManager(storage).AddOrUpdate(recurringJobId,
            Job.FromExpression<SeedRecurringJob>(job => job.Run()), Cron.Daily());
    }

    public static IReadOnlyList<string> RecurringJobIds(string connectionString)
    {
        var storage = Open(connectionString);
        using var connection = storage.GetConnection();
        return connection.GetRecurringJobs().Select(job => job.Id).ToList();
    }

    public static long EnqueuedCount(string connectionString, string queue = "default")
    {
        return Open(connectionString).GetMonitoringApi().EnqueuedCount(queue);
    }

    public static long SucceededCount(string connectionString)
    {
        return Open(connectionString).GetMonitoringApi().SucceededListCount();
    }
}

/// <summary>
/// 預先種入 storage 的 recurring job 目標型別；本身不會被執行。
/// </summary>
public class SeedRecurringJob
{
    public void Run()
    {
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