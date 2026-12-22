using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Upstream;

/// <summary>
/// One property: its type, its generated value for a row number, and an optional target that a posted value must match
/// </summary>
public sealed record Column(string Name, Type Type, Func<int, object?> Value, string? Target = null);

public static class EdmType
{
    public static string NameOf(Type? type) => type switch
    {
        null => "Null",
        _ when type == typeof(long) => "Edm.Int64",
        _ when type == typeof(decimal) => "Edm.Decimal",
        _ when type == typeof(bool) => "Edm.Boolean",
        _ when type == typeof(DateTime) => "Edm.DateTime",
        _ when type == typeof(Guid) => "Edm.Guid",
        _ => "Edm.String"
    };
}

/// <summary>
/// In-memory rows of one entity; writes replace a row array and reads use a snapshot
/// </summary>
public sealed class EntitySet
{
    private readonly Lock _lock = new();
    private readonly OrderedDictionary<Guid, object?[]> _rows = [];
    private object?[][]? _snapshot;

    public string Name { get; }
    public IReadOnlyList<Column> Columns { get; }

    public EntitySet(string name, int count, params Column[] columns)
    {
        Name = name;
        Columns = columns;
        for (var i = 1; i <= count; i++)
        {
            var row = Array.ConvertAll(columns, column => column.Value(i));
            _rows.Add((Guid)row[0]!, row);
        }
    }

    public int IndexOf(string column)
    {
        for (var i = 0; i < Columns.Count; i++)
            if (Columns[i].Name.Equals(column, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    public object?[][] Rows
    {
        get
        {
            lock (_lock)
                return _snapshot ??= [.. _rows.Values];
        }
    }

    public object?[]? Find(Guid key)
    {
        lock (_lock)
            return _rows.GetValueOrDefault(key);
    }

    public bool Contains(string column, object value)
    {
        var index = IndexOf(column);
        return index == 0 ? Find((Guid)value) is not null : Array.Exists(Rows, row => value.Equals(row[index]));
    }

    /// <summary>
    /// Adds a row and returns null if its key exists
    /// </summary>
    public object?[]? Insert(IReadOnlyDictionary<int, object?> values)
    {
        var row = new object?[Columns.Count];
        foreach (var (index, value) in values)
            row[index] = value;
        row[0] ??= Guid.NewGuid();
        lock (_lock)
        {
            if (!_rows.TryAdd((Guid)row[0]!, row))
                return null;
            _snapshot = null;
        }
        return row;
    }

    public bool Merge(Guid key, IReadOnlyDictionary<int, object?> values)
    {
        lock (_lock)
        {
            if (!_rows.TryGetValue(key, out var current))
                return false;
            var row = (object?[])current.Clone();
            foreach (var (index, value) in values)
                if (index > 0)
                    row[index] = value;
            _rows[key] = row;
            _snapshot = null;
            return true;
        }
    }

    public bool Delete(Guid key)
    {
        lock (_lock)
        {
            if (!_rows.Remove(key))
                return false;
            _snapshot = null;
            return true;
        }
    }

    public Dictionary<int, object?> ReadBody(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw new ODataException("The request body must be a JSON object.");
        var values = new Dictionary<int, object?>();
        foreach (var property in body.EnumerateObject())
        {
            if (property.Name == "__metadata")
                continue;
            var index = IndexOf(property.Name);
            if (index < 0)
                throw new ODataException($"The property '{property.Name}' does not exist on type '{Name}'.");
            values[index] = Convert(property.Value, Columns[index]);
        }
        return values;
    }

    private static object? Convert(JsonElement value, Column column)
    {
        if (value.ValueKind == JsonValueKind.Null)
            return null;
        var text = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        const NumberStyles number = NumberStyles.Float;
        object? converted = EdmType.NameOf(column.Type) switch
        {
            "Edm.String" => value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? text : null,
            "Edm.Int64" => long.TryParse(text, number, CultureInfo.InvariantCulture, out var v) ? v : null,
            "Edm.Decimal" => decimal.TryParse(text, number, CultureInfo.InvariantCulture, out var v) ? v : null,
            "Edm.Boolean" => bool.TryParse(text, out var v) ? v : null,
            "Edm.Guid" => Guid.TryParse(text, out var v) ? v : null,
            _ => ODataExpression.ParseDate(text)
        };
        return converted ?? throw new ODataException($"The value of '{column.Name}' is not a valid {EdmType.NameOf(column.Type)}.");
    }
}

/// <summary>
/// Entities and rows of the test backends; every start generates the same rows
/// </summary>
public static class TestData
{
    private const int Accounts = 5000, Orders = 5000, LinesPerOrder = 4, Items = 10000;

    private static readonly string[] Companies = ["Van Dijk", "Jansen", "Müller", "Dubois", "Rossi", "García", "Kowalski", "O'Brien", "Lindström", "Peeters"];
    private static readonly string[] Trades = ["Logistics", "Foods", "Metaal", "Bouw & Zn.", "Textiles", "Pharma", "Elektro", "Papier <NL>"];
    private static readonly string[] Legal = ["B.V.", "GmbH", "S.A.", "S.r.l.", "Ltd."];
    private static readonly (string City, string Country)[] Cities = [("Amsterdam", "NL"), ("Düsseldorf", "DE"), ("Lyon", "FR"), ("Milano", "IT"), ("Málaga", "ES"), ("Antwerpen", "BE"), ("Łódź", "PL"), ("Dublin", "IE")];
    private static readonly string[] FirstNames = ["Anna", "Björn", "Chloé", "Daan", "Emma", "François", "Greta", "Hugo", "Inês", "Jürgen"];
    private static readonly string[] Statuses = ["Planned", "InTransit", "Delivered", "Delayed", "Returned"];
    private static readonly DateTime Start = new(2024, 1, 1, 8, 0, 0, DateTimeKind.Utc);

    public static Guid Key(string name, int number) => new(MD5.HashData(Encoding.UTF8.GetBytes($"{name}:{number}")));

    // spreads values over the rows without a shared random state
    private static int Pick(int row, int salt, int size)
    {
        var hash = unchecked((uint)row * 2654435761u ^ (uint)salt * 3266489917u);
        hash = unchecked((hash ^ hash >> 15) * 2246822519u);
        return (int)((hash ^ hash >> 13) % (uint)size);
    }

    private static T Pick<T>(int row, int salt, T[] values) => values[Pick(row, salt, values.Length)];

    private static Column Id(string entity, string name = "ID") => new(name, typeof(Guid), i => Key(entity, i));
    private static Column Text(string name, Func<int, string?> value) => new(name, typeof(string), value);
    private static Column Text(string name) => new(name, typeof(string), _ => null);
    private static Column Number(string name, Func<int, long> value) => new(name, typeof(long), i => value(i));
    private static Column Money(string name, Func<int, decimal> value) => new(name, typeof(decimal), i => value(i));
    private static Column Flag(string name, Func<int, bool> value) => new(name, typeof(bool), i => value(i));
    private static Column Date(string name, Func<int, DateTime?> value) => new(name, typeof(DateTime), i => value(i));
    private static Column Link(string name, string target, int perParent = 1) => new(name, typeof(Guid), i => Key(target, (i - 1) / perParent + 1));
    private static Column Match(string name, string key, string target) => new(name, typeof(Guid), i => Key(key, i), target);

    private static DateTime Day(int i) => Start.AddDays(Pick(i, 1, 900)).AddMinutes(Pick(i, 2, 600));
    private static string DayText(int i) => Day(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string AccountCode(int i) => (60000 + Pick(i, 3, Accounts)).ToString(CultureInfo.InvariantCulture);
    private static string ItemCode(int i) => $"ITEM-{Pick(i, 4, Items) + 1:D5}";
    private static int Parent(int i) => (i - 1) / LinesPerOrder + 1;
    private static long LineNumber(int i) => (i - 1) % LinesPerOrder + 1;

    public static Dictionary<string, EntitySet> Erp() => Index(
        new("Account", Accounts, Id("Account"),
            Text("Code", i => (59999 + i).ToString(CultureInfo.InvariantCulture)),
            Text("Name", i => $"{Pick(i, 5, Companies)} {Pick(i, 6, Trades)} {Pick(i, 7, Legal)}"),
            Text("Type", i => Pick(i, 8, 4) == 0 ? "Supplier" : "Customer"),
            Text("Email", i => i % 7 == 0 ? null : $"info{i}@example.com"),
            Text("City", i => Pick(i, 9, Cities).City),
            Text("Country", i => Pick(i, 9, Cities).Country),
            Text("Classification", i => $"C{Pick(i, 10, 250) + 1:D3}"),
            Money("CreditLimit", i => Pick(i, 11, 500) * 250m),
            Flag("Blocked", i => i % 23 == 0),
            Date("Created", i => Day(i)),
            Date("LastInvoiced", i => i % 5 == 0 ? null : Day(i).AddDays(30))),
        new("Classification", 250, Id("Classification"),
            Text("Code", i => $"C{i:D3}"),
            Text("Description", i => $"{Pick(i, 6, Trades)} segment {i}"),
            Flag("Active", i => i % 11 != 0)),
        new("SalesOrderLine", Orders * LinesPerOrder, Id("SalesOrderLine"),
            Link("TransactionKey", "SalesOrder", LinesPerOrder),
            Number("LineNumber", LineNumber),
            Text("Itemcode", ItemCode),
            Text("Description", i => $"Item {ItemCode(i)}"),
            Money("Quantity", i => Pick(i, 12, 40) + 1),
            Money("Price", i => Pick(i, 13, 90000) / 100m)),
        new("SalesOrderHeader", Orders, Id("SalesOrderHeader"),
            Match("TransactionKey", "SalesOrder", "SalesOrderLine"),
            Number("OrderNumber", i => 20240000 + i),
            Text("OrderDebtor", AccountCode),
            Text("YourReference", i => $"PO-{i:D6}"),
            Text("Status", i => Pick(i, 14, Statuses)),
            Date("OrderDate", i => Day(i))),
        new("InvoiceLine", Orders * LinesPerOrder, Id("InvoiceLine"),
            Link("InvoiceID", "Invoice", LinesPerOrder),
            Text("LineNumber", i => LineNumber(i).ToString(CultureInfo.InvariantCulture)),
            Text("ItemCode", ItemCode),
            Money("Quantity", i => Pick(i, 12, 40) + 1),
            Text("VATCode", i => Pick(i, 15, 6).ToString(CultureInfo.InvariantCulture)),
            Money("Price", i => Pick(i, 13, 90000) / 100m),
            Text("LongDescription", i => $"Delivery {Parent(i)}\n\nItem {ItemCode(i)}")),
        new("InvoiceHeader", Orders, Id("InvoiceHeader"),
            Match("InvoiceID", "Invoice", "InvoiceLine"),
            Text("InvoiceCode", _ => "60"),
            Text("OrderDebtor", AccountCode),
            Text("OurReference", i => $"INV-{i:D6}"),
            Text("YourReference", i => $"PO-{i:D6}"),
            Text("CostCenter", i => Pick(i, 16, 2) == 0 ? "VERKOOP" : "INKOOP"),
            Text("FreeField1"),
            Text("FreeField2")),
        new("FinancialLine", Orders * LinesPerOrder, Id("FinancialLine"),
            Link("TransactionKey", "Financial", LinesPerOrder),
            Text("GLAccount", i => (1000 + Pick(i, 17, 8000)).ToString(CultureInfo.InvariantCulture)),
            Text("EntryDateString", i => DayText(Parent(i))),
            Text("ReportingDateString", i => DayText(Parent(i))),
            Text("FulfillmentDateString", i => DayText(Parent(i))),
            Money("Amount", i => (Pick(i, 18, 400000) - 200000) / 100m),
            Text("Description", i => $"Entry {Parent(i)} line {LineNumber(i)}"),
            Text("VATCode", i => Pick(i, 15, 6).ToString(CultureInfo.InvariantCulture)),
            Money("VATAmount", i => Pick(i, 19, 9000) / 100m),
            Text("CurrencyCode", _ => "EUR")),
        new("FinancialHeader", Orders, Id("FinancialHeader"),
            Match("TransactionKey", "Financial", "FinancialLine"),
            Text("Journal", i => Pick(i, 20, 3) == 0 ? "90" : "70"),
            Text("Description", i => $"Entry {i}"),
            Text("YourReference", i => $"REF{i:D6}"),
            Text("EntryDateString", DayText),
            Text("ReportingDateString", DayText),
            Text("CreditorNumber", i => $"C{1000 + Pick(i, 21, 900)}"),
            Text("PaymentCondition", i => Pick(i, 22, 2) == 0 ? "30" : "60"),
            Text("FulfillmentDateString", DayText),
            Text("InvoiceDueDateString", i => Day(i).AddDays(60).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            Text("CurrencyCode", _ => "EUR"),
            Money("CurrencyRate", _ => 1m)));

    public static Dictionary<string, EntitySet> Crm() => Index(
        new("Request", 5000, Id("Request"),
            Number("RequestNumber", i => 100000 + i),
            Number("Type", i => Pick(i, 23, 12) * 10),
            Number("Status", i => Pick(i, 24, 5) * 10),
            Text("Description", i => $"{Pick(i, 6, Trades)} request {i}"),
            Text("Requester", i => $"{Pick(i, 25, FirstNames)} {Pick(i, 5, Companies)}"),
            Money("Amount", i => Pick(i, 26, 1000000) / 100m),
            Date("Created", i => Day(i)),
            Date("Realized", i => i % 3 == 0 ? null : Day(i).AddDays(Pick(i, 27, 40)))),
        new("ContactPerson", 5000, Id("ContactPerson"),
            new Column("AccountID", typeof(Guid), i => Key("Account", Pick(i, 28, Accounts) + 1)),
            Text("FirstName", i => Pick(i, 25, FirstNames)),
            Text("LastName", i => Pick(i, 5, Companies)),
            Text("FullName", i => $"{Pick(i, 25, FirstNames)} {Pick(i, 5, Companies)}"),
            Text("Email", i => $"contact{i}@example.com"),
            Text("Phone", i => i % 4 == 0 ? null : $"+31 20 {1000000 + i}"),
            Text("JobTitle", i => Pick(i, 29, 3) switch { 0 => "Buyer", 1 => "Controller", _ => "Planner" }),
            Flag("Active", i => i % 13 != 0)),
        new("Binary", 0, Id("Binary", "MessageID"),
            Text("DataString"), Number("Sequence", _ => 0), Flag("Encoded", _ => true)),
        new("Document", 1000, Id("Document"),
            Number("HID", i => i),
            Number("Type", i => 100 + Pick(i, 30, 20)),
            Text("Subject", i => $"Document {i} (v1)"),
            Number("SecurityLevel", _ => 10),
            Number("Status", i => Pick(i, 24, 5) * 10),
            Text("Version", _ => "1"),
            Flag("VersionActivate", _ => true),
            Text("VersionToDealWith", _ => "1")),
        new("DocumentAttachment", 0, Id("DocumentAttachment"),
            Match("MessageID", "Binary", "Binary"),
            new Column("DocumentID", typeof(Guid), i => Key("Document", i), "Document.ID"),
            Text("AttachmentFileName"), Text("AttachmentFileExtension"), Text("VersionNumber")));

    public static Dictionary<string, EntitySet> Wms() => Index(
        new EntitySet("shipments", 5000, Id("Shipment", "id"),
            Text("number", i => $"SHP-{i:D6}"),
            Text("status", i => Pick(i, 14, Statuses)),
            Text("customer", AccountCode),
            Text("city", i => Pick(i, 9, Cities).City),
            Text("country", i => Pick(i, 9, Cities).Country),
            Number("colli", i => Pick(i, 31, 30) + 1),
            Money("weightKg", i => Pick(i, 32, 100000) / 100m),
            Date("shippedAt", i => Day(i)),
            Date("deliveredAt", i => Pick(i, 14, Statuses) == "Delivered" ? Day(i).AddDays(2) : null)));

    private static Dictionary<string, EntitySet> Index(params EntitySet[] sets) =>
        sets.ToDictionary(set => set.Name, StringComparer.OrdinalIgnoreCase);
}
