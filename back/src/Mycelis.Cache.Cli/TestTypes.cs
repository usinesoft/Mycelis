using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mycelis.Cache.Cli;

/// <summary>A test customer. Keys: <c>id</c>, <c>country</c> (ISO 3166 numeric code), <c>since</c> (yyyyMMdd).</summary>
public sealed record Customer(
    long Id, string Name, string Email, string Country, int CountryCode, string City, string Segment, DateOnly Since, decimal CreditLimit);

/// <summary>An invoice line.</summary>
public sealed record InvoiceLine(string Product, int Quantity, decimal UnitPrice, decimal Amount);

/// <summary>
/// A test invoice. Keys: <c>id</c>, <c>customer</c> (the customer's id), <c>date</c> (yyyyMMdd) and <c>total</c>
/// (in cents), so <c>customer=42 date=[20250101..20251231]</c> or <c>total>=100000</c> are queries.
/// </summary>
public sealed record Invoice(
    long Id, string Number, long CustomerId, DateOnly Date, DateOnly DueDate, string Currency, string Status, IReadOnlyList<InvoiceLine> Lines, decimal Total);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = false)]
[JsonSerializable(typeof(Customer))]
[JsonSerializable(typeof(Invoice))]
internal sealed partial class TestJson : JsonSerializerContext;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(List<Customer>))]
[JsonSerializable(typeof(List<Invoice>))]
internal sealed partial class IndentedJson : JsonSerializerContext;

/// <summary>The schemas of the test types, and dates as keys.</summary>
public static class TestSchemas
{
    public static CacheSchema<Customer> Customers { get; } = CacheSchema.Json(
        TestJson.Default.Customer, ("id", c => c.Id), ("country", c => c.CountryCode), ("since", c => DayKey(c.Since)));

    public static CacheSchema<Invoice> Invoices { get; } = CacheSchema.Json(
        TestJson.Default.Invoice, ("id", i => i.Id), ("customer", i => i.CustomerId), ("date", i => DayKey(i.Date)), ("total", i => (long)(i.Total * 100)));

    /// <summary>A date as a key: yyyyMMdd, so ranges of dates are ranges of keys.</summary>
    public static long DayKey(DateOnly date) => (date.Year * 10_000L) + (date.Month * 100L) + date.Day;
}

/// <summary>
/// Realistic-looking test data, the same for the same seed and id: customers in a dozen countries, and invoices of
/// 1-6 lines over five years, a few big customers getting many of them.
/// </summary>
public sealed class MockData(int seed = 1)
{
    /// <summary>The last day of the data: invoices before it by more than their term are paid or overdue.</summary>
    public static readonly DateOnly Today = new(2026, 12, 31);

    private static readonly DateOnly FirstDay = new(2022, 1, 1);

    private static readonly (string Country, int Code, string Currency, string[] Cities)[] Countries =
    [
        ("France", 250, "EUR", ["Paris", "Lyon", "Marseille", "Toulouse", "Lille", "Nantes"]),
        ("Germany", 276, "EUR", ["Berlin", "Munich", "Hamburg", "Cologne", "Frankfurt"]),
        ("United Kingdom", 826, "GBP", ["London", "Manchester", "Birmingham", "Leeds", "Glasgow"]),
        ("United States", 840, "USD", ["New York", "Chicago", "Austin", "Seattle", "Boston", "Denver"]),
        ("Canada", 124, "CAD", ["Toronto", "Montreal", "Vancouver", "Calgary"]),
        ("Spain", 724, "EUR", ["Madrid", "Barcelona", "Valencia", "Seville"]),
        ("Italy", 380, "EUR", ["Rome", "Milan", "Turin", "Naples"]),
        ("Netherlands", 528, "EUR", ["Amsterdam", "Rotterdam", "Utrecht"]),
        ("Romania", 642, "RON", ["Bucharest", "Cluj-Napoca", "Iasi", "Timisoara"]),
        ("Poland", 616, "PLN", ["Warsaw", "Krakow", "Wroclaw", "Gdansk"]),
        ("Sweden", 752, "SEK", ["Stockholm", "Gothenburg", "Malmo"]),
        ("Japan", 392, "JPY", ["Tokyo", "Osaka", "Yokohama"]),
    ];

    private static readonly string[] FirstNames =
        ["Alice", "Bruno", "Chloe", "David", "Elena", "Farid", "Greta", "Hugo", "Ines", "Jonas", "Klara", "Luca", "Maya", "Nora", "Oscar", "Paula", "Radu", "Sofia", "Tomas", "Yuki"];

    private static readonly string[] LastNames =
        ["Martin", "Schmidt", "Smith", "Rossi", "Garcia", "Jansen", "Popescu", "Kowalski", "Andersson", "Tanaka", "Dubois", "Muller", "Brown", "Ionescu", "Lopez", "Novak"];

    private static readonly string[] Companies =
        ["Systems", "Logistics", "Foods", "Energy", "Retail", "Labs", "Consulting", "Industries", "Media", "Health"];

    private static readonly (string Name, decimal Price)[] Products =
    [
        ("Laptop 14\"", 1149m), ("Monitor 27\"", 329m), ("Keyboard", 79.9m), ("Mouse", 34.5m), ("Docking station", 219m),
        ("Support plan (month)", 49m), ("Cloud storage 1 TB (year)", 99m), ("Consulting (day)", 850m), ("Training (seat)", 390m),
        ("Office chair", 289m), ("Headset", 129m), ("Printer", 245m), ("Toner", 68m), ("Software license", 420m), ("Cable kit", 19.9m),
    ];

    private static readonly string[] Segments = ["Retail", "Retail", "Retail", "SMB", "SMB", "Enterprise"];

    public Customer Customer(long id)
    {
        var random = RandomFor(id, 1);
        var (country, code, _, cities) = Countries[random.Next(Countries.Length)];
        var segment = Segments[random.Next(Segments.Length)];
        var person = $"{FirstNames[random.Next(FirstNames.Length)]} {LastNames[random.Next(LastNames.Length)]}";
        var name = segment == "Retail" ? person : $"{LastNames[random.Next(LastNames.Length)]} {Companies[random.Next(Companies.Length)]}";
        var email = $"{name.ToLowerInvariant().Replace(' ', '.')}.{id}@example.com";
        var since = FirstDay.AddDays(-random.Next(0, 3650));
        var limit = segment switch { "Retail" => 1_000m, "SMB" => 25_000m, _ => 250_000m } * random.Next(1, 5);
        return new Customer(id, name, email, country, code, cities[random.Next(cities.Length)], segment, since, limit);
    }

    /// <summary>Invoice <paramref name="id"/> of one of <paramref name="customers"/> customers (ids 1 to that), the first ones more often.</summary>
    public Invoice Invoice(long id, long customers)
    {
        var random = RandomFor(id, 2);
        var u = random.NextDouble();
        var customer = 1 + (long)(Math.Max(1, customers) * u * u);
        var date = FirstDay.AddDays(random.Next(0, Today.DayNumber - FirstDay.DayNumber + 1));
        var due = date.AddDays(random.Next(2) == 0 ? 30 : 60);
        var lines = new InvoiceLine[random.Next(1, 7)];
        for (var i = 0; i < lines.Length; i++)
        {
            var (product, price) = Products[random.Next(Products.Length)];
            var quantity = random.Next(1, 20);
            lines[i] = new InvoiceLine(product, quantity, price, price * quantity);
        }

        var total = lines.Sum(l => l.Amount);
        var status = due >= Today ? "Open" : random.Next(10) == 0 ? "Overdue" : "Paid";
        var currency = Countries[RandomFor(customer, 1).Next(Countries.Length)].Currency; // the customer's country: its first draw
        return new Invoice(id, $"INV-{date.Year}-{id:D7}", customer, date, due, currency, status, lines, total);
    }

    // Not HashCode.Combine: it is seeded per process, and the data must be the same from run to run.
    private Random RandomFor(long id, int kind)
    {
        var z = ((ulong)id * 0x9E3779B97F4A7C15UL) ^ ((ulong)seed << 32) ^ (ulong)kind;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return new Random((int)(z ^ (z >> 31)));
    }
}
