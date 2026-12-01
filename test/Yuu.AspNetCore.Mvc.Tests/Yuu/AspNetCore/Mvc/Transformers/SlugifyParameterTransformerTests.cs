using Shouldly;
using Xunit;
using Yuu.AspNetCore.Mvc.Transformers;

namespace Yuu.AspNetCore.Mvc.Tests.Transformers;

/// <summary>
/// 鎖定 <see cref="SlugifyParameterTransformer"/> 現行轉換結果（現行路由即契約，回歸守門）。
/// </summary>
public class SlugifyParameterTransformerTests
{
    [Theory]
    [InlineData("Customer", "customer")]
    [InlineData("CustomerInstance", "customer-instance")]
    [InlineData("customerInstance", "customer-instance")]
    [InlineData("CloudPublicIp", "cloud-public-ip")]
    [InlineData("VMOrder", "vmorder")]
    public void TransformOutbound_Should_Return_Current_Slug(string value, string expected)
    {
        var transformer = new SlugifyParameterTransformer();

        transformer.TransformOutbound(value).ShouldBe(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void TransformOutbound_Should_Return_Null_For_Null_Or_Empty(string? value)
    {
        var transformer = new SlugifyParameterTransformer();

        transformer.TransformOutbound(value).ShouldBeNull();
    }
}