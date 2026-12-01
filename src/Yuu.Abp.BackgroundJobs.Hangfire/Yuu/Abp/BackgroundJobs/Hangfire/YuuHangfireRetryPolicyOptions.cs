namespace Yuu.Abp.BackgroundJobs.Hangfire;

/// <summary>
/// 自動重試次數；次數不包含首次執行。
/// </summary>
public class YuuHangfireRetryPolicyOptions
{
    /// <summary>
    /// 一般工作預設重試三次。
    /// </summary>
    public int DefaultRetryAttempts { get; set; } = 3;

    /// <summary>
    /// 雲端同步預設不自動重試，由下次排程接續。
    /// </summary>
    public int CloudSyncRetryAttempts { get; set; }
}