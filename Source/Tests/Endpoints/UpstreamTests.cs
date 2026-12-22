using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using PortwayApi.Tests.Base;
using Upstream;
using Xunit;

namespace PortwayApi.Tests.Endpoints;

/// <summary>
/// One upstream on port 8020 and one gateway with its credentials per test class
/// </summary>
public sealed class UpstreamFixture : IAsyncLifetime
{
    private readonly WebApplication _upstream = UpstreamHost.Create("--urls", "http://localhost:8020");
    private WebApplicationFactory<Program>? _gateway;

    public async ValueTask InitializeAsync() => await _upstream.StartAsync(TestContext.Current.CancellationToken);

    public WebApplicationFactory<Program> Gateway(WebApplicationFactory<Program> factory) => _gateway ??= WithPassword(factory, Ntlm.Password);

    public static WebApplicationFactory<Program> WithPassword(WebApplicationFactory<Program> factory, string password) =>
        factory.WithWebHostBuilder(builder => builder
            .UseSetting("Proxy:Username", Ntlm.UserName)
            .UseSetting("Proxy:Password", password)
            .UseSetting("Proxy:Domain", Ntlm.Domain));

    public async ValueTask DisposeAsync()
    {
        if (_gateway is not null)
            await _gateway.DisposeAsync();
        await _upstream.DisposeAsync();
    }
}

/// <summary>
/// Sample proxy endpoints against the local upstream, through the real gateway pipeline
/// </summary>
public class UpstreamTests : ApiTestBase, IClassFixture<UpstreamFixture>
{
    private readonly HttpClient _gateway;

    public UpstreamTests(UpstreamFixture fixture)
    {
        SetAllowedEnvironments("500", "CRM", "WMS");
        _gateway = CreateClient(fixture.Gateway(_factory));
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-token");
        return client;
    }

    private async Task<JsonElement> GetAsync(string path, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await _gateway.GetAsync(path, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(expected == response.StatusCode, $"{response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpMethod method, string path, string body, string contentType = "application/json")
    {
        using var request = new HttpRequestMessage(method, path) { Content = new StringContent(body, Encoding.UTF8, contentType) };
        var response = await _gateway.SendAsync(request, TestContext.Current.CancellationToken);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static string Example(string endpoint) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "endpoints", "Proxy", endpoint, "examples", "POST.txt"));

    [Theory]
    [InlineData("/api/500/CRM/Accounts", 5000)]
    [InlineData("/api/500/Masterdata/Classifications", 250)]
    [InlineData("/api/CRM/CRM/Contacts", 5000)]
    [InlineData("/api/CRM/CRM/Workflow/Requests", 5000)]
    public async Task NtlmEndpoint_ReturnsEveryRow(string path, int rows)
    {
        var results = (await GetAsync(path)).GetProperty("d").GetProperty("results");

        Assert.Equal(rows, results.GetArrayLength());
        Assert.StartsWith($"http://localhost{path}(guid'", results[0].GetProperty("__metadata").GetProperty("uri").GetString());
    }

    [Fact]
    public async Task NtlmEndpoint_WrongPassword_Returns502()
    {
        await using var factory = UpstreamFixture.WithPassword(_factory, "wrong");
        using var gateway = CreateClient(factory);

        var response = await gateway.GetAsync("/api/500/CRM/Accounts?$top=1", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
    }

    [Fact]
    public async Task Paging_ReturnsDisjointOrderedPages()
    {
        var codes = new List<string?>();
        for (var skip = 0; skip < 300; skip += 100)
        {
            var page = (await GetAsync($"/api/500/CRM/Accounts?$orderby=Country desc,Code&$top=100&$skip={skip}&$inlinecount=allpages")).GetProperty("d");
            Assert.Equal("5000", page.GetProperty("__count").GetString());
            codes.AddRange(page.GetProperty("results").EnumerateArray().Select(row => row.GetProperty("Code").GetString()));
        }

        Assert.Equal(300, codes.Distinct().Count());
    }

    [Fact]
    public async Task AtomAccept_ReturnsAtomFeed()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/500/CRM/Accounts?$top=3");
        request.Headers.Accept.ParseAdd("application/atom+xml");

        var response = await _gateway.SendAsync(request, TestContext.Current.CancellationToken);
        var feed = XDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.All(feed.Descendants(XName.Get("id", "http://www.w3.org/2005/Atom")), id => Assert.StartsWith("http://localhost/api/500/CRM/Accounts", id.Value));
        Assert.DoesNotContain("/erp/", feed.ToString());
        Assert.Equal(3, feed.Root!.Elements(XName.Get("entry", "http://www.w3.org/2005/Atom")).Count());
    }

    [Fact]
    public async Task Account_CreateMergeDelete_ChangesUpstreamRow()
    {
        var (created, body) = await SendAsync(HttpMethod.Post, "/api/500/CRM/Accounts", """{"Code":"T1","Name":"Test <b> & \"co\""}""");
        Assert.Equal(HttpStatusCode.Created, created);
        var path = $"/api/500/CRM/Accounts/{JsonDocument.Parse(body).RootElement.GetProperty("d").GetProperty("ID").GetString()}";

        var (merged, _) = await SendAsync(HttpMethod.Put, path, """{"Name":"Renamed"}""");
        Assert.Equal(HttpStatusCode.NoContent, merged);
        var row = (await GetAsync(path)).GetProperty("d");
        Assert.Equal(("T1", "Renamed"), (row.GetProperty("Code").GetString(), row.GetProperty("Name").GetString()));

        var deleted = await _gateway.DeleteAsync(path, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        await GetAsync(path, HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("/api/500/Sales/Orders", "Sales/Orders", "CreateOrderLines", "CreateOrderHeader", "TransactionKey", "Sales/OrderLine")]
    [InlineData("/api/500/Sales/Invoices", "Sales/Invoices", "CreateInvoiceLines", "CreateInvoiceHeader", "InvoiceID", "Sales/InvoiceLine")]
    [InlineData("/api/500/Finance/FinancialEntries", "Finance/FinancialEntries", "CreateFinancialLine", "CreateFinancialHeader", "TransactionKey", "Finance/FinancialLine")]
    public async Task Composite_HeaderHasKeyOfEveryLine(string path, string example, string lineStep, string headerStep, string key, string lineEndpoint)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, path, Example(example));
        Assert.True(status == HttpStatusCode.OK, body);

        var steps = JsonDocument.Parse(body).RootElement.GetProperty("stepResults");
        var header = steps.GetProperty(headerStep).GetProperty("d").GetProperty(key).GetString();
        Assert.All(steps.GetProperty(lineStep).EnumerateArray(), line =>
        {
            Assert.Equal(header, line.GetProperty("d").GetProperty(key).GetString());
            Assert.StartsWith($"http://localhost/api/500/{lineEndpoint}(guid'", line.GetProperty("d").GetProperty("__metadata").GetProperty("uri").GetString());
        });
    }

    [Fact]
    public async Task DocumentComposite_LinksBinaryAndDocument()
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "/api/CRM/CRM/Documents/Attachments", Example("CRM/Documents/Attachments"));
        Assert.True(status == HttpStatusCode.OK, body);

        var steps = JsonDocument.Parse(body).RootElement.GetProperty("stepResults");
        var link = steps.GetProperty("CreateDocumentAttachment").GetProperty("d");
        Assert.Equal(steps.GetProperty("UploadBinary").GetProperty("d").GetProperty("MessageID").GetString(), link.GetProperty("MessageID").GetString());
        Assert.Equal(steps.GetProperty("CreateDocument").GetProperty("d").GetProperty("ID").GetString(), link.GetProperty("DocumentID").GetString());
    }

    [Fact]
    public async Task Shipments_BearerIsSetByEndpoint()
    {
        var page = await GetAsync("/api/WMS/WMS/Shipments?$top=2&$count=true");

        Assert.Equal((5000, 2), (page.GetProperty("count").GetInt32(), page.GetProperty("value").GetArrayLength()));
        using var direct = new HttpClient();
        var refused = await direct.GetAsync("http://localhost:8020/api/shipments", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    [Theory]
    [InlineData("SHP-000001", HttpStatusCode.OK, "GetShipmentResponse")]
    [InlineData("SHP-X", HttpStatusCode.InternalServerError, "Fault")]
    public async Task Soap_ReturnsResponseOrFault(string number, HttpStatusCode expected, string element)
    {
        var envelope = $"""<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><GetShipment xmlns="urn:portway:wms"><Number>{number}</Number></GetShipment></s:Body></s:Envelope>""";

        var (status, body) = await SendAsync(HttpMethod.Post, "/api/WMS/WMS/Shipments", envelope, "text/xml");

        Assert.Equal(expected, status);
        Assert.Contains(XDocument.Parse(body).Descendants(), e => e.Name.LocalName == element);
    }
}

public class ODataExpressionTests
{
    private static readonly EntitySet Set = new("Row", 4,
        new Column("Id", typeof(Guid), i => TestData.Key("Row", i)),
        new Column("N", typeof(long), i => (long)i),
        new Column("Price", typeof(decimal), i => i * 1.5m),
        new Column("Name", typeof(string), i => i == 4 ? null : new[] { "", "Alpha", "O'Brien", "beta" }[i]),
        new Column("Active", typeof(bool), i => i % 2 == 0),
        new Column("Created", typeof(DateTime), i => new DateTime(2025, i, 10, 12, 30, 0, DateTimeKind.Utc)));

    private static string Matches(string filter)
    {
        var test = ODataExpression.Filter(filter, Set);
        return string.Concat(Set.Rows.Where(test).Select(row => row[1]));
    }

    [Theory]
    [InlineData("N eq 2", "2")]
    [InlineData("N ne 2", "134")]
    [InlineData("N gt 1 and N le 3", "23")]
    [InlineData("N eq 1 or N eq 2 and Active eq false", "1")]
    [InlineData("(N eq 1 or N eq 2) and Active", "2")]
    [InlineData("not Active", "13")]
    [InlineData("not (N lt 3)", "34")]
    [InlineData("N in (1, 4)", "14")]
    [InlineData("N add 2 mul 2 eq 5", "1")]
    [InlineData("(N add 1) div 2 eq 2", "34")]
    [InlineData("N mod 2 eq 1", "13")]
    [InlineData("-N lt -3", "4")]
    [InlineData("Price eq 3", "2")]
    [InlineData("Price ge 4.5M", "34")]
    [InlineData("round(Price) eq 2", "1")]
    [InlineData("floor(Price) eq 4 or ceiling(Price) eq 6", "34")]
    [InlineData("Name eq 'O''Brien'", "2")]
    [InlineData("Name eq 'ALPHA'", "1")]
    [InlineData("Name eq null", "4")]
    [InlineData("Name ne null", "123")]
    [InlineData("not contains(Name,'a')", "2")]
    [InlineData("contains(Name,'a') or N eq 4", "134")]
    [InlineData("substringof('ta',Name)", "3")]
    [InlineData("startswith(tolower(Name),'al') or endswith(Name,'en')", "12")]
    [InlineData("length(trim(concat(' ',Name))) eq 4", "3")]
    [InlineData("indexof(Name,'b') eq 2", "2")]
    [InlineData("substring(Name,1) eq 'eta' or substring(Name,0,2) eq 'Al'", "13")]
    [InlineData("substring(Name,99) eq ''", "123")]
    [InlineData("replace(toupper(Name),'A','') eq 'LPH'", "1")]
    [InlineData("Created ge datetime'2025-03-10T12:30:00'", "34")]
    [InlineData("Created lt 2025-02-10T12:30:00Z", "1")]
    [InlineData("date(Created) eq 2025-02-10", "2")]
    [InlineData("year(Created) eq 2025 and month(Created) eq 3 and day(Created) eq 10 and hour(Created) eq 12 and minute(Created) eq 30 and second(Created) eq 0", "3")]
    public void Filter_ReturnsMatchingRows(string filter, string expected) => Assert.Equal(expected, Matches(filter));

    [Fact]
    public void Filter_ComparesGuids()
    {
        var key = TestData.Key("Row", 3);

        Assert.Equal("3", Matches($"Id eq guid'{key}'"));
        Assert.Equal("3", Matches($"Id eq {key}"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("N")]
    [InlineData("N eq")]
    [InlineData("N eq 'x'")]
    [InlineData("Missing eq 1")]
    [InlineData("contains(N,'1')")]
    [InlineData("contains(Name)")]
    [InlineData("nope(Name)")]
    [InlineData("Name add 1 eq 2")]
    [InlineData("(N eq 1")]
    [InlineData("N eq 1)")]
    [InlineData("Name eq 'open")]
    [InlineData("N eq 1; drop")]
    [InlineData("Id eq guid'x'")]
    [InlineData("Created eq datetime'2025-99-99'")]
    public void Filter_RejectsInvalidExpression(string filter) => Assert.Throws<ODataException>(() => ODataExpression.Filter(filter, Set));

    [Fact]
    public void Filter_RejectsDeepNesting()
    {
        Assert.Throws<ODataException>(() => ODataExpression.Filter(new string('(', 5000) + "N eq 1" + new string(')', 5000), Set));
        Assert.Throws<ODataException>(() => ODataExpression.Filter(string.Concat(Enumerable.Repeat("not ", 5000)) + "Active", Set));
    }

    [Fact]
    public void Filter_EvaluatesLongChain() =>
        Assert.Equal("1", Matches(string.Join(" or ", Enumerable.Repeat("N eq 1", 700))));
}
