using System.Collections.Generic;

namespace Yuu.Abp.BackgroundJobs.Hangfire;

/// <summary>
/// 由服務指定需要清除的退役排程，不在共用套件保留業務型別名稱。
/// </summary>
public class YuuHangfireOptions
{
    /// <summary>
    /// 所有角色啟動時均移除的 recurring job 識別碼。
    /// </summary>
    public List<string> RetiredRecurringJobIds { get; } = [];
}