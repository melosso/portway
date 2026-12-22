using PortwayApi.Helpers;
using Xunit;

namespace PortwayApi.Tests.Helpers;

public class UrlRewriterTests
{
    private static string Rewrite(string content, string path) =>
        UrlRewriter.RewriteUrl(content, "http://erp:8020", path, "https://gateway", "/api/500/CRM/Accounts");

    [Theory]
    [InlineData("{\"uri\":\"http://erp:8020/erp/Account\"}", "{\"uri\":\"https://gateway/api/500/CRM/Accounts\"}")]
    [InlineData("{\"uri\":\"http://erp:8020/erp/Account/5\"}", "{\"uri\":\"https://gateway/api/500/CRM/Accounts/5\"}")]
    [InlineData("{\"uri\":\"http://erp:8020/erp/Account?$skip=5\"}", "{\"uri\":\"https://gateway/api/500/CRM/Accounts?$skip=5\"}")]
    [InlineData("{\"uri\":\"http://erp:8020/erp/Account(guid'1')\"}", "{\"uri\":\"https://gateway/api/500/CRM/Accounts(guid'1')\"}")]
    [InlineData("<id>http://erp:8020/erp/Account</id>", "<id>https://gateway/api/500/CRM/Accounts</id>")]
    public void EndpointUrl_IsReplacedByGatewayUrl(string content, string expected) => Assert.Equal(expected, Rewrite(content, "/erp/Account"));

    [Theory]
    [InlineData("/services/Exact.Entity.REST.EG/Account")]
    [InlineData("/Synergy/services/Exact.Entity.REST.svc/Account")]
    public void ExactUrl_IsReplacedByGatewayUrl(string path) =>
        Assert.Equal("{\"uri\":\"https://gateway/api/500/CRM/Accounts(guid'1')\"}", Rewrite($"{{\"uri\":\"http://erp:8020{path}(guid'1')\"}}", path));

    [Fact]
    public void LongerEntityName_IsNotReadAsEndpointUrl() =>
        Assert.DoesNotContain("/CRM/AccountsType", Rewrite("{\"uri\":\"http://erp:8020/erp/AccountType(1)\"}", "/erp/Account"));
}
