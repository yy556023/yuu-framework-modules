using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Yuu.Abp.EventBus.RabbitMQ;

/// <summary>
/// 依服務提供的 JSON 宣告拓撲，broker 拒絕時保留錯誤，不刪除重建既有資源。
/// </summary>
public static class YuuRabbitMqTopologyProvisioner
{
    /// <summary>
    /// 宣告交換器、佇列與綁定；支援 RabbitMQ definition 格式中的 queue binding。
    /// </summary>
    public static async Task ProvisionAsync(IChannel channel, string definitionJson, CancellationToken cancellationToken = default)
    {
        using var definition = JsonDocument.Parse(definitionJson);
        var root = definition.RootElement;

        foreach (var exchange in root.GetProperty("exchanges").EnumerateArray())
        {
            await channel.ExchangeDeclareAsync(exchange.GetProperty("name").GetString()!, exchange.GetProperty("type").GetString()!,
                exchange.GetProperty("durable").GetBoolean(), exchange.GetProperty("auto_delete").GetBoolean(),
                ReadArguments(exchange), cancellationToken: cancellationToken);
        }

        foreach (var queue in root.GetProperty("queues").EnumerateArray())
        {
            await channel.QueueDeclareAsync(queue.GetProperty("name").GetString()!, queue.GetProperty("durable").GetBoolean(),
                exclusive: false, queue.GetProperty("auto_delete").GetBoolean(), ReadArguments(queue),
                cancellationToken: cancellationToken);
        }

        foreach (var binding in root.GetProperty("bindings").EnumerateArray())
        {
            var destinationType = binding.GetProperty("destination_type").GetString();
            if (destinationType != "queue")
            {
                throw new InvalidOperationException($"Unsupported business event binding destination type: {destinationType}");
            }

            await channel.QueueBindAsync(binding.GetProperty("destination").GetString()!, binding.GetProperty("source").GetString()!,
                binding.GetProperty("routing_key").GetString()!, ReadArguments(binding), cancellationToken: cancellationToken);
        }
    }

    /// <summary>
    /// 刪除已退役的交換器；不存在時視為已刪。用獨立 channel 呼叫：broker 回錯會關閉 channel。
    /// </summary>
    public static async Task DeleteExchangesAsync(IChannel channel, IEnumerable<string> exchanges, CancellationToken cancellationToken = default)
    {
        foreach (var exchange in exchanges)
        {
            try
            {
                await channel.ExchangeDeleteAsync(exchange, ifUnused: false, cancellationToken: cancellationToken);
            }
            catch (OperationInterruptedException exception) when (exception.ShutdownReason?.ReplyCode == 404)
            {
                // 已不存在即達成目的。
            }
        }
    }

    private static Dictionary<string, object?> ReadArguments(JsonElement element)
    {
        var arguments = new Dictionary<string, object?>();
        if (!element.TryGetProperty("arguments", out var values))
        {
            return arguments;
        }

        foreach (var argument in values.EnumerateObject())
        {
            arguments[argument.Name] = argument.Value.ValueKind switch
            {
                JsonValueKind.String => argument.Value.GetString(),
                JsonValueKind.Number => argument.Value.GetInt64(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new InvalidOperationException($"Unsupported topology argument type for '{argument.Name}'.")
            };
        }

        return arguments;
    }
}