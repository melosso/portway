using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Upstream;

/// <summary>
/// Local replacement for the ERP, CRM and WMS backends behind the sample proxy endpoints
/// </summary>
public static partial class UpstreamHost
{
    public const string BearerToken = "portway-upstream-token";

    private const string DataNamespace = "http://schemas.microsoft.com/ado/2007/08/dataservices";
    private const string MetadataNamespace = DataNamespace + "/metadata";
    private const string AtomNamespace = "http://www.w3.org/2005/Atom";
    private const string SoapNamespace = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Wms = "urn:portway:wms";
    private static readonly JsonWriterOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly HashSet<string> QueryOptions = ["$filter", "$orderby", "$top", "$skip", "$select", "$count", "$inlinecount", "$format"];

    [GeneratedRegex(@"^/(?<set>\w+)(?:\((?<key>[^)]*)\))?(?<count>/\$count)?/?$")]
    private static partial Regex ResourcePath();

    private sealed record Result(EntitySet Set, string BaseUrl, IReadOnlyList<object?[]> Rows, IReadOnlyList<int> Columns, bool Single, int? Count);

    public static Task Main(string[] args) => Create(args).RunAsync();

    public static WebApplication Create(params string[] args)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        builder.WebHost.UseUrls(builder.Configuration["urls"] ?? "http://localhost:8020;http://localhost:8021");
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        var app = builder.Build();

        MapService(app, "/erp", TestData.Erp(), Ntlm.Authenticate, verbose: true);
        MapService(app, "/crm", TestData.Crm(), Ntlm.Authenticate, verbose: true);
        MapService(app, "/api", TestData.Wms(), AuthenticateBearer, verbose: false);
        app.MapGet("/health", () => Results.Json(new { status = "up" }));
        return app;
    }

    private static bool AuthenticateBearer(HttpContext context)
    {
        if (context.Request.Headers.Authorization == $"Bearer {BearerToken}")
            return true;
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = "Bearer";
        return false;
    }

    private static void MapService(WebApplication app, string path, Dictionary<string, EntitySet> sets, Func<HttpContext, bool> authenticate, bool verbose) =>
        app.Map(path, service => service.Run(async context =>
        {
            if (!authenticate(context))
                return;
            try
            {
                await HandleAsync(context, sets, verbose);
            }
            catch (Exception ex) when (ex is ODataException or JsonException or OverflowException or DivideByZeroException or ArgumentOutOfRangeException)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ex.Message);
            }
            catch (XmlException ex)
            {
                await WriteSoapAsync(context, StatusCodes.Status500InternalServerError, Fault("Client", ex.Message));
            }
        }));

    private static async Task HandleAsync(HttpContext context, Dictionary<string, EntitySet> sets, bool verbose)
    {
        var request = context.Request;
        if (!request.Path.HasValue || request.Path == "/")
        {
            await WriteJsonAsync(context, StatusCodes.Status200OK, json => JsonSerializer.Serialize(json, new { d = new { EntitySets = sets.Keys } }));
            return;
        }

        var match = ResourcePath().Match(request.Path.Value!);
        if (!match.Success || !sets.TryGetValue(match.Groups["set"].Value, out var set))
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, $"Resource not found for the segment '{request.Path.Value!.Trim('/')}'.");
            return;
        }

        Guid? key = match.Groups["key"].Success ? ParseKey(match.Groups["key"].Value) : null;
        var isRead = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);

        if (isRead && key is null)
        {
            var result = Query(set, request);
            if (match.Groups["count"].Success)
                await context.Response.WriteAsync(result.Count!.Value.ToString(CultureInfo.InvariantCulture));
            else
                await WriteResultAsync(context, StatusCodes.Status200OK, result, verbose);
        }
        else if (isRead && set.Find(key!.Value) is { } row)
        {
            await WriteResultAsync(context, StatusCodes.Status200OK, Single(set, request, row), verbose);
        }
        else if (HttpMethods.IsPost(request.Method) && key is null)
        {
            if (!verbose && request.ContentType?.Contains("xml", StringComparison.OrdinalIgnoreCase) == true)
                await HandleSoapAsync(context, set);
            else
                await InsertAsync(context, sets, set, verbose);
        }
        else if (request.Method == "MERGE" && key is not null)
        {
            using var body = await JsonDocument.ParseAsync(request.Body, default, context.RequestAborted);
            await WriteOutcomeAsync(context, set.Merge(key.Value, set.ReadBody(body.RootElement)), key.Value);
        }
        else if (HttpMethods.IsDelete(request.Method) && key is not null)
        {
            await WriteOutcomeAsync(context, set.Delete(key.Value), key.Value);
        }
        else if (isRead)
        {
            await WriteOutcomeAsync(context, false, key!.Value);
        }
        else
        {
            await WriteErrorAsync(context, StatusCodes.Status405MethodNotAllowed, $"{request.Method} is not supported on this resource.");
        }
    }

    private static Guid ParseKey(string key)
    {
        var text = key.StartsWith("guid", StringComparison.OrdinalIgnoreCase) ? key[4..] : key;
        return Guid.TryParse(text.Trim('\''), out var guid) ? guid : throw new ODataException($"Invalid key '{key}'.");
    }

    private static Task WriteOutcomeAsync(HttpContext context, bool found, Guid key)
    {
        if (!found)
            return WriteErrorAsync(context, StatusCodes.Status404NotFound, $"Resource not found for the key '{key}'.");
        context.Response.StatusCode = StatusCodes.Status204NoContent;
        return Task.CompletedTask;
    }

    private static async Task InsertAsync(HttpContext context, Dictionary<string, EntitySet> sets, EntitySet set, bool verbose)
    {
        using var body = await JsonDocument.ParseAsync(context.Request.Body, default, context.RequestAborted);
        var values = set.ReadBody(body.RootElement);

        for (var i = 0; i < set.Columns.Count; i++)
        {
            if (set.Columns[i] is not { Target: { } target } column)
                continue;
            var parts = target.Split('.');
            if (values.GetValueOrDefault(i) is not { } value)
                throw new ODataException($"'{column.Name}' is required.");
            if (!sets[parts[0]].Contains(parts.ElementAtOrDefault(1) ?? column.Name, value))
                throw new ODataException($"'{column.Name}' {value} does not exist in {parts[0]}.");
        }

        if (set.Insert(values) is not { } row)
        {
            await WriteErrorAsync(context, StatusCodes.Status409Conflict, $"An entity with key '{values[0]}' already exists.");
            return;
        }
        await WriteResultAsync(context, StatusCodes.Status201Created, Single(set, context.Request, row), verbose);
    }

    private static Result Single(EntitySet set, HttpRequest request, object?[] row) =>
        new(set, BaseUrl(request), [row], Select(set, request.Query["$select"]), true, null);

    private static string BaseUrl(HttpRequest request) => $"{request.Scheme}://{request.Host}{request.PathBase}";

    private static Result Query(EntitySet set, HttpRequest request)
    {
        var query = request.Query;
        foreach (var name in query.Keys)
            if (name.StartsWith('$') && !QueryOptions.Contains(name))
                throw new ODataException($"The query option '{name}' is not supported.");

        IEnumerable<object?[]> rows = set.Rows;
        if (query.TryGetValue("$filter", out var filter))
            rows = rows.Where(ODataExpression.Filter(filter.ToString(), set)).ToArray();

        var counted = request.Path.Value!.EndsWith("/$count", StringComparison.Ordinal) || query["$inlinecount"] == "allpages" || query["$count"] == "true";
        int? count = counted ? rows.Count() : null;

        if (query.TryGetValue("$orderby", out var order))
        {
            var comparer = Comparer<object?>.Create(ODataExpression.Compare);
            IOrderedEnumerable<object?[]>? ordered = null;
            foreach (var (key, descending) in ODataExpression.OrderBy(order.ToString(), set))
                ordered = (ordered, descending) switch
                {
                    (null, false) => rows.OrderBy(key, comparer),
                    (null, true) => rows.OrderByDescending(key, comparer),
                    (_, false) => ordered.ThenBy(key, comparer),
                    (_, true) => ordered.ThenByDescending(key, comparer)
                };
            rows = ordered!;
        }

        if (query.ContainsKey("$skip"))
            rows = rows.Skip(Size(query, "$skip"));
        if (query.ContainsKey("$top"))
            rows = rows.Take(Size(query, "$top"));
        return new Result(set, BaseUrl(request), [.. rows], Select(set, query["$select"]), false, count);
    }

    private static int Size(IQueryCollection query, string name) =>
        int.TryParse(query[name], NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : throw new ODataException($"{name} must be a non-negative integer.");

    private static List<int> Select(EntitySet set, string? select)
    {
        if (string.IsNullOrWhiteSpace(select) || select.Trim() == "*")
            return [.. Enumerable.Range(0, set.Columns.Count)];
        return [.. select.Split(',', StringSplitOptions.TrimEntries).Select(name => set.IndexOf(name) is >= 0 and var index
            ? index
            : throw new ODataException($"No property '{name}' exists in type '{set.Name}'.")).Distinct()];
    }

    private static Task WriteResultAsync(HttpContext context, int status, Result result, bool verbose)
    {
        if (!verbose)
            return WriteJsonAsync(context, status, json => WritePlain(json, result));

        // the format depends on Accept, which a shared cache has to know
        context.Response.Headers.Vary = "Accept";
        var accept = context.Request.Headers.Accept.ToString();
        var format = context.Request.Query["$format"].ToString();
        var atom = format == "atom" || format == "" && accept.Contains("xml", StringComparison.OrdinalIgnoreCase) && !accept.Contains("json", StringComparison.OrdinalIgnoreCase);
        return atom ? WriteAtomAsync(context, status, result) : WriteJsonAsync(context, status, json => WriteVerbose(json, result));
    }

    private static void WriteVerbose(Utf8JsonWriter json, Result result)
    {
        json.WriteStartObject();
        json.WritePropertyName("d");
        if (!result.Single)
        {
            json.WriteStartObject();
            if (result.Count is { } count)
                json.WriteString("__count", count.ToString(CultureInfo.InvariantCulture));
            json.WriteStartArray("results");
        }
        foreach (var row in result.Rows)
        {
            json.WriteStartObject();
            json.WriteStartObject("__metadata");
            json.WriteString("uri", RowUrl(result, row));
            json.WriteString("type", $"Upstream.{result.Set.Name}");
            json.WriteEndObject();
            foreach (var index in result.Columns)
                WriteValue(json, result.Set.Columns[index].Name, row[index], verbose: true);
            json.WriteEndObject();
        }
        if (!result.Single)
        {
            json.WriteEndArray();
            json.WriteEndObject();
        }
        json.WriteEndObject();
    }

    private static void WritePlain(Utf8JsonWriter json, Result result)
    {
        if (!result.Single)
        {
            json.WriteStartObject();
            if (result.Count is { } count)
                json.WriteNumber("count", count);
            json.WriteStartArray("value");
        }
        foreach (var row in result.Rows)
        {
            json.WriteStartObject();
            foreach (var index in result.Columns)
                WriteValue(json, result.Set.Columns[index].Name, row[index], verbose: false);
            json.WriteEndObject();
        }
        if (!result.Single)
        {
            json.WriteEndArray();
            json.WriteEndObject();
        }
    }

    private static void WriteValue(Utf8JsonWriter json, string name, object? value, bool verbose)
    {
        json.WritePropertyName(name);
        switch (value)
        {
            case null: json.WriteNullValue(); break;
            case long number: json.WriteNumberValue(number); break;
            case decimal number: json.WriteNumberValue(number); break;
            case bool flag: json.WriteBooleanValue(flag); break;
            case Guid guid: json.WriteStringValue(guid); break;
            case DateTime date when verbose: json.WriteStringValue($"/Date({new DateTimeOffset(date).ToUnixTimeMilliseconds()})/"); break;
            case DateTime date: json.WriteStringValue(date); break;
            default: json.WriteStringValue((string)value); break;
        }
    }

    private static string RowUrl(Result result, object?[] row) => $"{result.BaseUrl}/{result.Set.Name}(guid'{row[0]}')";

    private static async Task WriteJsonAsync(HttpContext context, int status, Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        await using (var json = new Utf8JsonWriter(buffer, JsonOptions))
            write(json);
        await WriteBufferAsync(context, status, "application/json; charset=utf-8", buffer);
    }

    private static async Task WriteBufferAsync(HttpContext context, int status, string contentType, MemoryStream buffer)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = contentType;
        context.Response.ContentLength = buffer.Length;
        if (HttpMethods.IsHead(context.Request.Method))
            return;
        buffer.Position = 0;
        await buffer.CopyToAsync(context.Response.Body, context.RequestAborted);
    }

    private static Task WriteErrorAsync(HttpContext context, int status, string message) =>
        WriteJsonAsync(context, status, json => JsonSerializer.Serialize(json, new { error = new { code = "", message = new { lang = "en-US", value = message } } }));

    private static async Task WriteAtomAsync(HttpContext context, int status, Result result)
    {
        using var buffer = new MemoryStream();
        // posted text may contain characters that xml 1.0 does not allow
        using (var xml = XmlWriter.Create(buffer, new XmlWriterSettings { Encoding = new UTF8Encoding(false), CheckCharacters = false }))
        {
            if (!result.Single)
            {
                xml.WriteStartElement("feed", AtomNamespace);
                xml.WriteElementString("title", AtomNamespace, result.Set.Name);
                xml.WriteElementString("id", AtomNamespace, $"{result.BaseUrl}/{result.Set.Name}");
                if (result.Count is { } count)
                    xml.WriteElementString("m", "count", MetadataNamespace, count.ToString(CultureInfo.InvariantCulture));
            }
            foreach (var row in result.Rows)
                WriteEntry(xml, result, row);
            if (!result.Single)
                xml.WriteEndElement();
        }
        await WriteBufferAsync(context, status, $"application/atom+xml;type={(result.Single ? "entry" : "feed")};charset=utf-8", buffer);
    }

    private static void WriteEntry(XmlWriter xml, Result result, object?[] row)
    {
        xml.WriteStartElement("entry", AtomNamespace);
        xml.WriteElementString("id", AtomNamespace, RowUrl(result, row));
        xml.WriteStartElement("content", AtomNamespace);
        xml.WriteAttributeString("type", "application/xml");
        xml.WriteStartElement("m", "properties", MetadataNamespace);
        foreach (var index in result.Columns)
        {
            var column = result.Set.Columns[index];
            xml.WriteStartElement("d", column.Name, DataNamespace);
            if (column.Type != typeof(string))
                xml.WriteAttributeString("m", "type", MetadataNamespace, EdmType.NameOf(column.Type));
            if (row[index] is { } value)
                xml.WriteString(XmlText(value));
            else
                xml.WriteAttributeString("m", "null", MetadataNamespace, "true");
            xml.WriteEndElement();
        }
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndElement();
    }

    private static string XmlText(object value) => value switch
    {
        DateTime date => XmlConvert.ToString(date, XmlDateTimeSerializationMode.Utc),
        bool flag => XmlConvert.ToString(flag),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!
    };

    /// <summary>
    /// SOAP 1.1 operation GetShipment with a Number element
    /// </summary>
    private static async Task HandleSoapAsync(HttpContext context, EntitySet set)
    {
        using var reader = XmlReader.Create(context.Request.Body, new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit });
        var envelope = await XDocument.LoadAsync(reader, LoadOptions.None, context.RequestAborted);
        var number = envelope.Descendants(Wms + "GetShipment").Elements(Wms + "Number").FirstOrDefault()?.Value;
        var column = set.IndexOf("number");
        var row = number is null ? null : Array.Find(set.Rows, row => number.Equals(row[column]));
        if (row is null)
        {
            await WriteSoapAsync(context, StatusCodes.Status500InternalServerError, Fault("Client", number is null ? "GetShipment/Number is required." : $"Shipment {number} does not exist."));
            return;
        }
        await WriteSoapAsync(context, StatusCodes.Status200OK, new XElement(Wms + "GetShipmentResponse",
            set.Columns.Select((c, i) => row[i] is { } value ? new XElement(Wms + c.Name, XmlText(value)) : null)));
    }

    private static XElement Fault(string code, string message) =>
        new(XName.Get("Fault", SoapNamespace), new XElement("faultcode", $"soap:{code}"), new XElement("faultstring", message));

    private static async Task WriteSoapAsync(HttpContext context, int status, XElement body)
    {
        XNamespace soap = SoapNamespace;
        var envelope = new XElement(soap + "Envelope", new XAttribute(XNamespace.Xmlns + "soap", SoapNamespace), new XElement(soap + "Body", body));
        using var buffer = new MemoryStream();
        using (var xml = XmlWriter.Create(buffer, new XmlWriterSettings { Encoding = new UTF8Encoding(false), CheckCharacters = false }))
            envelope.Save(xml);
        await WriteBufferAsync(context, status, "text/xml; charset=utf-8", buffer);
    }
}
