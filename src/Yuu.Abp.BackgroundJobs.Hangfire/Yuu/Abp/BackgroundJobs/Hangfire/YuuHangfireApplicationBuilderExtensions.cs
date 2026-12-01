using System;
using Hangfire;
using Microsoft.AspNetCore.Builder;
using Volo.Abp.Hangfire;

namespace Yuu.Abp.BackgroundJobs.Hangfire;

/// <summary>
/// 以服務提供的路徑與權限掛載儀表板；語系由服務自行決定。
/// </summary>
public static class YuuHangfireApplicationBuilderExtensions
{
    /// <summary>
    /// 拒絕空白權限，避免誤將維運入口開放給所有已登入使用者。
    /// </summary>
    public static IApplicationBuilder UseYuuHangfireDashboard(this IApplicationBuilder app, string path, string permission)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        return app.UseHangfireDashboard(path, new DashboardOptions
        {
            AsyncAuthorization = [new AbpHangfireAuthorizationFilter(requiredPermissionName: permission)],
        });
    }
}