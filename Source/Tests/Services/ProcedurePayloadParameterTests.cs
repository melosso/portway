using System.Text.Json;
using Dapper;
using Moq;
using PortwayApi.Services;
using PortwayApi.Services.Providers;
using Xunit;

namespace PortwayApi.Tests.Services;

public class ProcedurePayloadParameterTests
{
    private static DynamicParameters Bind(string payload)
    {
        var provider = new Mock<ISqlProvider>();
        provider.Setup(p => p.ProcedureValue(It.IsAny<string>())).Returns((string v) => v);

        var parameters = new DynamicParameters();
        parameters.Add("@Method", "INSERT");
        parameters.Add("@TenantId", "acme");
        SqlRequestHandler.AddPayloadParameters(parameters, JsonDocument.Parse(payload).RootElement, provider.Object);
        return parameters;
    }

    [Fact]
    public void PayloadMethodDoesNotReplaceServerMethod()
    {
        var parameters = Bind("""{"Method":"DELETE","Name":"x"}""");

        Assert.Equal("INSERT", parameters.Get<string>("Method"));
        Assert.Equal("x", parameters.Get<string>("Name"));
    }

    [Theory]
    [InlineData("TenantId")]
    [InlineData("tenantid")]
    public void PayloadTenantColumnIsDropped(string name)
    {
        var parameters = Bind($$"""{"{{name}}":"other","Name":"x"}""");

        Assert.Equal("acme", parameters.Get<string>("TenantId"));
        Assert.Equal(["Method", "TenantId", "Name"], parameters.ParameterNames);
    }
}
