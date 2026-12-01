using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Hangfire;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using Volo.Abp;
using Volo.Abp.AspNetCore;
using Volo.Abp.Authorization.Permissions;
using Volo.Abp.Autofac;
using Volo.Abp.Modularity;
using Volo.Abp.Security.Claims;
using Xunit;

namespace Yuu.Abp.BackgroundJobs.Hangfire.Tests;

/// <summary>
/// 規格 §2.1「儀表板：路徑與權限名稱由服務提供，套件只負責接 AbpHangfireAuthorizationFilter」。
/// 以 TestServer 起真 ABP ASP.NET Core 應用、真 PostgreSQL Hangfire storage，從 HTTP 外部觀察：
/// 服務指定路徑才有儀表板、未登入 401、已登入缺權限 403、具權限 200，且權限檢查用的正是服務提供的權限名稱。
/// （K2.Ops 本批不掛儀表板，見 §2.4；此處只驗套件介面。）
/// </summary>
[Collection(HangfireStaticStateCollection.Name)]
public sealed class YuuHangfireDashboardTests : IAsyncLifetime
{
    public const string DashboardPath = "/yuu-test-jobs";
    public const string DashboardPermission = "Yuu.Test.HangfireDashboard";

    private PostgresTestDatabase? _database;
    private WebApplication? _app;
    private HttpClient? _client;

    public async Task InitializeAsync()
    {
        _database = await PostgresTestDatabase.CreateAsync();
        RecordingPermissionChecker.Checked.Clear();
        _app = await DashboardTestHost.StartAsync(_database.ConnectionString, DashboardPath, DashboardPermission);
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app != null)
        {
            await _app.DisposeAsync();
        }

        if (_database != null)
        {
            await _database.DisposeAsync();
        }
    }

    [Fact]
    public async Task Anonymous_request_to_service_provided_path_is_rejected_with_401()
    {
        var response = await _client!.GetAsync(DashboardPath);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Authenticated_user_without_the_service_permission_is_rejected_with_403()
    {
        var response = await SendAsUserAsync(grant: false);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        RecordingPermissionChecker.Checked.ShouldContain(DashboardPermission);
    }

    [Fact]
    public async Task Authenticated_user_with_the_service_permission_sees_the_dashboard()
    {
        var response = await SendAsUserAsync(grant: true);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        RecordingPermissionChecker.Checked.Distinct().ShouldBe([DashboardPermission]);
    }

    [Fact]
    public async Task Dashboard_is_not_mounted_on_the_hangfire_default_path()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/hangfire");
        request.Headers.Add(TestAuthHandler.UserHeader, Guid.NewGuid().ToString());
        request.Headers.Add(TestAuthHandler.GrantHeader, "true");

        var response = await _client!.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    private Task<HttpResponseMessage> SendAsUserAsync(bool grant)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, DashboardPath);
        request.Headers.Add(TestAuthHandler.UserHeader, Guid.NewGuid().ToString());
        request.Headers.Add(TestAuthHandler.GrantHeader, grant ? "true" : "false");
        return _client!.SendAsync(request);
    }
}

/// <summary>
/// 服務未提供路徑或權限名稱時拒絕掛載（避免 AbpHangfireAuthorizationFilter 在無權限名稱時只檢查登入，任何已登入者都能操作 job）。
/// </summary>
[Collection(HangfireStaticStateCollection.Name)]
public sealed class YuuHangfireDashboardGuardTests
{
    [Theory]
    [InlineData("", "Yuu.Test.HangfireDashboard")]
    [InlineData("/yuu-test-jobs", "")]
    [InlineData("/yuu-test-jobs", "   ")]
    public async Task Missing_path_or_permission_refuses_to_mount(string path, string permission)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();

        await Should.ThrowAsync<Exception>(async () =>
        {
            await using var app = await DashboardTestHost.StartAsync(database.ConnectionString, path, permission);
        });
    }
}

/// <summary>
/// 起 TestServer 的 ABP 應用；設定只放記憶體值，content root 指向空的暫存目錄（不讀任何 appsettings）。
/// </summary>
internal static class DashboardTestHost
{
    public static async Task<WebApplication> StartAsync(string hangfireConnectionString, string path, string permission)
    {
        var contentRoot = Directory.CreateTempSubdirectory("yuu-hangfire-dashboard-").FullName;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing",
            ContentRootPath = contentRoot,
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Hangfire"] = hangfireConnectionString,
            ["BackgroundProcessing:Enabled"] = "false",
            [DashboardTestModule.PathKey] = path,
            [DashboardTestModule.PermissionKey] = permission,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Host.UseAutofac();
        await builder.AddApplicationAsync<DashboardTestModule>();
        var app = builder.Build();
        try
        {
            await app.InitializeApplicationAsync();
            await app.StartAsync();
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        return app;
    }
}

[DependsOn(typeof(YuuAbpBackgroundJobsHangfireModule), typeof(AbpAspNetCoreModule), typeof(AbpAutofacModule))]
public class DashboardTestModule : AbpModule
{
    public const string PathKey = "Test:DashboardPath";
    public const string PermissionKey = "Test:DashboardPermission";

    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        context.Services.AddAuthentication(TestAuthHandler.Scheme)
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.Scheme, _ => { });
        context.Services.RemoveAll<IPermissionChecker>();
        context.Services.AddTransient<IPermissionChecker, RecordingPermissionChecker>();
    }

    public override void OnApplicationInitialization(ApplicationInitializationContext context)
    {
        var app = context.GetApplicationBuilder();
        var configuration = context.ServiceProvider.GetRequiredService<IConfiguration>();
        app.UseAuthentication();
        app.UseYuuHangfireDashboard(configuration[PathKey]!, configuration[PermissionKey]!);
    }
}

/// <summary>
/// 依測試標頭建立已登入的 ABP 使用者（帶 UserId claim）；無標頭即匿名。
/// </summary>
public class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string Scheme = "YuuTest";
    public const string UserHeader = "X-Yuu-Test-User";
    public const string GrantHeader = "X-Yuu-Test-Grant";

    public TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(UserHeader, out var user))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var claims = new List<Claim> { new(AbpClaimTypes.UserId, user.ToString()), new(AbpClaimTypes.UserName, "yuu-test") };
        if (Request.Headers.TryGetValue(GrantHeader, out var grant) && grant == "true")
        {
            claims.Add(new Claim(RecordingPermissionChecker.GrantClaim, "true"));
        }

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme)));
    }
}

/// <summary>
/// 記錄被檢查的權限名稱；只在請求帶授權 claim 且名稱等於服務提供的權限時才放行。
/// </summary>
public class RecordingPermissionChecker : IPermissionChecker
{
    public const string GrantClaim = "yuu-test-grant";

    public static readonly ConcurrentBag<string> Checked = new();

    private readonly ICurrentPrincipalAccessor _principalAccessor;

    public RecordingPermissionChecker(ICurrentPrincipalAccessor principalAccessor)
    {
        _principalAccessor = principalAccessor;
    }

    public Task<bool> IsGrantedAsync(string name)
    {
        return IsGrantedAsync(_principalAccessor.Principal, name);
    }

    public Task<bool> IsGrantedAsync(ClaimsPrincipal? claimsPrincipal, string name)
    {
        Checked.Add(name);
        var granted = name == YuuHangfireDashboardTests.DashboardPermission
            && claimsPrincipal?.FindFirst(GrantClaim)?.Value == "true";
        return Task.FromResult(granted);
    }

    public Task<MultiplePermissionGrantResult> IsGrantedAsync(string[] names)
    {
        return IsGrantedAsync(_principalAccessor.Principal, names);
    }

    public async Task<MultiplePermissionGrantResult> IsGrantedAsync(ClaimsPrincipal? claimsPrincipal, string[] names)
    {
        var result = new MultiplePermissionGrantResult();
        foreach (var name in names)
        {
            result.Result[name] = await IsGrantedAsync(claimsPrincipal, name) ? PermissionGrantResult.Granted : PermissionGrantResult.Prohibited;
        }

        return result;
    }
}