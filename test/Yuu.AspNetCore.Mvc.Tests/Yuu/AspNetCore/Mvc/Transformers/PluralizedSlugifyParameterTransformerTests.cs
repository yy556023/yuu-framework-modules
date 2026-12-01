using Shouldly;
using Xunit;
using Yuu.AspNetCore.Mvc.Transformers;

namespace Yuu.AspNetCore.Mvc.Tests.Transformers;

/// <summary>
/// 鎖定 <see cref="PluralizedSlugifyParameterTransformer"/> 現行轉換結果（現行路由即契約，回歸守門）。
/// Admin／User Host 以 <c>UsePluralizedSlugifiedRoutes()</c> 掛上本轉換器，只作用於 <c>[controller]</c>／<c>[action]</c> token；
/// 第一組案例取自 Admin 控制器名稱（去掉 Controller 字尾），轉換結果與其明確 <c>[Route]</c> 一致；第二組鎖定 Pluralize 各規則分支。
/// </summary>
public class PluralizedSlugifyParameterTransformerTests
{
    [Theory]
    [InlineData("PlatformSetting", "platform-settings")]
    [InlineData("CloudPublicIp", "cloud-public-ips")]
    [InlineData("CloudSecurityGroup", "cloud-security-groups")]
    [InlineData("CustomerUsage", "customer-usages")]
    [InlineData("BillingModeSpec", "billing-mode-specs")]
    public void TransformOutbound_Should_Return_Current_Route_For_Admin_Controllers(string value, string expected)
    {
        var transformer = new PluralizedSlugifyParameterTransformer();

        transformer.TransformOutbound(value).ShouldBe(expected);
    }

    [Theory]
    // 以 s 結尾一律加 es：鎖定現行 Pluralize 規則，不代表任何實際路由。
    [InlineData("Address", "addresses")]
    [InlineData("Category", "categories")]
    [InlineData("Key", "keys")]
    [InlineData("Knife", "knives")]
    [InlineData("Leaf", "leaves")]
    [InlineData("Person", "people")]
    public void TransformOutbound_Should_Apply_Current_Pluralize_Rules(string value, string expected)
    {
        var transformer = new PluralizedSlugifyParameterTransformer();

        transformer.TransformOutbound(value).ShouldBe(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TransformOutbound_Should_Return_Null_For_Null_Or_Blank(string? value)
    {
        var transformer = new PluralizedSlugifyParameterTransformer();

        transformer.TransformOutbound(value).ShouldBeNull();
    }
}