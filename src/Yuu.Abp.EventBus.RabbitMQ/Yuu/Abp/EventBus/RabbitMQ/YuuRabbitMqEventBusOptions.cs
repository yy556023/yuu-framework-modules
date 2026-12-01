using System;
using System.Collections.Generic;

namespace Yuu.Abp.EventBus.RabbitMQ;

/// <summary>
/// 服務持有的拓撲與事件政策；不包含任何應用專屬名稱。
/// </summary>
public class YuuRabbitMqEventBusOptions
{
    /// <summary>
    /// RabbitMQ definition JSON；啟用宣告時必填。
    /// </summary>
    public string? TopologyDefinitionJson { get; set; }

    /// <summary>
    /// 宣告完成後刪除的退役交換器，不刪除佇列或訊息。
    /// </summary>
    public List<string> RetiredExchanges { get; } = [];

    /// <summary>
    /// 以區分大小寫的前綴判定 mandatory publish。
    /// </summary>
    public List<string> MandatoryRouteEventNamePrefixes { get; } = [];

    /// <summary>
    /// 不在 Inbox 外層交易內執行的事件；handler 必須自行保證業務冪等。
    /// </summary>
    public List<Type> SelfManagedTransactionEventTypes { get; } = [];
}