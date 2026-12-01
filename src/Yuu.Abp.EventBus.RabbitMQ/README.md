# 背景套件接線

兩個模組以 `BackgroundProcessing:Enabled` 控制角色，缺鍵視為 `false`。角色旗標只能停用處理；服務明確停用的 Inbox／Outbox、背景工作或 worker 不會因角色開啟而重新啟用。API 角色的事件應使用業務交易內的 Outbox 發布。

## RabbitMQ

- Host 依賴 `YuuAbpEventBusRabbitMqModule`。連線讀取 `RabbitMq:Host`、`Port`、`VirtualHost`、`Username`、`Password`；前三者缺鍵預設為 localhost、5672、/。背景角色的 Username／Password 缺鍵或空白時拒絕啟動，不退回 guest；API 角色不需要 broker 憑證。服務應明確提供自己的連線與 vhost。
- Exchange／client 名稱由服務設定 `AbpRabbitMqEventBusOptions`，亦可使用 `RabbitMq:EventBus` 區段。prefetch 預設 16，Host 關機等待時間由服務設定，套件不覆寫。
- `YuuRabbitMqEventBusOptions` 提供 `TopologyDefinitionJson`、`RetiredExchanges`、`MandatoryRouteEventNamePrefixes` 與 `SelfManagedTransactionEventTypes`。
- `RabbitMq:ProvisionTopology` 缺鍵視為 true。背景角色啟用宣告卻未提供 JSON 時拒絕啟動；false 時被動確認本端 exchange 與 queue。API 角色完全不建立 broker 連線。
- 單筆及批次發布均等待 publisher confirms；指定前綴的事件使用 mandatory，發布者 UserId 取自連線設定的 Username。
- Inbox 預設 RetryLater，首次執行之外最多重試三次；退避時間使用 `IClock`。自管交易事件沒有 handler 外層 UoW，handler 必須自行保證持久化與冪等，完成後才確認 Inbox。

## EF Inbox

`Yuu.Abp.EntityFrameworkCore.DistributedEvents` 提供 `AddYuuEventInbox<TDbContext>()`，並以 `InboxConfig.UseYuuDbContext<TDbContext>()` 選用自訂 Inbox。DbContext 必須實作 `IHasEventInbox`，資料表與 migration 仍由服務負責。

清理只刪除 HandledTime 超過 ABP 保留期的 Processed 列，Discarded 永久保留。`IFailedDistributedEventManager` 提供失敗摘要與原子 Discarded → Pending 重送，不暴露 payload；權限與 API 由服務負責。每個註冊指定一個 DbContext；多庫服務可直接解析對應的 `FailedDistributedEventManager<TDbContext>`。

## Hangfire

Host 依賴 `YuuAbpBackgroundJobsHangfireModule`，必須提供獨立 `ConnectionStrings:Hangfire`，缺鍵或空白不退回業務庫。所有角色在 server 啟動前依 `YuuHangfireOptions.RetiredRecurringJobIds` 清除退役排程。

`YuuHangfireBackgroundWorkerManager` 在 `AddAsync` 寫入排程前檢查 `AbpBackgroundWorkerOptions.IsEnabled`，同時涵蓋原生 Hangfire worker 與 periodic worker adapter。ABP 10.6 原生 manager 不在註冊時檢查此旗標，單純關閉 server 並不足以禁止 API 角色修改排程。停用時不註冊，也不刪除共用 storage 的現役排程。

`YuuHangfireRetryPolicyOptions` 預設一般工作重試三次、`[CloudSyncJob]` 工作零次；標記可穿透 periodic worker adapter。工作明確指定的 Hangfire 重試屬性仍優先。

儀表板需由服務明確呼叫 `UseYuuHangfireDashboard(path, permission)`，兩個參數均不得空白。套件使用 ABP 權限過濾器，語系由服務決定。
